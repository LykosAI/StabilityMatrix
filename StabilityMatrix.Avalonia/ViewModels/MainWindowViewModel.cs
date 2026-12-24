using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using AsyncAwaitBestPractices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using MessagePipe;
using NLog;
using StabilityMatrix.Avalonia.Controls;
using StabilityMatrix.Avalonia.Helpers;
using StabilityMatrix.Avalonia.Languages;
using StabilityMatrix.Avalonia.MarkupExtensions;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.ViewModels.Dialogs;
using StabilityMatrix.Avalonia.ViewModels.Progress;
using StabilityMatrix.Avalonia.ViewModels.Settings;
using StabilityMatrix.Avalonia.Views;
using StabilityMatrix.Avalonia.Views.Dialogs;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Extensions;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Analytics;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api.Lykos.Analytics;
using StabilityMatrix.Core.Models.Notifications;
using StabilityMatrix.Core.Models.Settings;
using StabilityMatrix.Core.Models.Update;
using StabilityMatrix.Core.Services;
using StabilityMatrix.Core.Updater;
using TeachingTip = StabilityMatrix.Core.Models.Settings.TeachingTip;

namespace StabilityMatrix.Avalonia.ViewModels;

[View(typeof(MainWindow))]
public partial class MainWindowViewModel : ViewModelBase
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly ISettingsManager settingsManager;
    private readonly IServiceManager<ViewModelBase> dialogFactory;
    private readonly ITrackedDownloadService trackedDownloadService;
    private readonly IDiscordRichPresenceService discordRichPresenceService;
    private readonly IModelIndexService modelIndexService;
    private readonly Lazy<IModelDownloadLinkHandler> modelDownloadLinkHandler;
    private readonly INotificationService notificationService;
    private readonly IAppNotificationService appNotificationService;
    private readonly IAnalyticsHelper analyticsHelper;
    private readonly IUpdateHelper updateHelper;
    private readonly ISecretsManager secretsManager;
    private readonly INavigationService<MainWindowViewModel> navigationService;
    private readonly INavigationService<SettingsViewModel> settingsNavService;
    private readonly IDocumentationNavigationService documentationNavigationService;
    private readonly Lazy<IDistributedSubscriber<string, Uri>> showWindowSubscriber;
    private readonly IUvCacheService uvCacheService;
    private readonly IUvCachePurgeRunner uvCachePurgeRunner;
    private readonly RunningPackageService runningPackageService;
    public string Greeting => "Welcome to Avalonia!";

    [ObservableProperty]
    private PageViewModelBase? currentPage;

    [ObservableProperty]
    private object? selectedCategory;

    [ObservableProperty]
    public partial bool IsPaneOpen { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(QuickHideCommand))]
    public partial bool IsQuickHideHotkeyEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QuickHideKeyGesture))]
    public partial string QuickHideHotkeyGesture { get; set; } = "Ctrl+Shift+H";

    [ObservableProperty]
    public partial bool IsHolidayModeActive { get; set; }

    /// <summary>
    /// Whether to show falling snow. Off while a package runs, so it never competes with a generation for the GPU.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSnowing { get; set; }

    /// <summary>
    /// Parsed quick-hide gesture for the window's KeyBinding; falls back to the default
    /// when the stored gesture string is invalid (e.g. hand-edited settings).
    /// </summary>
    public KeyGesture QuickHideKeyGesture
    {
        get
        {
            try
            {
                return PlatformGestureExtension.Parse(QuickHideHotkeyGesture);
            }
            catch (Exception)
            {
                return PlatformGestureExtension.Parse("Ctrl+Shift+H");
            }
        }
    }

    [ObservableProperty]
    private List<PageViewModelBase> pages = new();

    [ObservableProperty]
    private List<PageViewModelBase> footerPages = new();

    public ProgressManagerViewModel ProgressManagerViewModel { get; init; }
    public UpdateViewModel UpdateViewModel { get; init; }
    public NotificationBannerViewModel NotificationBannerViewModel { get; init; }

    public double PaneWidth =>
        (Compat.IsWindows ? 0 : 20)
        + Cultures.Current switch
        {
            { Name: "it-IT" } => 250,
            { Name: "fr-FR" } => 250,
            { Name: "es" } => 250,
            { Name: "ru-RU" } => 250,
            { Name: "tr-TR" } => 235,
            { Name: "de" } => 250,
            { Name: "pt-PT" } => 300,
            { Name: "pt-BR" } => 260,
            { Name: "ko-KR" } => 235,
            { Name: "cs-CZ" } => 250,
            _ => 200,
        };

    public MainWindowViewModel(
        ISettingsManager settingsManager,
        IDiscordRichPresenceService discordRichPresenceService,
        IServiceManager<ViewModelBase> dialogFactory,
        ITrackedDownloadService trackedDownloadService,
        IModelIndexService modelIndexService,
        Lazy<IModelDownloadLinkHandler> modelDownloadLinkHandler,
        INotificationService notificationService,
        IAppNotificationService appNotificationService,
        IAnalyticsHelper analyticsHelper,
        IUpdateHelper updateHelper,
        ISecretsManager secretsManager,
        INavigationService<MainWindowViewModel> navigationService,
        INavigationService<SettingsViewModel> settingsNavService,
        IDocumentationNavigationService documentationNavigationService,
        Lazy<IDistributedSubscriber<string, Uri>> showWindowSubscriber,
        IUvCacheService uvCacheService,
        IUvCachePurgeRunner uvCachePurgeRunner,
        RunningPackageService runningPackageService
    )
    {
        this.settingsManager = settingsManager;
        this.dialogFactory = dialogFactory;
        this.discordRichPresenceService = discordRichPresenceService;
        this.trackedDownloadService = trackedDownloadService;
        this.modelIndexService = modelIndexService;
        this.modelDownloadLinkHandler = modelDownloadLinkHandler;
        this.notificationService = notificationService;
        this.appNotificationService = appNotificationService;
        this.analyticsHelper = analyticsHelper;
        this.updateHelper = updateHelper;
        this.secretsManager = secretsManager;
        this.navigationService = navigationService;
        this.settingsNavService = settingsNavService;
        this.documentationNavigationService = documentationNavigationService;
        this.showWindowSubscriber = showWindowSubscriber;
        this.uvCacheService = uvCacheService;
        this.uvCachePurgeRunner = uvCachePurgeRunner;
        this.runningPackageService = runningPackageService;
        ProgressManagerViewModel = dialogFactory.Get<ProgressManagerViewModel>();
        UpdateViewModel = dialogFactory.Get<UpdateViewModel>();
        NotificationBannerViewModel = new NotificationBannerViewModel(appNotificationService);

        EventManager.Instance.ShowChangelogRequested += OnShowChangelogRequested;
    }

    private void UpdateHolidayMode()
    {
        IsHolidayModeActive = settingsManager.Settings.IsHolidayModeActive;
        IsSnowing = IsHolidayModeActive && runningPackageService.RunningPackages.Count == 0;
    }

    private void OnShowChangelogRequested(object? sender, EventArgs e)
    {
        Dispatcher
            .UIThread.InvokeAsync(ShowChangelogDialogAsync)
            .SafeFireAndForget(ex => Logger.Error(ex, "Error showing changelog dialog"));
    }

    private async Task ShowChangelogDialogAsync()
    {
        var vm = dialogFactory.Get<ChangelogViewModel>();
        var dialog = new BetterContentDialog
        {
            Content = new ChangelogDialog { DataContext = vm },
            MaxDialogWidth = 1000,
            MaxDialogHeight = 750,
            FullSizeDesired = true,
            IsFooterVisible = false,
            CloseOnClickOutside = true,
            ContentVerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        await dialog.ShowAsync(App.TopLevel);
    }

    /// <summary>
    /// Shows a one-time "What's New" notice when the running version differs from the last
    /// seen version. On a fresh install / first run of the feature, the version is stored
    /// silently without showing a notice.
    /// </summary>
    private void ShowWhatsNewNoticeIfNeeded()
    {
        var currentVersionString = Compat.AppVersion.ToString();

        if (settingsManager.Settings.LastSeenChangelogVersion is not { } lastSeen)
        {
            // Fresh install / first run of this feature — store silently
            settingsManager.Transaction(s => s.LastSeenChangelogVersion = currentVersionString);
            return;
        }

        if (lastSeen == currentVersionString)
            return;

        settingsManager.Transaction(s => s.LastSeenChangelogVersion = currentVersionString);

        if (!settingsManager.Settings.ShowReleaseNotesAfterUpdate)
            return;

        notificationService.Show(
            string.Format(Resources.TextTemplate_UpdatedToVersion, Compat.AppVersion.ToDisplayString()),
            Resources.Label_SeeWhatsNew,
            NotificationType.Success,
            action: new ShowChangelogAction()
        );
    }

    public override void OnLoaded()
    {
        base.OnLoaded();

        // Set only if null, since this may be called again when content dialogs open
        CurrentPage ??= Pages.FirstOrDefault();
        SelectedCategory ??= Pages.FirstOrDefault();
    }

    /// <summary>
    /// Opens the documentation viewer. Bound to F1 as the app-wide help gesture, which is the
    /// global entry point now that documentation is not a sidebar item.
    /// </summary>
    [RelayCommand]
    private void OpenDocumentation()
    {
        documentationNavigationService.OpenDocumentation();
    }

    /// <summary>
    /// Opt-in privacy quick-hide for shared PCs, bound app-wide to the configurable
    /// quick-hide gesture. Minimizes the main window or, in Exit mode, hides it and
    /// shuts down immediately without confirmation prompts.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsQuickHideHotkeyEnabled))]
    private void QuickHide()
    {
        if (
            Application.Current?.ApplicationLifetime
            is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } mainWindow }
        )
        {
            return;
        }

        if (settingsManager.Settings.QuickHideMode is QuickHideMode.Exit)
        {
            // Hide first so the window is gone instantly while shutdown cleanup runs
            mainWindow.Hide();
            App.Shutdown(skipConfirmation: true);
        }
        else
        {
            mainWindow.WindowState = WindowState.Minimized;
        }
    }

    protected override async Task OnInitialLoadedAsync()
    {
        await base.OnLoadedAsync();

        // Skip if design mode
        if (Design.IsDesignMode)
            return;

        if (!await EnsureDataDirectory())
        {
            // False if user exited dialog, shutdown app
            App.Shutdown();
            return;
        }

        Task.Run(() => SharedFolders.SetupSharedModelFolders(settingsManager.ModelsDirectory))
            .SafeFireAndForget(ex =>
            {
                Logger.Error(ex, "Error setting up shared model folders");
            });

        Task.Run(() => CheckUvCacheSizeAsync())
            .SafeFireAndForget(ex =>
            {
                Logger.Error(ex, "Error checking uv cache size");
            });

        try
        {
            await modelDownloadLinkHandler.Value.StartListening();

            // Subscribe to show-window signals from other instances
            await showWindowSubscriber.Value.SubscribeAsync(
                Program.ShowWindowIpcKey,
                OnShowWindowSignalReceived
            );
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            Logger.Warn(ex, "Another instance is already running, shutting down");
            App.Shutdown();
            return;
        }

        settingsManager.RelayPropertyFor(
            this,
            vm => vm.IsPaneOpen,
            settings => settings.IsMainWindowSidebarOpen,
            true
        );

        settingsManager.RelayPropertyFor(
            this,
            vm => vm.IsQuickHideHotkeyEnabled,
            settings => settings.IsQuickHideHotkeyEnabled,
            true
        );

        settingsManager.RelayPropertyFor(
            this,
            vm => vm.QuickHideHotkeyGesture,
            settings => settings.QuickHideHotkeyGesture,
            true
        );

        settingsManager.RegisterPropertyChangedHandler(
            settings => settings.HolidayModeSetting,
            _ => Dispatcher.UIThread.Post(UpdateHolidayMode)
        );
        runningPackageService.RunningPackages.CollectionChanged += (_, _) =>
            Dispatcher.UIThread.Post(UpdateHolidayMode);
        UpdateHolidayMode();

        // Initialize Discord Rich Presence (this needs LibraryDir so is set here)
        discordRichPresenceService.UpdateState();

        // Ensure GPU compute capability is populated before other components check it
        // This must run early and be awaited to prevent race conditions with package initialization
        await Task.Run(AddComputeCapabilityIfNecessary);

        // Load in-progress downloads
        ProgressManagerViewModel.AddDownloads(trackedDownloadService.Downloads);

        // Index checkpoints if we dont have
        // Task.Run(() => settingsManager.IndexCheckpoints()).SafeFireAndForget();

        // Disable preload for now, might be causing https://github.com/LykosAI/StabilityMatrix/issues/249
        /*if (!App.IsHeadlessMode)
        {
            PreloadPages();
        }*/

        Program.StartupTimer.Stop();
        var startupTime = CodeTimer.FormatTime(Program.StartupTimer.Elapsed);
        Logger.Info($"App started ({startupTime})");

        // Show analytics notice if not seen
        if (
            settingsManager.Settings.Analytics.LastSeenConsentVersion is null
            || settingsManager.Settings.Analytics.LastSeenConsentAccepted is null
        )
        {
            var vm = dialogFactory.Get<AnalyticsOptInViewModel>();
            var result = await vm.GetDialog().ShowAsync();

            settingsManager.Transaction(s =>
            {
                s.Analytics.LastSeenConsentVersion = Compat.AppVersion;
                s.Analytics.LastSeenConsentAccepted = result == ContentDialogResult.Secondary;
            });

            if (result == ContentDialogResult.Secondary)
            {
                settingsManager.Transaction(s => s.Analytics.IsUsageDataEnabled, true);
            }
            else if (result is ContentDialogResult.Primary)
            {
                settingsManager.Transaction(s => s.Analytics.IsUsageDataEnabled, false);
            }
        }

        if (Program.Args.DebugOneClickInstall || settingsManager.Settings.InstalledPackages.Count == 0)
        {
            var viewModel = dialogFactory.Get<NewOneClickInstallViewModel>();
            var dialog = new BetterContentDialog
            {
                IsPrimaryButtonEnabled = false,
                IsSecondaryButtonEnabled = false,
                IsFooterVisible = false,
                FullSizeDesired = true,
                MinDialogHeight = 775,
                Content = new NewOneClickInstallDialog { DataContext = viewModel },
            };

            var firstDialogResult = await dialog.ShowAsync(App.TopLevel);

            if (firstDialogResult != ContentDialogResult.Primary)
            {
                analyticsHelper.TrackFirstTimeInstallAsync(null, null, true).SafeFireAndForget();
                return;
            }

            var recommendedModelsViewModel = dialogFactory.Get<RecommendedModelsViewModel>();
            dialog = new BetterContentDialog
            {
                IsPrimaryButtonEnabled = true,
                FullSizeDesired = true,
                MinDialogHeight = 900,
                PrimaryButtonText = Resources.Action_Download,
                CloseButtonText = Resources.Action_Close,
                DefaultButton = ContentDialogButton.Primary,
                PrimaryButtonCommand = recommendedModelsViewModel.DoImportCommand,
                Content = new RecommendedModelsDialog { DataContext = recommendedModelsViewModel },
            };

            await dialog.ShowAsync(App.TopLevel);

            EventManager.Instance.OnRecommendedModelsDialogClosed();

            var installedPackageNameMaybe = settingsManager.PackageInstallsInProgress.FirstOrDefault()
                ?? settingsManager.Settings.InstalledPackages.FirstOrDefault()?.PackageName;

            analyticsHelper
                .TrackFirstTimeInstallAsync(
                    installedPackageNameMaybe,
                    recommendedModelsViewModel
                        .RecommendedModels.Where(x => x.IsSelected)
                        .Select(x => x.CivitModel.Name)
                        .ToList(),
                    false
                )
                .SafeFireAndForget();
        }

        // Show what's new for updates
        if (settingsManager.Settings.UpdatingFromVersion is { } updatingFromVersion)
        {
            var currentVersion = Compat.AppVersion;

            notificationService.Show(
                "Update Successful",
                $"Stability Matrix has been updated from {updatingFromVersion.ToDisplayString()} to {currentVersion.ToDisplayString()}."
            );

            settingsManager.Transaction(s => s.UpdatingFromVersion = null);
        }

        // What's New post-update notice (one-time per version)
        ShowWhatsNewNoticeIfNeeded();

        // Start checking for updates
        await updateHelper.StartCheckingForUpdates();

        // Check for server-pushed notifications (non-blocking). The setup flag is captured now
        // because it flips below before the fetch finishes, and notifications that require setup
        // are meant to wait for the next session
        var setupCompletedInEarlierSession = settingsManager.Settings.FirstLaunchSetupComplete;
        Task.Run(async () =>
            {
                try
                {
                    var notification = await appNotificationService.CheckForNotificationsAsync(
                        setupCompletedInEarlierSession
                    );
                    if (notification is not null)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            NotificationBannerViewModel.Show(notification);
                        });
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Error checking for notifications");
                }
            })
            .SafeFireAndForget();

        if (!settingsManager.Settings.FirstLaunchSetupComplete)
        {
            settingsManager.Transaction(s => s.FirstLaunchSetupComplete = true);
        }

        // Periodic launch stats
        if (
            settingsManager.Settings.Analytics.IsUsageDataEnabled
            && (
                settingsManager.Settings.Analytics.LaunchDataLastSentAt is null
                || (DateTimeOffset.UtcNow - settingsManager.Settings.Analytics.LaunchDataLastSentAt)
                    > AnalyticsSettings.DefaultLaunchDataSendInterval
            )
        )
        {
            analyticsHelper
                .TrackAsync(
                    new LaunchAnalyticsRequest
                    {
                        Version = Compat.AppVersion.ToString(),
                        RuntimeIdentifier = RuntimeInformation.RuntimeIdentifier,
                        OsDescription = RuntimeInformation.OSDescription,
                    }
                )
                .ContinueWith(task =>
                {
                    if (!task.IsFaulted)
                    {
                        settingsManager.Transaction(s =>
                            s.Analytics.LaunchDataLastSentAt = DateTimeOffset.UtcNow
                        );
                    }
                })
                .SafeFireAndForget();
        }

        // Account migration notice
        Task.Run(async () =>
            {
                if (settingsManager.Settings.SeenTeachingTips.Contains(TeachingTip.LykosAccountMigrateTip))
                {
                    return;
                }

                var secrets = await secretsManager.LoadAsync();
                if (!secrets.HasLegacyLykosAccount() || secrets.LykosAccountV2 is not null)
                {
                    return;
                }

                // Show dialog
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var dialog = DialogHelper.CreateMarkdownDialog(Resources.Text_LykosAccountUpgradeNotice);

                    dialog.MaxDialogWidth = 600;
                    dialog.ContentMargin = new Thickness(32, 0);
                    dialog.PrimaryButtonText = Resources.Action_GoToSettings;
                    dialog.IsPrimaryButtonEnabled = true;
                    dialog.CloseButtonText = Resources.Action_Close;
                    dialog.DefaultButton = ContentDialogButton.Primary;

                    // Show dialog, nav to settings if primary
                    if (await dialog.ShowAsync() is ContentDialogResult.Primary)
                    {
                        navigationService.NavigateTo<SettingsViewModel>(
                            new SuppressNavigationTransitionInfo()
                        );
                        await Task.Delay(100);
                        settingsNavService.NavigateTo<AccountSettingsViewModel>(
                            new SuppressNavigationTransitionInfo()
                        );
                    }
                });

                // Mark as seen
                settingsManager.Transaction(s => s.SeenTeachingTips.Add(TeachingTip.LykosAccountMigrateTip));
            })
            .SafeFireAndForget(ex =>
            {
                Logger.Error(ex, "Error during account migration notice check");
            });

        await ShowMigrationTipIfNecessaryAsync();
    }

    private void PreloadPages()
    {
        // Preload pages with Preload attribute
        foreach (
            var page in Pages
                .Concat(FooterPages)
                .Where(p => p.GetType().GetCustomAttributes(typeof(PreloadAttribute), true).Any())
        )
        {
            Dispatcher
                .UIThread.InvokeAsync(
                    async () =>
                    {
                        var stopwatch = Stopwatch.StartNew();

                        // ReSharper disable once MethodHasAsyncOverload
                        page.OnLoaded();
                        await page.OnLoadedAsync();

                        // Get view
                        new ViewLocator().Build(page);

                        Logger.Trace(
                            $"Preloaded page {page.GetType().Name} in {stopwatch.Elapsed.TotalMilliseconds:F1}ms"
                        );
                    },
                    DispatcherPriority.Background
                )
                .ContinueWith(task =>
                {
                    if (task.Exception is { } exception)
                    {
                        Logger.Error(exception, "Error preloading page");
                        Debug.Fail(exception.Message);
                    }
                });
        }
    }

    /// <summary>
    /// Warns (or auto-purges, when opted in) when the uv cache exceeds the configured
    /// size limit. Runs once per startup; opt-in — a limit of 0 (the default) disables
    /// the check, since the size scan is expensive on large caches.
    /// </summary>
    private async Task CheckUvCacheSizeAsync()
    {
        var limitGb = settingsManager.Settings.UvCacheMaxSizeGb;
        if (limitGb <= 0)
            return;

        // Let the app's own startup IO settle before scanning, so the check never
        // competes with launch (matters most on spinning drives)
        await Task.Delay(TimeSpan.FromSeconds(15));

        var sizeBytes = await uvCacheService.GetSizeBytesAsync();
        if (sizeBytes < limitGb * SystemInfo.Gibibyte)
            return;

        if (settingsManager.Settings.IsUvCacheAutoPurgeEnabled)
        {
            // Progress shows in the Activity panel; the runner toasts the freed amount
            await uvCachePurgeRunner.RunPurgeAsync();
        }
        else
        {
            await notificationService.ShowAsync(
                NotificationKey.UvCache_OverLimit,
                new DesktopNotifications.Notification
                {
                    Title = Resources.Label_UvCacheOverLimit,
                    Body = string.Format(
                        Resources.TextTemplate_UvCacheOverLimit,
                        Core.Helper.Size.FormatBase10Bytes(sizeBytes)
                    ),
                },
                action: new PurgeUvCacheAction { SizeBytes = sizeBytes }
            );
        }
    }

    private void OnShowWindowSignalReceived(Uri _)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (
                Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                {
                    MainWindow: { } mainWindow
                }
            )
            {
                if (mainWindow.WindowState == WindowState.Minimized)
                {
                    mainWindow.WindowState = WindowState.Normal;
                }

                // Topmost toggle forces the window to front on Windows,
                // where SetForegroundWindow is restricted to the foreground process
                mainWindow.Topmost = true;
                mainWindow.Topmost = false;
                mainWindow.Activate();
            }
        });
    }

    /// <summary>
    /// Check if the data directory exists, if not, show the select data directory dialog.
    /// </summary>
    private async Task<bool> EnsureDataDirectory()
    {
        // If we can't find library, show selection dialog
        var foundInitially = settingsManager.TryFindLibrary();
        if (!foundInitially)
        {
            var result = await ShowSelectDataDirectoryDialog();
            if (!result)
                return false;
        }

        // Try to find library again, should be found now
        if (!settingsManager.TryFindLibrary())
        {
            throw new Exception("Could not find library after setting path");
        }

        // Tell LaunchPage to load any packages if they selected an existing directory
        if (!foundInitially)
        {
            EventManager.Instance.OnInstalledPackagesChanged();
        }

        // Check if there are old packages, if so show migration dialog
        // TODO: Migration dialog

        return true;
    }

    /// <summary>
    /// Return true if we should show the update available teaching tip
    /// </summary>
    public bool ShouldShowUpdateAvailableTeachingTip([NotNullWhen(true)] UpdateInfo? info)
    {
        if (info is null)
        {
            return false;
        }

        // If matching settings seen version, don't show
        if (info.Version == settingsManager.Settings.LastSeenUpdateVersion)
        {
            return false;
        }

        // Save that we have dismissed this update
        settingsManager.Transaction(
            s => s.LastSeenUpdateVersion = info.Version,
            ignoreMissingLibraryDir: true
        );

        return true;
    }

    /// <summary>
    /// Shows the select data directory dialog.
    /// </summary>
    /// <returns>true if path set successfully, false if user exited dialog.</returns>
    private async Task<bool> ShowSelectDataDirectoryDialog()
    {
        var viewModel = dialogFactory.Get<SelectDataDirectoryViewModel>();
        var dialog = new BetterContentDialog
        {
            IsPrimaryButtonEnabled = false,
            IsSecondaryButtonEnabled = false,
            IsFooterVisible = false,
            Content = new SelectDataDirectoryDialog { DataContext = viewModel },
        };

        var result = await dialog.ShowAsync(App.TopLevel);
        if (result == ContentDialogResult.Primary)
        {
            // 1. For portable mode, call settings.SetPortableMode()
            if (viewModel.IsPortableMode)
            {
                settingsManager.SetPortableMode();
            }
            // 2. For custom path, call settings.SetLibraryPath(path)
            else
            {
                settingsManager.SetLibraryPath(viewModel.DataDirectory);
            }
            // Indicate success
            return true;
        }

        return false;
    }

    public async Task ShowUpdateDialog()
    {
        var viewModel = dialogFactory.Get<UpdateViewModel>();
        var dialog = new BetterContentDialog
        {
            ContentVerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            IsSecondaryButtonEnabled = false,
            IsFooterVisible = false,
            Content = new UpdateDialog { DataContext = viewModel },
        };

        await viewModel.Preload();
        await dialog.ShowAsync();
    }

    private async Task ShowMigrationTipIfNecessaryAsync()
    {
        if (
            settingsManager.Settings.SeenTeachingTips.Contains(TeachingTip.SharedFolderMigrationTip)
            || settingsManager.Settings.InstalledPackages.Count == 0
        )
        {
            return;
        }

        var folderReference = DialogHelper.CreateMarkdownDialog(MarkdownSnippets.SharedFolderMigration);
        folderReference.CloseButtonText = Resources.Action_OK;
        await folderReference.ShowAsync();

        settingsManager.Transaction(s => s.SeenTeachingTips.Add(TeachingTip.SharedFolderMigrationTip));
    }

    private void AddComputeCapabilityIfNecessary()
    {
        try
        {
            if (settingsManager.Settings.PreferredGpu is not { IsNvidia: true, ComputeCapability: null })
                return;

            var newGpuInfos = HardwareHelper.IterGpuInfoNvidiaSmi();
            var matchedGpuInfo = newGpuInfos?.FirstOrDefault(x =>
                x.Name?.Equals(settingsManager.Settings.PreferredGpu.Name) ?? false
            );

            if (matchedGpuInfo is null)
            {
                return;
            }

            using var transaction = settingsManager.BeginTransaction();
            transaction.Settings.PreferredGpu = matchedGpuInfo;
        }
        catch (Exception)
        {
            // ignored
        }
    }
}
