using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reactive.Linq;
using System.Text.Json;
using AsyncAwaitBestPractices;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DynamicData;
using DynamicData.Binding;
using FluentAvalonia.UI.Controls;
using Injectio.Attributes;
using Microsoft.Extensions.Logging;
using Refit;
using StabilityMatrix.Avalonia.Animations;
using StabilityMatrix.Avalonia.Languages;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.Models.Inference;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.ViewModels.Dialogs;
using StabilityMatrix.Avalonia.ViewModels.Inference;
using StabilityMatrix.Avalonia.Views;
using StabilityMatrix.Core.Api;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Extensions;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Factory;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api;
using StabilityMatrix.Core.Models.Api.CivitTRPC;
using StabilityMatrix.Core.Models.Database;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.PackageModification;
using StabilityMatrix.Core.Models.Settings;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Avalonia.ViewModels.CheckpointBrowser;

[View(typeof(CivitDetailsPage))]
[ManagedService]
[RegisterTransient<CivitDetailsPageViewModel>]
public partial class CivitDetailsPageViewModel(
    ISettingsManager settingsManager,
    CivitCompatApiManager civitApi,
    ILogger<CivitDetailsPageViewModel> logger,
    INotificationService notificationService,
    INavigationService<MainWindowViewModel> navigationService,
    IModelIndexService modelIndexService,
    IServiceManager<ViewModelBase> vmFactory,
    IModelImportService modelImportService,
    IDownloadService downloadService,
    IPackageFactory packageFactory,
    IWorkflowLibraryIndex workflowLibraryIndex
) : DisposableViewModelBase
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowInferenceDefaultsSection),
        nameof(CivitUrl),
        nameof(IsWorkflowModel)
    )]
    public required partial CivitModel CivitModel { get; set; }

    /// <summary>
    /// Workflow models import into the workflow library rather than the models directory,
    /// and hide model-only surfaces such as bulk download.
    /// </summary>
    public bool IsWorkflowModel => CivitModel.Type is CivitModelType.Workflows;

    [ObservableProperty]
    public required partial List<int> ModelIdList { get; set; }

    /// <summary>
    /// Base models from the originating search. Empty for unfiltered or direct model navigation.
    /// </summary>
    public IReadOnlyList<string> BaseModelFilter { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoNext), nameof(CanGoPrevious))]
    public required partial int CurrentIndex { get; set; }

    /// <summary>
    /// True when there's at least one preview image to render. Drives layout — when false,
    /// the page collapses the carousel row so the description fills the space (e.g. when a
    /// model was recovered via the tRPC fallback, which doesn't return per-version images).
    /// </summary>
    [ObservableProperty]
    public partial bool HasImages { get; set; }

    private List<string> ignoredFileNameFormatVars =
    [
        "seed",
        "prompt",
        "negative_prompt",
        "lora_name",
        "model_hash",
        "sampler",
        "cfgscale",
        "steps",
        "width",
        "height",
        "project_type",
        "project_name",
    ];

    public IEnumerable<FileNameFormatVar> ModelFileNameFormatVars =>
        FileNameFormatProvider
            .GetSampleForModelBrowser()
            .Substitutions.Where(kv => !ignoredFileNameFormatVars.Contains(kv.Key))
            .Select(kv => new FileNameFormatVar { Variable = $"{{{kv.Key}}}", Example = kv.Value.Invoke() });

    private SourceCache<CivitImage, string> imageCache = new(x => x.Url);

    /// <summary>
    /// Image <c>meta</c> by image URL from <c>/model-versions/{id}</c>, by version id. Looked up by URL rather than
    /// written onto <see cref="CivitImage"/>, since navigating between models replaces the image objects.
    /// </summary>
    private readonly Dictionary<int, Task<Dictionary<string, JsonElement>>> imageMetaLoads = [];

    public IObservableCollection<ImageSource> ImageSources { get; set; } =
        new ObservableCollectionExtended<ImageSource>();

    private SourceCache<CivitModelVersion, int> modelVersionCache = new(x => x.Id);

    public IObservableCollection<ModelVersionViewModel> ModelVersions { get; set; } =
        new ObservableCollectionExtended<ModelVersionViewModel>();

    private SourceCache<CivitFile, int> civitFileCache = new(x => x.Id);

    public IObservableCollection<CivitFileViewModel> CivitFiles { get; set; } =
        new ObservableCollectionExtended<CivitFileViewModel>();

    [ObservableProperty]
    public partial ObservableCollection<CivitFileViewModel> SelectedFiles { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(LastUpdated),
        nameof(ShortSha256),
        nameof(BaseModelType),
        nameof(ModelFileNameFormat),
        nameof(IsEarlyAccess),
        nameof(CivitUrl)
    )]
    public partial ModelVersionViewModel? SelectedVersion { get; set; }

    [ObservableProperty]
    public partial string Description { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DescriptionRowSpan))]
    public partial string ModelVersionDescription { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowNsfw { get; set; }

    [ObservableProperty]
    public partial bool HideEarlyAccess { get; set; }

    [ObservableProperty]
    public partial bool ShowTrainingData { get; set; }

    [ObservableProperty]
    public partial bool HideInstalledModels { get; set; }

    [ObservableProperty]
    public partial string SelectedInstallLocation { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ObservableCollection<string> AvailableInstallLocations { get; set; } = [];

    [ObservableProperty]
    [CustomValidation(typeof(CivitDetailsPageViewModel), nameof(ValidateModelFileNameFormat))]
    public partial string? ModelFileNameFormat { get; set; }

    [ObservableProperty]
    public partial string? ModelNameFormatSample { get; set; }

    [ObservableProperty]
    public partial SamplerCardViewModel SamplerCardViewModel { get; set; } =
        vmFactory.Get<SamplerCardViewModel>(samplerCard =>
        {
            samplerCard.IsDimensionsEnabled = true;
            samplerCard.IsCfgScaleEnabled = true;
            samplerCard.IsSamplerSelectionEnabled = true;
            samplerCard.IsSchedulerSelectionEnabled = true;
            samplerCard.DenoiseStrength = 1.0d;
            samplerCard.EnableAddons = false;
            samplerCard.IsDenoiseStrengthEnabled = false;
        });

    [ObservableProperty]
    public partial bool IsInferenceDefaultsEnabled { get; set; } = false;

    public string LastUpdated =>
        SelectedVersion?.ModelVersion.PublishedAt?.ToString("g", CultureInfo.CurrentCulture) ?? string.Empty;

    public string ShortSha256 =>
        SelectedVersion?.ModelVersion.Files?.FirstOrDefault()?.Hashes.ShortSha256 ?? string.Empty;

    public string BaseModelType => SelectedVersion?.ModelVersion.BaseModel?.Trim() ?? string.Empty;

    public bool IsEarlyAccess => SelectedVersion?.ModelVersion.IsEarlyAccess ?? false;

    public string CivitUrl =>
        CivitaiUrlHelper.GetModelUrl(CivitModel.Id, CivitModel.Nsfw, SelectedVersion?.ModelVersion.Id);

    public int DescriptionRowSpan => string.IsNullOrWhiteSpace(ModelVersionDescription) ? 3 : 1;

    public bool ShowInferenceDefaultsSection => CivitModel.Type == CivitModelType.Checkpoint;

    public bool CanGoNext => CurrentIndex < ModelIdList.Count - 1;
    public bool CanGoPrevious => CurrentIndex > 0;

    protected override async Task OnInitialLoadedAsync()
    {
        if (
            !Design.IsDesignMode
            && (CivitModel.ModelVersions?.Select(x => x.Files).Any(x => x == null || x.Count == 0) ?? true)
        )
        {
            try
            {
                CivitModel = await civitApi.GetModelById(CivitModel.Id);
            }
            catch (ApiException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Model page was deleted from CivitAI — fall through to render whatever local
                // data we were navigated with instead of leaving a dead page (GH #1695).
                logger.LogWarning("CivitModel {Id} no longer exists on CivitAI (404)", CivitModel.Id);
                notificationService.Show(
                    "Model removed from CivitAI",
                    "This model's page no longer exists on CivitAI. Showing locally cached info. "
                        + "You can right-click the model card and select \"Disconnect from Source\" to stop seeing this.",
                    NotificationType.Warning
                );
            }
            catch (Exception e)
            {
                logger.LogError(e, "Failed to load CivitModel {Id}", CivitModel.Id);
                notificationService.Show(
                    Resources.Label_UnexpectedErrorOccurred,
                    e.Message,
                    NotificationType.Error
                );
            }
        }

        AddDisposable(
            settingsManager.RelayPropertyFor(
                this,
                vm => vm.ShowNsfw,
                settings => settings.ModelBrowserNsfwEnabled,
                true
            )
        );
        AddDisposable(
            settingsManager.RelayPropertyFor(
                this,
                vm => vm.HideEarlyAccess,
                settings => settings.HideEarlyAccessModels,
                true
            )
        );
        AddDisposable(
            settingsManager.RelayPropertyFor(
                this,
                vm => vm.ShowTrainingData,
                settings => settings.ShowTrainingDataInModelBrowser,
                true
            )
        );
        AddDisposable(
            settingsManager.RelayPropertyFor(
                this,
                vm => vm.HideInstalledModels,
                settings => settings.HideInstalledModelsInModelBrowser,
                true
            )
        );

        AddDisposable(
            settingsManager.RelayPropertyFor(
                this,
                vm => vm.ModelFileNameFormat,
                settings => settings.CivitModelBrowserFileNamePattern,
                true
            )
        );

        AddDisposable(
            this.WhenPropertyChanged(vm => vm.ModelFileNameFormat)
                .Throttle(TimeSpan.FromMilliseconds(50))
                .ObserveOn(SynchronizationContext.Current)
                .Subscribe(formatProperty =>
                {
                    var provider = new FileNameFormatProvider
                    {
                        CivitModel = CivitModel,
                        CivitModelVersion = SelectedVersion?.ModelVersion,
                        CivitFile = SelectedVersion?.ModelVersion.Files?.FirstOrDefault(),
                    };

                    var template = formatProperty.Value ?? string.Empty;

                    if (
                        !string.IsNullOrEmpty(template)
                        && provider.Validate(template) == ValidationResult.Success
                    )
                    {
                        var format = FileNameFormat.Parse(template, provider);
                        ModelNameFormatSample = "Example: " + format.GetFileName() + ".safetensors";
                    }
                    else
                    {
                        // Use default format if empty
                        var defaultFormat = FileNameFormat.Parse(
                            FileNameFormat.DefaultModelBrowserTemplate,
                            provider
                        );
                        ModelNameFormatSample = "Example: " + defaultFormat.GetFileName() + ".safetensors";
                    }
                })
        );

        var earlyAccessPredicate = Observable
            .FromEventPattern<PropertyChangedEventArgs>(this, nameof(PropertyChanged))
            .Where(x => x.EventArgs.PropertyName is nameof(HideEarlyAccess) or nameof(HideInstalledModels))
            .Select(_ => (Func<ModelVersionViewModel, bool>)ShouldIncludeVersion)
            .StartWith(ShouldIncludeVersion)
            .ObserveOn(SynchronizationContext.Current)
            .AsObservable();

        AddDisposable(
            modelVersionCache
                .Connect()
                .DeferUntilLoaded()
                .Transform(modelVersion => new ModelVersionViewModel(
                    modelIndexService,
                    modelVersion,
                    CivitModel.Type
                ))
                .DisposeMany()
                .Filter(earlyAccessPredicate)
                .SortAndBind(
                    ModelVersions,
                    SortExpressionComparer<ModelVersionViewModel>.Descending(v => v.ModelVersion.PublishedAt)
                )
                .ObserveOn(SynchronizationContext.Current!)
                .DisposeMany()
                .Subscribe()
        );

        var showNsfwPredicate = Observable
            .FromEventPattern<PropertyChangedEventArgs>(this, nameof(PropertyChanged))
            .Where(x => x.EventArgs.PropertyName is nameof(ShowNsfw))
            .Select(_ => (Func<CivitImage, bool>)ShouldShowNsfw)
            .StartWith(ShouldShowNsfw)
            .ObserveOn(SynchronizationContext.Current)
            .AsObservable();

        AddDisposable(
            imageCache
                .Connect()
                .Filter(showNsfwPredicate)
                .Filter(img => img.Type == "image")
                .Transform(x => new ImageSource(new Uri(x.Url)))
                .Bind(ImageSources)
                .ObserveOn(SynchronizationContext.Current!)
                .DisposeMany()
                .Subscribe()
        );

        // Mirror the same filter chain to drive HasImages — used by the view to collapse
        // the carousel row when nothing's there to show.
        AddDisposable(
            imageCache
                .Connect()
                .Filter(showNsfwPredicate)
                .Filter(img => img.Type == "image")
                .ToCollection()
                .ObserveOn(SynchronizationContext.Current!)
                .Subscribe(c => HasImages = c.Count > 0)
        );

        var includeTrainingDataPredicate = Observable
            .FromEventPattern<PropertyChangedEventArgs>(this, nameof(PropertyChanged))
            .Where(x => x.EventArgs.PropertyName is nameof(ShowTrainingData))
            .Select(_ => (Func<CivitFile, bool>)(ShouldIncludeCivitFile))
            .StartWith(ShouldIncludeCivitFile)
            .ObserveOn(SynchronizationContext.Current)
            .AsObservable();

        AddDisposable(
            civitFileCache
                .Connect()
                .Filter(includeTrainingDataPredicate)
                .Transform(file =>
                {
                    var fileVm = new CivitFileViewModel(
                        modelIndexService,
                        settingsManager,
                        file,
                        vmFactory,
                        DownloadModelAsync,
                        deleteActionOverride: IsWorkflowModel ? DeleteWorkflowFilesAsync : null
                    )
                    {
                        InstallLocations = new ObservableCollection<string>(LoadInstallLocations(file)),
                    };

                    if (IsWorkflowModel)
                    {
                        RefreshWorkflowFileInstallStateAsync(fileVm).SafeFireAndForget();
                    }

                    return fileVm;
                })
                .Bind(CivitFiles)
                .ObserveOn(SynchronizationContext.Current!)
                .DisposeMany()
                .Subscribe()
        );

        modelVersionCache.EditDiff(CivitModel.ModelVersions ?? [], (a, b) => a.Id == b.Id);

        SelectedVersion = ModelVersions.FirstOrDefault();
        Description = $"""<html><body class="markdown-body">{CivitModel.Description}</body></html>""";

        if (IsWorkflowModel)
        {
            RefreshWorkflowVersionInstallStatesAsync().SafeFireAndForget();
        }
    }

    [RelayCommand]
    private void GoBack() => navigationService.GoBack();

    public async Task DownloadModelAsync(CivitFileViewModel viewModel, string? locationKey = null)
    {
        if (IsWorkflowModel)
        {
            await DownloadWorkflowAsync(viewModel);
            return;
        }

        DirectoryPath? finalDestinationDir = null;
        var effectiveLocationKeyForPreference = string.Empty;

        switch (locationKey)
        {
            case null:
            {
                var preferenceUsed = false;
                if (
                    settingsManager.Settings.ModelTypeDownloadPreferences.TryGetValue(
                        CivitModel.Type.ToString(),
                        out var preference
                    )
                )
                {
                    if (
                        preference.SelectedInstallLocation == "Custom..."
                        && !string.IsNullOrWhiteSpace(preference.CustomInstallLocation)
                    )
                    {
                        finalDestinationDir = new DirectoryPath(preference.CustomInstallLocation);
                        effectiveLocationKeyForPreference = "Custom...";
                        preferenceUsed = true;
                    }
                    else if (
                        !string.IsNullOrWhiteSpace(preference.SelectedInstallLocation)
                        && viewModel.InstallLocations.Contains(preference.SelectedInstallLocation)
                    )
                    {
                        var basePath = new DirectoryPath(settingsManager.ModelsDirectory);
                        finalDestinationDir = new DirectoryPath(
                            Path.Combine(
                                basePath.ToString(),
                                preference
                                    .SelectedInstallLocation.Replace("Models\\", "")
                                    .Replace("Models/", "")
                            )
                        );
                        effectiveLocationKeyForPreference = preference.SelectedInstallLocation;
                        preferenceUsed = true;
                    }
                }

                if (!preferenceUsed)
                {
                    finalDestinationDir = GetSharedFolderPath(
                        settingsManager.ModelsDirectory,
                        viewModel.CivitFile.Type,
                        CivitModel.Type,
                        CivitModel.BaseModelType,
                        viewModel.CivitFile.Name
                    );
                    effectiveLocationKeyForPreference = viewModel.InstallLocations.FirstOrDefault(loc =>
                        loc != "Custom..."
                        && finalDestinationDir
                            .ToString()
                            .Contains(loc.Replace("Models\\", "").Replace("Models/", ""))
                    ) ?? viewModel.InstallLocations.First();
                }

                break;
            }
            case "Custom...":
            {
                effectiveLocationKeyForPreference = "Custom...";
                var files = await App.StorageProvider.OpenFolderPickerAsync(
                    new FolderPickerOpenOptions
                    {
                        Title = "Select Download Folder",
                        AllowMultiple = false,
                        SuggestedStartLocation = await App.StorageProvider.TryGetFolderFromPathAsync(
                            Path.Combine(
                                settingsManager.ModelsDirectory,
                                CivitModel.Type.ConvertTo<SharedFolderType>().GetStringValue()
                            )
                        ),
                    }
                );

                if (files.FirstOrDefault()?.TryGetLocalPath() is { } customPath)
                {
                    finalDestinationDir = new DirectoryPath(customPath);
                }
                else
                {
                    return;
                }

                break;
            }
            default:
            {
                effectiveLocationKeyForPreference = locationKey;
                var basePath = new DirectoryPath(settingsManager.ModelsDirectory);
                finalDestinationDir = new DirectoryPath(
                    Path.Combine(
                        basePath.ToString(),
                        locationKey.Replace("Models\\", "").Replace("Models/", "")
                    )
                );
                break;
            }
        }

        if (finalDestinationDir is null)
        {
            notificationService.Show(
                Resources.Label_UnexpectedErrorOccurred,
                "Could not determine final destination directory.",
                NotificationType.Error
            );
            return;
        }

        var fileNameOverride = ParseFileNameFormat(
            CivitModel,
            SelectedVersion?.ModelVersion,
            viewModel.CivitFile
        );

        var downloadStarted = await modelImportService.DoImport(
            CivitModel,
            finalDestinationDir,
            SelectedVersion?.ModelVersion,
            viewModel.CivitFile,
            fileNameOverride,
            inferenceDefaults: IsInferenceDefaultsEnabled ? SamplerCardViewModel : null,
            onImportComplete: () =>
                TryMoveDownloadedCheckpointToDiffusionModelsIfNeededAsync(
                    viewModel.CivitFile,
                    finalDestinationDir
                )
        );

        if (downloadStarted)
        {
            notificationService.Show(
                Resources.Label_DownloadStarted,
                string.Format(
                    Resources.Label_DownloadWillBeSavedToLocation,
                    viewModel.CivitFile.Name,
                    finalDestinationDir.JoinFile(fileNameOverride).Directory
                )
            );
        }

        if (CivitModel.Type != CivitModelType.Unknown)
        {
            var modelTypeKey = CivitModel.Type.ToString();
            var newPreference = new LastDownloadLocationInfo
            {
                SelectedInstallLocation = effectiveLocationKeyForPreference,
                CustomInstallLocation =
                    (effectiveLocationKeyForPreference == "Custom...")
                        ? finalDestinationDir.ToString()
                        : null,
            };
            settingsManager.Transaction(s =>
            {
                s.ModelTypeDownloadPreferences[modelTypeKey] = newPreference;
            });
        }
    }

    /// <summary>
    /// Imports a workflow file into the workflow library: downloads the archive, extracts the
    /// contained workflow jsons, and embeds library metadata in each.
    /// </summary>
    private async Task DownloadWorkflowAsync(CivitFileViewModel viewModel)
    {
        if (SelectedVersion?.ModelVersion is not { } modelVersion)
        {
            notificationService.Show(
                new Notification(
                    "No version selected",
                    "Select a version to import this workflow from",
                    NotificationType.Warning
                )
            );
            return;
        }

        var runner = new PackageModificationRunner
        {
            ShowDialogOnStart = true,
            ModificationCompleteTitle = Resources.Label_WorkflowImported,
            ModificationCompleteMessage = Resources.Label_FinishedImportingWorkflow,
        };
        EventManager.Instance.OnPackageInstallProgressAdded(runner);

        var downloadStep = new DownloadCivitWorkflowStep(
            CivitModel,
            modelVersion,
            viewModel.CivitFile,
            downloadService,
            settingsManager
        );

        await runner.ExecuteSteps([downloadStep]);

        if (runner.Failed)
            return;

        notificationService.Show(
            Resources.Label_WorkflowImported,
            Resources.Label_WorkflowImportComplete,
            NotificationType.Success
        );

        EventManager.Instance.OnWorkflowInstalled();

        await RefreshWorkflowVersionInstallStatesAsync();
        foreach (var fileVm in CivitFiles)
        {
            RefreshWorkflowFileInstallStateAsync(fileVm).SafeFireAndForget();
        }

        // Offer custom node installs when the imported workflows need any the user can act on
        if (await WorkflowNodesDialogViewModel.HasRequiredPacksAsync(downloadStep.ImportedFiles))
        {
            await WorkflowNodesDialogViewModel.ShowDialogAsync(
                settingsManager,
                packageFactory,
                downloadStep.ImportedFiles,
                onlyWhenActionable: true
            );
        }
    }

    /// <summary>
    /// Sets a file row's installed state from the workflow library
    /// (workflow imports never enter the hash-based model index).
    /// </summary>
    private async Task RefreshWorkflowFileInstallStateAsync(CivitFileViewModel fileVm)
    {
        if (SelectedVersion?.ModelVersion.Id is not { } versionId)
            return;

        var files = await workflowLibraryIndex.GetInstalledFilesAsync(CivitModel.Id, versionId);

        Dispatcher.UIThread.Post(() => fileVm.IsInstalled = files.Count > 0);
    }

    /// <summary>
    /// Sets the version pills' installed state from the workflow library.
    /// </summary>
    private async Task RefreshWorkflowVersionInstallStatesAsync()
    {
        var installed = await workflowLibraryIndex.GetInstalledCivitVersionsAsync();
        var installedVersions = installed.GetValueOrDefault(CivitModel.Id);

        Dispatcher.UIThread.Post(() =>
        {
            foreach (var versionVm in ModelVersions)
            {
                versionVm.IsInstalled = installedVersions?.Contains(versionVm.ModelVersion.Id) == true;
            }
        });
    }

    /// <summary>
    /// Deletes the library files imported from the selected version of this workflow model,
    /// along with their preview sidecars, after confirmation.
    /// </summary>
    private async Task DeleteWorkflowFilesAsync(CivitFileViewModel fileVm)
    {
        var files = await workflowLibraryIndex.GetInstalledFilesAsync(
            CivitModel.Id,
            SelectedVersion?.ModelVersion.Id
        );

        var paths = new List<string>();
        foreach (var file in files.Where(File.Exists))
        {
            paths.Add(file);

            if (Path.GetDirectoryName(file) is { } directory)
            {
                paths.AddRange(
                    Directory.EnumerateFiles(directory, $"{Path.GetFileNameWithoutExtension(file)}.preview.*")
                );
            }
        }

        if (paths.Count == 0)
            return;

        var confirmDeleteVm = vmFactory.Get<ConfirmDeleteDialogViewModel>();
        confirmDeleteVm.PathsToDelete = paths;

        if (await confirmDeleteVm.GetDialog().ShowAsync() != ContentDialogResult.Primary)
            return;

        try
        {
            await confirmDeleteVm.ExecuteCurrentDeleteOperationAsync(failFast: true);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to delete workflow files for {ModelName}", CivitModel.Name);
            return;
        }

        fileVm.IsInstalled = false;

        // Invalidates the library index and reloads the workflows page
        EventManager.Instance.OnWorkflowInstalled();

        await RefreshWorkflowVersionInstallStatesAsync();
    }

    [RelayCommand]
    private async Task ShowBulkDownloadDialogAsync()
    {
        var dialogVm = vmFactory.Get<ConfirmBulkDownloadDialogViewModel>(vm => vm.Model = CivitModel);
        var dialog = dialogVm.GetDialog();
        var result = await dialog.ShowAsync();

        if (result != ContentDialogResult.Primary)
            return;

        var startedCount = 0;

        foreach (var file in dialogVm.FilesToDownload)
        {
            var sharedFolderPath = GetSharedFolderPath(
                new DirectoryPath(settingsManager.ModelsDirectory),
                file.FileViewModel.CivitFile.Type,
                CivitModel.Type,
                CivitModel.BaseModelType,
                file.FileViewModel.CivitFile.Name
            );

            var folderName = Path.GetInvalidFileNameChars()
                .Aggregate(CivitModel.Name, (current, c) => current.Replace(c, '_'));

            var destinationDir = new DirectoryPath(sharedFolderPath, folderName);
            destinationDir.Create();

            var fileNameOverride = ParseFileNameFormat(
                CivitModel,
                file.ModelVersion,
                file.FileViewModel.CivitFile
            );

            var downloadStarted = await modelImportService.DoImport(
                CivitModel,
                destinationDir,
                file.ModelVersion,
                file.FileViewModel.CivitFile,
                fileNameOverride,
                onImportComplete: () =>
                    TryMoveDownloadedCheckpointToDiffusionModelsIfNeededAsync(
                        file.FileViewModel.CivitFile,
                        destinationDir
                    ),
                // Skip duplicates silently rather than prompting once per file
                duplicateHandling: DuplicateDownloadHandling.Skip
            );

            if (downloadStarted)
            {
                startedCount++;
            }
        }

        if (startedCount > 0)
        {
            notificationService.Show(
                Resources.Label_BulkDownloadStarted,
                string.Format(Resources.Label_BulkDownloadStartedMessage, startedCount),
                NotificationType.Success
            );
        }
    }

    [RelayCommand]
    private async Task ShowImageDialog(ImageSource? image)
    {
        if (image is null)
            return;

        var currentIndex = ImageSources.IndexOf(image);

        // Preload
        await image.GetBitmapAsync();

        var vm = vmFactory.Get<ImageViewerViewModel>();
        vm.ImageSource = image;

        var url = image.RemoteUrl;
        if (url is null)
            return;

        vm.CivitImageMetadata = await GetCivitImageMetadataAsync(image);

        using var onNext = Observable
            .FromEventPattern<DirectionalNavigationEventArgs>(
                vm,
                nameof(ImageViewerViewModel.NavigationRequested)
            )
            .ObserveOn(SynchronizationContext.Current)
            .Subscribe(ctx =>
            {
                Dispatcher
                    .UIThread.InvokeAsync(async () =>
                    {
                        var sender = (ImageViewerViewModel)ctx.Sender!;
                        var newIndex = currentIndex + (ctx.EventArgs.IsNext ? 1 : -1);

                        if (newIndex >= 0 && newIndex < ImageSources.Count)
                        {
                            var newImageSource = ImageSources[newIndex];

                            // Preload
                            await newImageSource.GetBitmapAsync();
                            await newImageSource.GetOrRefreshTemplateKeyAsync();
                            sender.ImageSource = newImageSource;

                            sender.CivitImageMetadata = null;
                            sender.CivitImageMetadata = await GetCivitImageMetadataAsync(newImageSource);

                            currentIndex = newIndex;
                        }
                    })
                    .SafeFireAndForget();
            });

        vm.NavigateToModelRequested += VmOnNavigateToModelRequested;

        await vm.GetDialog().ShowAsync();
    }

    [RelayCommand]
    private void SearchByAuthor()
    {
        navigationService.GoBack();
        EventManager.Instance.OnNavigateAndFindCivitAuthorRequested(CivitModel.Creator?.Username);
    }

    [RelayCommand]
    private async Task DeleteModelVersion(CivitModelVersion modelVersion)
    {
        if (modelVersion.Files == null)
            return;

        var pathsToDelete = new List<string>();

        foreach (var file in modelVersion.Files)
        {
            // Include every indexed file in the confirmation, including supporting components.
            if (file is not { Hashes.BLAKE3: not null })
                continue;

            var matchingModels = (await modelIndexService.FindByHashAsync(file.Hashes.BLAKE3)).ToList();

            if (matchingModels.Count == 0)
            {
                await modelIndexService.RefreshIndex();
                matchingModels = (await modelIndexService.FindByHashAsync(file.Hashes.BLAKE3)).ToList();
            }

            if (matchingModels.Count == 0)
            {
                logger.LogWarning(
                    "No matching models found for file {FileName} with hash {Hash}",
                    file.Name,
                    file.Hashes.BLAKE3
                );
                continue;
            }

            foreach (var localModel in matchingModels)
            {
                var checkpointPath = new FilePath(localModel.GetFullPath(settingsManager.ModelsDirectory));
                if (File.Exists(checkpointPath))
                {
                    pathsToDelete.Add(checkpointPath);
                }

                var previewPath = localModel.GetPreviewImageFullPath(settingsManager.ModelsDirectory);
                if (File.Exists(previewPath))
                {
                    pathsToDelete.Add(previewPath);
                }

                var cmInfoPath = checkpointPath.ToString().Replace(checkpointPath.Extension, ".cm-info.json");
                if (File.Exists(cmInfoPath))
                {
                    pathsToDelete.Add(cmInfoPath);
                }
            }
        }

        var confirmDeleteVm = vmFactory.Get<ConfirmDeleteDialogViewModel>();
        confirmDeleteVm.PathsToDelete = pathsToDelete;

        var dialog = confirmDeleteVm.GetDialog();
        var result = await dialog.ShowAsync();

        if (result != ContentDialogResult.Primary)
            return;

        try
        {
            await confirmDeleteVm.ExecuteCurrentDeleteOperationAsync(failFast: true);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to delete model files for {ModelName}", modelVersion.Name);
        }
        finally
        {
            await modelIndexService.RefreshIndex();
        }
    }

    [RelayCommand]
    public Task NextModel() => CanGoNext ? NavigateToModelByIndexOffset(1) : Task.CompletedTask;

    [RelayCommand]
    public Task PreviousModel() => CanGoPrevious ? NavigateToModelByIndexOffset(-1) : Task.CompletedTask;

    private async Task NavigateToModelByIndexOffset(int offset)
    {
        var newIndex = CurrentIndex + offset;

        while (newIndex >= 0 && newIndex < ModelIdList.Count)
        {
            var modelId = ModelIdList[newIndex];

            CivitModel newModel;
            try
            {
                newModel = await civitApi.GetModelById(modelId);
            }
            catch (ApiException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Model page was deleted from CivitAI — skip past it in the same direction
                // instead of getting stuck on an error at this index (GH #1695)
                logger.LogWarning("CivitModel {Id} no longer exists on CivitAI (404); skipping", modelId);
                newIndex += Math.Sign(offset);
                continue;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Failed to load CivitModel {Id}", modelId);
                notificationService.Show(
                    Resources.Label_UnexpectedErrorOccurred,
                    e.Message,
                    NotificationType.Error
                );
                return;
            }

            CivitModel = newModel;
            CurrentIndex = newIndex;

            // reload caches for new model
            modelVersionCache.EditDiff(CivitModel.ModelVersions ?? [], (a, b) => a.Id == b.Id);
            SelectedVersion = ModelVersions.FirstOrDefault();

            imageCache.EditDiff(SelectedVersion?.ModelVersion.Images ?? [], (a, b) => a.Url == b.Url);
            civitFileCache.EditDiff(SelectedVersion?.ModelVersion.Files ?? [], (a, b) => a.Id == b.Id);

            Description = $"""<html><body class="markdown-body">{CivitModel.Description}</body></html>""";
            ModelVersionDescription = string.IsNullOrWhiteSpace(SelectedVersion?.ModelVersion.Description)
                ? string.Empty
                : $"""<html><body class="markdown-body">{SelectedVersion.ModelVersion.Description}</body></html>""";
            return;
        }

        notificationService.Show(
            "Model removed from CivitAI",
            "The remaining models in this direction are no longer available on CivitAI.",
            NotificationType.Warning
        );
    }

    private void VmOnNavigateToModelRequested(object? sender, int modelId)
    {
        if (sender is not ImageViewerViewModel vm)
            return;

        var detailsPageVm = vmFactory.Get<CivitDetailsPageViewModel>(x =>
            x.CivitModel = new CivitModel { Id = modelId }
        );
        navigationService.NavigateTo(detailsPageVm, BetterSlideNavigationTransition.PageSlideFromRight);

        vm.NavigateToModelRequested -= VmOnNavigateToModelRequested;
        vm.OnCloseButtonClick();
    }

    private bool ShouldIncludeCivitFile(CivitFile file)
    {
        // Workflow models publish their payload as archive/workflow files, not model weights
        if (IsWorkflowModel)
            return true;

        if (ShowTrainingData)
            return true;

        return file.Type.IsDownloadableModelFile();
    }

    partial void OnSelectedVersionChanged(ModelVersionViewModel? value)
    {
        imageCache.EditDiff(value?.ModelVersion.Images ?? [], (a, b) => a.Url == b.Url);
        civitFileCache.EditDiff(value?.ModelVersion.Files ?? [], (a, b) => a.Id == b.Id);
        SelectedFiles = new ObservableCollection<CivitFileViewModel>([CivitFiles.FirstOrDefault()]);

        ModelVersionDescription = string.IsNullOrWhiteSpace(value?.ModelVersion.Description)
            ? string.Empty
            : $"""<html><body class="markdown-body">{value.ModelVersion.Description}</body></html>""";
    }

    public override void OnUnloaded()
    {
        ModelVersions.ForEach(x => x.Dispose());
        CivitFiles.ForEach(x => x.Dispose());
        Dispose(true);
        base.OnUnloaded();
    }

    public static ValidationResult ValidateModelFileNameFormat(string? format, ValidationContext context)
    {
        return FileNameFormatProvider.GetSampleForModelBrowser().Validate(format ?? string.Empty);
    }

    private bool ShouldShowNsfw(CivitImage? image)
    {
        if (Design.IsDesignMode)
            return true;

        if (image == null)
            return false;

        return image.NsfwLevel switch
        {
            null or <= 1 => true,
            _ => ShowNsfw,
        };
    }

    private bool ShouldIncludeVersion(ModelVersionViewModel? versionVm)
    {
        if (Design.IsDesignMode)
            return true;

        if (versionVm == null)
            return false;

        var version = versionVm.ModelVersion;

        if (
            BaseModelFilter.Count > 0
            && !BaseModelFilter.Contains(version.BaseModel, StringComparer.OrdinalIgnoreCase)
        )
            return false;

        if (HideInstalledModels && versionVm.IsInstalled)
            return false;

        return !version.IsEarlyAccess || !HideEarlyAccess;
    }

    private ObservableCollection<string> LoadInstallLocations(CivitFile selectedFile)
    {
        if (Design.IsDesignMode)
            return ["Models/StableDiffusion", "Custom..."];

        if (IsWorkflowModel)
        {
            return [Path.GetFileName(settingsManager.WorkflowDirectory)];
        }

        var installLocations = new List<string>();

        var rootModelsDirectory = new DirectoryPath(settingsManager.ModelsDirectory);

        var downloadDirectory = GetSharedFolderPath(
            rootModelsDirectory,
            selectedFile.Type,
            CivitModel.Type,
            CivitModel.BaseModelType,
            selectedFile.Name
        );

        if (!downloadDirectory.ToString().EndsWith("Unknown"))
        {
            installLocations.Add(
                Path.Combine("Models", Path.GetRelativePath(rootModelsDirectory, downloadDirectory))
            );
            foreach (
                var directory in downloadDirectory.EnumerateDirectories(
                    "*",
                    EnumerationOptionConstants.AllDirectories
                )
            )
            {
                installLocations.Add(
                    Path.Combine("Models", Path.GetRelativePath(rootModelsDirectory, directory))
                );
            }
        }

        var isGguf = Path.GetExtension(selectedFile.Name).Equals(".gguf", StringComparison.OrdinalIgnoreCase);

        if (
            downloadDirectory.ToString().EndsWith(SharedFolderType.DiffusionModels.GetStringValue())
            && !isGguf
        )
        {
            // also add StableDiffusion in case we have an AIO version
            // (not for GGUFs, which are always UNet-only)
            var stableDiffusionDirectory = rootModelsDirectory.JoinDir(
                SharedFolderType.StableDiffusion.GetStringValue()
            );
            installLocations.Add(
                Path.Combine("Models", Path.GetRelativePath(rootModelsDirectory, stableDiffusionDirectory))
            );
        }

        installLocations.Add("Custom...");
        return new ObservableCollection<string>(
            installLocations.OrderBy(s => s.Replace(Path.DirectorySeparatorChar.ToString(), string.Empty))
        );
    }

    private static DirectoryPath GetSharedFolderPath(
        DirectoryPath rootModelsDirectory,
        CivitFileType? fileType,
        CivitModelType modelType,
        string? baseModelType,
        string? fileName = null
    ) =>
        rootModelsDirectory.JoinDir(
            (fileType ?? CivitFileType.Unknown)
                .GetSharedFolderType(modelType, baseModelType, fileName)
                .GetStringValue()
        );

    private async Task TryMoveDownloadedCheckpointToDiffusionModelsIfNeededAsync(
        CivitFile civitFile,
        DirectoryPath requestedDestinationDir
    )
    {
        if (!civitFile.Type.IsModelWeights() || CivitModel.Type is not CivitModelType.Checkpoint)
        {
            return;
        }

        if (!settingsManager.IsLibraryDirSet)
        {
            return;
        }

        if (!Path.GetExtension(civitFile.Name).Equals(".safetensors", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(civitFile.Hashes.BLAKE3))
        {
            return;
        }

        try
        {
            await modelIndexService.RefreshIndex();

            var matchingModels = (await modelIndexService.FindByHashAsync(civitFile.Hashes.BLAKE3)).ToList();
            if (matchingModels.Count == 0)
            {
                return;
            }

            var modelsRoot = new DirectoryPath(settingsManager.ModelsDirectory);
            if (!IsPathWithinDirectory(requestedDestinationDir, modelsRoot))
            {
                return;
            }

            var sourceModel = PickMostLikelyDownloadedModel(
                matchingModels,
                modelsRoot,
                requestedDestinationDir
            );
            if (sourceModel is null)
            {
                return;
            }

            var sourceModelPath = new FilePath(sourceModel.GetFullPath(modelsRoot));
            if (!sourceModelPath.Exists)
            {
                return;
            }

            var checkpointKind = await SafetensorClassifier.ClassifyAsync(sourceModelPath);
            if (checkpointKind is not SafetensorCheckpointKind.UnetOnly)
            {
                return;
            }

            var stableDiffusionRoot = modelsRoot.JoinDir(SharedFolderType.StableDiffusion.GetStringValue());
            var diffusionModelsRoot = modelsRoot.JoinDir(SharedFolderType.DiffusionModels.GetStringValue());

            if (!IsPathWithinDirectory(sourceModelPath, stableDiffusionRoot))
            {
                return;
            }

            var sourceDirectory = sourceModelPath.Directory;
            if (sourceDirectory is null)
            {
                return;
            }

            var relativeSubDir = Path.GetRelativePath(stableDiffusionRoot, sourceDirectory);
            var destinationDirectory =
                relativeSubDir == "."
                    ? diffusionModelsRoot
                    : new DirectoryPath(Path.Combine(diffusionModelsRoot, relativeSubDir));

            destinationDirectory.Create();

            var originalModelName = sourceModelPath.Name;
            var destinationModelPath = destinationDirectory.JoinFile(sourceModelPath.Name);
            var movedModelPath = await sourceModelPath.MoveToWithIncrementAsync(destinationModelPath);
            var wasRenamedForCollision = !movedModelPath.Name.Equals(
                originalModelName,
                StringComparison.OrdinalIgnoreCase
            );

            var cmInfoPath = sourceDirectory.JoinFile(
                $"{Path.GetFileNameWithoutExtension(originalModelName)}{ConnectedModelInfo.FileExtension}"
            );
            if (cmInfoPath.Exists)
            {
                await FileTransfers.MoveFileAsync(
                    cmInfoPath,
                    destinationDirectory.JoinFile(
                        $"{movedModelPath.NameWithoutExtension}{ConnectedModelInfo.FileExtension}"
                    ),
                    overwrite: true
                );
            }

            foreach (
                var previewFile in sourceDirectory.EnumerateFiles(
                    $"{Path.GetFileNameWithoutExtension(originalModelName)}.preview.*",
                    SearchOption.TopDirectoryOnly
                )
            )
            {
                await FileTransfers.MoveFileAsync(
                    previewFile,
                    destinationDirectory.JoinFile(
                        $"{movedModelPath.NameWithoutExtension}.preview{previewFile.Extension}"
                    ),
                    overwrite: true
                );
            }

            await modelIndexService.RefreshIndex();

            Dispatcher.UIThread.Post(() =>
            {
                var movedRelativePath = Path.GetRelativePath(modelsRoot, movedModelPath);
                notificationService.Show(
                    "Model moved",
                    wasRenamedForCollision
                        ? $"Detected UNet-only checkpoint and moved it to \"Models/{movedRelativePath}\" (renamed from \"{originalModelName}\" to \"{movedModelPath.Name}\" because that filename already existed)."
                        : $"Detected UNet-only checkpoint and moved it to \"Models/{movedRelativePath}\"."
                );
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to evaluate or move downloaded checkpoint {FileName}",
                civitFile.Name
            );
        }
    }

    private static LocalModelFile? PickMostLikelyDownloadedModel(
        IEnumerable<LocalModelFile> candidates,
        DirectoryPath modelsRoot,
        DirectoryPath requestedDestinationDir
    )
    {
        var existingCandidates = candidates
            .Select(model => new { Model = model, FullPath = model.GetFullPath(modelsRoot) })
            .Where(x => File.Exists(x.FullPath))
            .ToList();

        if (existingCandidates.Count == 0)
        {
            return null;
        }

        var preferredCandidates = existingCandidates
            .Where(x => IsPathWithinDirectory(x.FullPath, requestedDestinationDir))
            .ToList();

        if (preferredCandidates.Count == 0)
        {
            return null;
        }

        return preferredCandidates
            .OrderByDescending(x => File.GetLastWriteTimeUtc(x.FullPath))
            .Select(x => x.Model)
            .FirstOrDefault();
    }

    private static bool IsPathWithinDirectory(string candidatePath, string directoryPath)
    {
        var normalizedCandidate = Path.GetFullPath(candidatePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedDirectory = Path.GetFullPath(directoryPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(normalizedCandidate, normalizedDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedCandidate.StartsWith(
            normalizedDirectory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase
        );
    }

    private async Task<CivitImageGenerationDataResponse?> GetCivitImageMetadataAsync(ImageSource imageSource)
    {
        if (imageSource.RemoteUrl is not { } url || SelectedVersion?.ModelVersion is not { } version)
            return null;

        if (version.Images?.FirstOrDefault(x => x.Url == url.OriginalString) is not { } image)
            return null;

        var meta = image.Meta;
        if (meta is null && image.HasMeta is not false)
        {
            try
            {
                var metaByUrl = await GetVersionImageMetaAsync(version.Id);
                if (metaByUrl.TryGetValue(image.Url, out var loaded))
                    meta = loaded;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Failed to load image metadata for model version {VersionId}", version.Id);
            }
        }

        if (meta is not { ValueKind: JsonValueKind.Object } metaObject)
            return null;

        try
        {
            var data = new CivitImageGenerationDataResponse
            {
                Metadata = metaObject.Deserialize<CivitImageMetadata>(),
            };
            data.OtherMetadata = GetOtherMetadata(data);
            return data;
        }
        catch (JsonException e)
        {
            logger.LogWarning(e, "Failed to parse image metadata for {Url}", url);
            return null;
        }
    }

    private Task<Dictionary<string, JsonElement>> GetVersionImageMetaAsync(int versionId)
    {
        if (!imageMetaLoads.TryGetValue(versionId, out var load) || load.IsFaulted)
        {
            load = LoadVersionImageMetaAsync(versionId);
            imageMetaLoads[versionId] = load;
        }

        return load;
    }

    private async Task<Dictionary<string, JsonElement>> LoadVersionImageMetaAsync(int versionId)
    {
        var fullVersion = await civitApi.GetModelVersionById(versionId);

        var metaByUrl = new Dictionary<string, JsonElement>();
        foreach (var image in fullVersion.Images ?? [])
        {
            if (image.Meta is { } meta)
                metaByUrl[image.Url] = meta;
        }

        return metaByUrl;
    }

    private IReadOnlyDictionary<string, string> GetOtherMetadata(CivitImageGenerationDataResponse value)
    {
        var metaDict = new Dictionary<string, string>();
        if (value.Metadata?.CfgScale is not null)
            metaDict["CFG"] = value.Metadata.CfgScale.ToString();

        if (value.Metadata?.Steps is not null)
            metaDict["Steps"] = value.Metadata.Steps.ToString();

        if (value.Metadata?.Sampler is not null)
            metaDict["Sampler"] = value.Metadata.Sampler;

        if (value.Metadata?.Seed is not null)
            metaDict["Seed"] = value.Metadata.Seed.ToString();

        if (value.Metadata?.ScheduleType is not null)
            metaDict["Scheduler"] = value.Metadata.ScheduleType;

        if (value.Metadata?.Scheduler is not null)
            metaDict["Scheduler"] = value.Metadata.Scheduler;

        if (value.Metadata?.Rng is not null)
            metaDict["RNG"] = value.Metadata.Rng;

        return metaDict;
    }

    private string ParseFileNameFormat(
        CivitModel? civitModel,
        CivitModelVersion? modelVersion,
        CivitFile? civitFile
    )
    {
        var formatProvider = new FileNameFormatProvider
        {
            CivitModel = civitModel,
            CivitModelVersion = modelVersion,
            CivitFile = civitFile,
        };

        // Parse to format
        if (
            string.IsNullOrEmpty(ModelFileNameFormat)
            || !FileNameFormat.TryParse(ModelFileNameFormat, formatProvider, out var format)
        )
        {
            // Fallback to default
            logger.LogWarning(
                "Failed to parse format template: {ModelFileNameFormat}, using default",
                ModelFileNameFormat
            );

            format = FileNameFormat.Parse(FileNameFormat.DefaultModelBrowserTemplate, formatProvider);
        }

        return format.GetFileName();
    }
}
