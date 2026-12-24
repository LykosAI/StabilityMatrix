using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AsyncAwaitBestPractices;
using Avalonia.Collections;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using FluentIcons.Common;
using Injectio.Attributes;
using StabilityMatrix.Avalonia.Controls;
using StabilityMatrix.Avalonia.Languages;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.ViewModels.Settings;
using StabilityMatrix.Avalonia.Views;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Exceptions;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Notifications;
using StabilityMatrix.Core.Models.PackageModification;
using StabilityMatrix.Core.Models.Progress;
using StabilityMatrix.Core.Models.Settings;
using StabilityMatrix.Core.Services;
using Notification = DesktopNotifications.Notification;
using Symbol = FluentIcons.Common.Symbol;
using SymbolIconSource = FluentIcons.Avalonia.Fluent.SymbolIconSource;

namespace StabilityMatrix.Avalonia.ViewModels.Progress;

[View(typeof(ProgressManagerPage))]
[ManagedService]
[RegisterSingleton<ProgressManagerViewModel>]
public partial class ProgressManagerViewModel : PageViewModelBase
{
    private readonly ITrackedDownloadService trackedDownloadService;
    private readonly INotificationService notificationService;
    private readonly INavigationService<MainWindowViewModel> navigationService;
    private readonly INavigationService<SettingsViewModel> settingsNavService;
    private readonly INotificationHistoryService notificationHistory;
    private readonly INotificationActionDispatcher actionDispatcher;

    public override string Title => Resources.Label_Activity;

    public override IconSource IconSource =>
        new SymbolIconSource { Symbol = Symbol.History, IconVariant = IconVariant.Filled };

    public AvaloniaList<ProgressItemViewModelBase> ProgressItems { get; } = new();

    public AvaloniaList<NotificationItemViewModel> NotificationItems { get; } = new();

    /// <summary>
    /// Whether a package install, update or other package modification is still running.
    /// </summary>
    public bool HasRunningPackageModifications =>
        ProgressItems.OfType<PackageInstallProgressItemViewModel>().Any(item => item.IsRunning);

    [ObservableProperty]
    private bool isOpen;

    [ObservableProperty]
    private int unreadNotificationCount;

    [ObservableProperty]
    private int selectedTabIndex;

    /// <summary>
    /// Pick the most-useful tab to show on flyout open: stay on In Progress if there's any active
    /// download/install, otherwise jump to Notifications when only history is present.
    /// </summary>
    public void RecomputePreferredTab()
    {
        if (ProgressItems.Count == 0 && NotificationItems.Count > 0)
        {
            SelectedTabIndex = 1;
        }
        else
        {
            SelectedTabIndex = 0;
        }
    }

    /// <summary>True when either tab has any content — used to decide whether the footer flyout is reachable.</summary>
    public bool HasAnyContent => ProgressItems.Count > 0 || NotificationItems.Count > 0;

    /// <summary>Combined counter rendered in the footer InfoBadge.</summary>
    public int TotalBadgeCount => ProgressItems.Count + UnreadNotificationCount;

    /// <summary>Explicit bool so the InfoBadge can hide cleanly when nothing is pending.</summary>
    public bool IsBadgeVisible => TotalBadgeCount > 0;

    public ProgressManagerViewModel(
        ITrackedDownloadService trackedDownloadService,
        INotificationService notificationService,
        INavigationService<MainWindowViewModel> navigationService,
        INavigationService<SettingsViewModel> settingsNavService,
        INotificationHistoryService notificationHistory,
        INotificationActionDispatcher actionDispatcher
    )
    {
        this.trackedDownloadService = trackedDownloadService;
        this.notificationService = notificationService;
        this.navigationService = navigationService;
        this.settingsNavService = settingsNavService;
        this.notificationHistory = notificationHistory;
        this.actionDispatcher = actionDispatcher;

        // Attach to the event
        trackedDownloadService.DownloadAdded += TrackedDownloadService_OnDownloadAdded;
        EventManager.Instance.ToggleProgressFlyout += (_, _) => IsOpen = !IsOpen;
        EventManager.Instance.PackageInstallProgressAdded += InstanceOnPackageInstallProgressAdded;
        EventManager.Instance.RecommendedModelsDialogClosed += InstanceOnRecommendedModelsDialogClosed;

        // Hydrate notifications (entries are stored newest-first)
        foreach (var entry in notificationHistory.Entries)
        {
            NotificationItems.Add(
                new NotificationItemViewModel(entry, notificationHistory, actionDispatcher)
            );
        }
        notificationHistory.EntryAdded += OnHistoryEntryAdded;
        notificationHistory.EntriesChanged += OnHistoryChanged;
        ProgressItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasAnyContent));
            OnPropertyChanged(nameof(TotalBadgeCount));
            OnPropertyChanged(nameof(IsBadgeVisible));
        };
        NotificationItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasAnyContent));
        };
        UnreadNotificationCount = notificationHistory.UnreadCount;
    }

    private void OnHistoryEntryAdded(object? sender, NotificationHistoryEntry entry)
    {
        Dispatcher.UIThread.Post(() =>
        {
            NotificationItems.Insert(
                0,
                new NotificationItemViewModel(entry, notificationHistory, actionDispatcher)
            );

            // The service evicts the oldest entry (from the tail) once it hits its cap; mirror
            // that here so the UI list stays in sync instead of growing unbounded.
            while (NotificationItems.Count > notificationHistory.Count)
            {
                NotificationItems.RemoveAt(NotificationItems.Count - 1);
            }

            UnreadNotificationCount = notificationHistory.UnreadCount;
        });
    }

    private void OnHistoryChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Drop any entries that were evicted from the underlying service
            var liveIds = notificationHistory.Entries.Select(x => x.Id).ToHashSet();
            for (var i = NotificationItems.Count - 1; i >= 0; i--)
            {
                if (!liveIds.Contains(NotificationItems[i].Id))
                {
                    NotificationItems.RemoveAt(i);
                }
            }

            foreach (var item in NotificationItems)
            {
                item.RefreshReadState();
            }

            UnreadNotificationCount = notificationHistory.UnreadCount;
        });
    }

    partial void OnUnreadNotificationCountChanged(int value)
    {
        OnPropertyChanged(nameof(TotalBadgeCount));
        OnPropertyChanged(nameof(IsBadgeVisible));
    }

    [RelayCommand]
    private void ClearNotifications() => notificationHistory.Clear();

    [RelayCommand]
    private void MarkAllNotificationsRead() => notificationHistory.MarkAllRead();

    /// <summary>
    /// The first-run install starts without a dialog and is shown once the recommended-models
    /// dialog closes. It registers only after its version lookup, so if the user closes that
    /// dialog first there is nothing to show yet and the dialog goes to the next install added.
    /// </summary>
    private bool showDialogForNextPackageInstall;

    private void InstanceOnRecommendedModelsDialogClosed(object? sender, EventArgs e)
    {
        var vm = ProgressItems.OfType<PackageInstallProgressItemViewModel>().FirstOrDefault();
        if (vm is null)
        {
            showDialogForNextPackageInstall = true;
            return;
        }

        vm.ShowProgressDialog().SafeFireAndForget();
    }

    private void InstanceOnPackageInstallProgressAdded(object? sender, IPackageModificationRunner runner)
    {
        AddPackageInstall(runner).SafeFireAndForget();
    }

    private void TrackedDownloadService_OnDownloadAdded(object? sender, TrackedDownload e)
    {
        // Attach notification handlers
        // Use Changing because Changed might be called after the download is removed
        e.ProgressStateChanged += (s, state) =>
        {
            Debug.WriteLine($"Download {e.FileName} state changed to {state}");
            var download = s as TrackedDownload;

            switch (state)
            {
                case ProgressState.Success:
                    var imageFile = e
                        .DownloadDirectory.EnumerateFiles(
                            $"{Path.GetFileNameWithoutExtension(e.FileName)}.preview.*"
                        )
                        .FirstOrDefault();

                    notificationService
                        .ShowAsync(
                            NotificationKey.Download_Completed,
                            new Notification
                            {
                                Title = "Download Completed",
                                Body = $"Download of {e.FileName} completed successfully.",
                                BodyImagePath = imageFile?.FullPath,
                            },
                            action: new OpenFolderAction(e.DownloadDirectory.FullPath)
                        )
                        .SafeFireAndForget();

                    break;
                case ProgressState.Failed:
                    var msg = "";
                    if (download?.Exception is { } exception)
                    {
                        msg =
                            $"({exception.GetType().Name}) {exception.InnerException?.Message ?? exception.Message}";

                        if (
                            exception is EarlyAccessException
                            || exception.InnerException is EarlyAccessException
                        )
                        {
                            msg =
                                "This asset is in Early Access. Please check the asset page for more information.";
                        }
                        else if (
                            exception is CivitLoginRequiredException
                            || exception.InnerException is CivitLoginRequiredException
                        )
                        {
                            ShowCivitLoginRequiredDialog();
                            return;
                        }
                        else if (
                            exception is HuggingFaceLoginRequiredException
                            || exception.InnerException is HuggingFaceLoginRequiredException
                        )
                        {
                            ShowHuggingFaceLoginRequiredDialog();
                            return;
                        }
                        else if (
                            exception is CivitDownloadDisabledException
                            || exception.InnerException is CivitDownloadDisabledException
                        )
                        {
                            Dispatcher.UIThread.InvokeAsync(async () =>
                                await notificationService.ShowPersistentAsync(
                                    NotificationKey.Download_Failed,
                                    new Notification
                                    {
                                        Title = "Download Disabled",
                                        Body =
                                            $"The creator of {e.FileName} has disabled downloads on this file",
                                    },
                                    action: new ToggleProgressFlyoutAction()
                                )
                            );
                            return;
                        }
                    }

                    Dispatcher.UIThread.InvokeAsync(async () =>
                        await notificationService.ShowPersistentAsync(
                            NotificationKey.Download_Failed,
                            new Notification
                            {
                                Title = "Download Failed",
                                Body = $"Download of {e.FileName} failed: {msg}",
                            },
                            action: new ToggleProgressFlyoutAction()
                        )
                    );

                    break;
                case ProgressState.Cancelled:
                    notificationService
                        .ShowAsync(
                            NotificationKey.Download_Canceled,
                            new Notification
                            {
                                Title = "Download Cancelled",
                                Body = $"Download of {e.FileName} was cancelled.",
                            }
                        )
                        .SafeFireAndForget();
                    break;
            }
        };

        var vm = new DownloadProgressItemViewModel(trackedDownloadService, e);

        ProgressItems.Add(vm);
    }

    private void ShowCivitLoginRequiredDialog()
    {
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var errorDialog = new BetterContentDialog
            {
                Title = Resources.Label_DownloadFailed,
                Content = Resources.Label_CivitAiLoginRequired,
                PrimaryButtonText = "Go to Settings",
                SecondaryButtonText = "Close",
                DefaultButton = ContentDialogButton.Primary,
            };

            var result = await errorDialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                navigationService.NavigateTo<SettingsViewModel>(new SuppressNavigationTransitionInfo());
                await Task.Delay(100);
                settingsNavService.NavigateTo<AccountSettingsViewModel>(
                    new SuppressNavigationTransitionInfo()
                );
            }
        });
    }

    private void ShowHuggingFaceLoginRequiredDialog()
    {
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var errorDialog = new BetterContentDialog
            {
                Title = Resources.Label_DownloadFailed,
                Content = Resources.Label_HuggingFaceLoginRequired,
                PrimaryButtonText = "Go to Settings",
                SecondaryButtonText = "Close",
                DefaultButton = ContentDialogButton.Primary,
            };

            var result = await errorDialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                navigationService.NavigateTo<SettingsViewModel>(new SuppressNavigationTransitionInfo());
                await Task.Delay(100);
                settingsNavService.NavigateTo<AccountSettingsViewModel>(
                    new SuppressNavigationTransitionInfo()
                );
            }
        });
    }

    public void AddDownloads(IEnumerable<TrackedDownload> downloads)
    {
        foreach (var download in downloads)
        {
            if (ProgressItems.Any(vm => vm.Id == download.Id))
                continue;
            var vm = new DownloadProgressItemViewModel(trackedDownloadService, download);
            ProgressItems.Add(vm);
        }
    }

    private Task AddPackageInstall(IPackageModificationRunner packageModificationRunner)
    {
        if (ProgressItems.Any(vm => vm.Id == packageModificationRunner.Id))
            return Task.CompletedTask;

        var vm = new PackageInstallProgressItemViewModel(packageModificationRunner);
        ProgressItems.Add(vm);

        var showDialog = packageModificationRunner.ShowDialogOnStart || showDialogForNextPackageInstall;
        showDialogForNextPackageInstall = false;

        return showDialog ? vm.ShowProgressDialog() : Task.CompletedTask;
    }

    private void ShowFailedNotification(string title, string message)
    {
        notificationService.ShowPersistent(title, message, NotificationType.Error);
    }

    public void StartEventListener()
    {
        EventManager.Instance.ProgressChanged += OnProgressChanged;
    }

    public void ClearDownloads()
    {
        ProgressItems.RemoveAll(ProgressItems.Where(x => x.IsClearable));
    }

    private void OnProgressChanged(object? sender, ProgressItem e)
    {
        if (ProgressItems.Any(x => x.Id == e.ProgressId))
            return;

        ProgressItems.Add(new ProgressItemViewModel(e));
    }
}
