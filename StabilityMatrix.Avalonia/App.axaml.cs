using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using Apizr;
using Apizr.Logging;
using AsyncAwaitBestPractices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core.Plugins;
using Avalonia.Gif;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.Interop;
using FluentAvalonia.UI.Controls;
using MessagePipe;
using MessagePipe.Interprocess.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog;
using NLog.Config;
using NLog.Extensions.Logging;
using NLog.Targets;
using Octokit;
using OpenIddict.Abstractions;
using OpenIddict.Client;
using Polly;
using Polly.Contrib.WaitAndRetry;
using Polly.Extensions.Http;
using Polly.Timeout;
using Refit;
using StabilityMatrix.Avalonia.Behaviors;
using StabilityMatrix.Avalonia.Helpers;
using StabilityMatrix.Avalonia.Languages;
using StabilityMatrix.Avalonia.Logging;
using StabilityMatrix.Avalonia.Models.TagCompletion;
using StabilityMatrix.Avalonia.Services;
using StabilityMatrix.Avalonia.ViewModels;
using StabilityMatrix.Avalonia.ViewModels.Base;
using StabilityMatrix.Avalonia.ViewModels.Progress;
using StabilityMatrix.Avalonia.Views;
using StabilityMatrix.Core.Api;
using StabilityMatrix.Core.Api.Handlers;
using StabilityMatrix.Core.Api.LykosAuthApi;
using StabilityMatrix.Core.Api.PromptGenApi;
using StabilityMatrix.Core.Attributes;
using StabilityMatrix.Core.Converters.Json;
using StabilityMatrix.Core.Database;
using StabilityMatrix.Core.Extensions;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Analytics;
using StabilityMatrix.Core.Models.Api;
using StabilityMatrix.Core.Models.Configs;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Settings;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;
using StabilityMatrix.Core.Services.ImageGeneration;
using StabilityMatrix.Core.Updater;
using ApiOptions = StabilityMatrix.Core.Models.Configs.ApiOptions;
using Application = Avalonia.Application;
using Debug = System.Diagnostics.Debug;
using Logger = NLog.Logger;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using ProductHeaderValue = Octokit.ProductHeaderValue;
#if SM_LOG_WINDOW
using StabilityMatrix.Avalonia.Diagnostics.LogViewer;
using StabilityMatrix.Avalonia.Diagnostics.LogViewer.Extensions;
#endif

namespace StabilityMatrix.Avalonia;

public sealed class App : Application
{
    private static readonly Lazy<Logger> LoggerLazy = new(LogManager.GetCurrentClassLogger);
    private static Logger Logger => LoggerLazy.Value;

    private readonly SemaphoreSlim onExitSemaphore = new(1, 1);

    /// <summary>
    /// True if <see cref="OnShutdownRequested"/> has started async dispose of services.
    /// </summary>
    private bool isAsyncDisposeStarted;

    /// <summary>
    /// True if <see cref="OnShutdownRequested"/> has completed async dispose of services.
    /// </summary>
    private bool isAsyncDisposeComplete;

    /// <summary>
    /// True once <see cref="ServiceProvider.DisposeAsync"/> has been entered. The container marks
    /// itself disposed before it begins disposing services, so a dispose that throws partway still
    /// leaves a provider that throws <see cref="ObjectDisposedException"/> on any further resolve.
    /// </summary>
    private bool isServiceProviderDisposeStarted;

    private bool isOnExitComplete;

    /// <summary>
    /// True once the user has confirmed exiting while packages are running, so
    /// <see cref="OnShutdownRequested"/> doesn't prompt again on the follow-up shutdown.
    /// </summary>
    private bool isExitConfirmed;

    /// <summary>
    /// True while the exit confirmation dialog is open, to avoid stacking dialogs if more
    /// shutdown requests arrive (e.g. ⌘Q pressed repeatedly).
    /// </summary>
    private bool isConfirmingExit;

    private ServiceProvider? serviceProvider;

    [NotNull]
    public static Visual? VisualRoot { get; internal set; }

    public static TopLevel TopLevel => TopLevel.GetTopLevel(VisualRoot).Unwrap();

    public static IStorageProvider StorageProvider => TopLevel.StorageProvider;

    public static IClipboard? Clipboard => TopLevel.Clipboard;

    // ReSharper disable once MemberCanBePrivate.Global
    [NotNull]
    public static IConfiguration? Config { get; private set; }

    // ReSharper disable once MemberCanBePrivate.Global
    public IClassicDesktopStyleApplicationLifetime? DesktopLifetime =>
        ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    public static new App? Current => (App?)Application.Current;

    [NotNull]
    public static IServiceProvider? Services =>
        Design.IsDesignMode ? DesignData.DesignData.Services : Current?.serviceProvider;

    internal static bool IsHeadlessMode =>
        TopLevel.TryGetPlatformHandle()?.HandleDescriptor is null or "STUB";

    /// <summary>
    /// Called before <see cref="Services"/> is built.
    /// Can be used by UI tests to override services.
    /// </summary>
    internal static event EventHandler<IServiceCollection>? BeforeBuildServiceProvider;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        SetFontFamily(GetPlatformDefaultFontFamily());

        // macOS app menu must be set here (before AppBuilder's AfterSetup creates the menu
        // exporter) so it becomes the app menu and Avalonia appends the standard Services/Hide/Quit
        if (Compat.IsMacOS && !Design.IsDesignMode)
        {
            SetupMacOsApplicationMenu();
        }

        // Set design theme
        if (Design.IsDesignMode)
        {
            RequestedThemeVariant = ThemeVariant.Dark;
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();

        if (!Debugger.IsAttached || Program.Args.DebugExceptionDialog)
        {
            Dispatcher.UIThread.UnhandledException += Dispatcher_UnhandledException;
        }

        if (Design.IsDesignMode)
        {
            DesignData.DesignData.Initialize();
            // serviceProvider = (ServiceProvider?) DesignData.DesignData.Services;
        }
        else
        {
            ConfigureServiceProvider();

            // Templated VideoImage controls (image viewer, Inference gallery) can't bind an ffmpeg path
            // per item, so they resolve the bundled binary through this hook.
            VideoImage.FfmpegPathResolver = () => Services.GetService<IPrerequisiteHelper>()?.FfmpegPath;
        }

        // Remove DataAnnotations validation plugin since we're using INotifyDataErrorInfo from MvvmToolkit
        var dataValidationPluginsToRemove = BindingPlugins
            .DataValidators.OfType<DataAnnotationsValidationPlugin>()
            .ToArray();

        foreach (var plugin in dataValidationPluginsToRemove)
        {
            BindingPlugins.DataValidators.Remove(plugin);
        }

        if (DesktopLifetime is not null)
        {
            DesktopLifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            Setup();

            // First time setup if needed
            var settingsManager = Services.GetRequiredService<ISettingsManager>();
            if (!settingsManager.IsEulaAccepted())
            {
                var setupWindow = Services.GetRequiredService<FirstLaunchSetupWindow>();
                var setupViewModel = Services.GetRequiredService<FirstLaunchSetupViewModel>();
                setupWindow.DataContext = setupViewModel;
                setupWindow.ShowAsDialog = true;
                setupWindow.ShowActivated = true;
                setupWindow.ShowAsyncCts = new CancellationTokenSource();

                setupWindow.ExtendClientAreaChromeHints = Program.Args.NoWindowChromeEffects
                    ? ExtendClientAreaChromeHints.NoChrome
                    : ExtendClientAreaChromeHints.PreferSystemChrome;

                DesktopLifetime.MainWindow = setupWindow;

                setupWindow.ShowAsyncCts.Token.Register(() =>
                {
                    if (setupWindow.Result == ContentDialogResult.Primary)
                    {
                        settingsManager.SetEulaAccepted();
                        ShowMainWindow();
                        DesktopLifetime.MainWindow.Show();
                    }
                    else
                    {
                        Shutdown();
                    }
                });
            }
            else
            {
                ShowMainWindow();
            }
        }
    }

    /// <summary>
    /// Sets the native macOS application menu. Avalonia's native backend reads the app menu (the
    /// bold app-name menu) from <see cref="NativeMenu"/> attached to the <see cref="Application"/>
    /// during AppBuilder's AfterSetup phase, then appends the standard Services / Hide / Quit (⌘Q)
    /// items. We add About and Settings… (⌘,) above those. Called from <see cref="Initialize"/>,
    /// which runs just before that phase, so it must not be moved any later or Avalonia falls back
    /// to its default "About Avalonia" menu.
    /// </summary>
    [SupportedOSPlatform("macos")]
    private void SetupMacOsApplicationMenu()
    {
        var aboutItem = new NativeMenuItem("About Stability Matrix");
        aboutItem.Click += (_, _) => ShowAboutDialog();

        var settingsItem = new NativeMenuItem("Settings…")
        {
            Gesture = new KeyGesture(Key.OemComma, KeyModifiers.Meta),
        };
        settingsItem.Click += (_, _) =>
            Services
                .GetRequiredService<INavigationService<MainWindowViewModel>>()
                .NavigateTo<SettingsViewModel>();

        var appMenu = new NativeMenu { Items = { aboutItem, new NativeMenuItemSeparator(), settingsItem } };

        NativeMenu.SetMenu(this, appMenu);
    }

    private static void ShowAboutDialog()
    {
        var dialog = DialogHelper.CreateTaskDialog(
            "Stability Matrix",
            $"Version {Compat.AppVersion.ToDisplayString()}"
        );
        dialog.ShowProgressBar = false;
        dialog.FooterVisibility = TaskDialogFooterVisibility.Never;
        dialog.Buttons = new List<TaskDialogButton> { TaskDialogButton.CloseButton };

        dialog.ShowAsync(true).SafeFireAndForget();
    }

    /// <summary>
    /// Set the default font family for the application.
    /// </summary>
    private void SetFontFamily(FontFamily fontFamily)
    {
        Resources["ContentControlThemeFontFamily"] = fontFamily;
    }

    /// <summary>
    /// Get the default font family for the current platform and language.
    /// </summary>
    public FontFamily GetPlatformDefaultFontFamily()
    {
        try
        {
            var fonts = new List<string>();

            if (Cultures.Current?.Name == "ja-JP")
            {
                return Resources["NotoSansJP"] as FontFamily
                    ?? throw new ApplicationException("Font NotoSansJP not found");
            }

            if (Compat.IsWindows)
            {
                fonts.Add(OSVersionHelper.IsWindows11() ? "Segoe UI Variable Text" : "Segoe UI");
            }
            else if (Compat.IsMacOS)
            {
                // Use Segoe fonts if installed, but we can't distribute them
                fonts.Add("Segoe UI Variable");
                fonts.Add("Segoe UI");

                fonts.Add("San Francisco");
                fonts.Add("Helvetica Neue");
                fonts.Add("Helvetica");
            }
            else if (Compat.IsLinux)
            {
                if (Cultures.Current?.Name is "zh-Hans" or "zh-Hant")
                {
                    // Common Chinese fonts on Linux systems
                    fonts.Add("Noto Sans CJK SC");
                    fonts.Add("Noto Sans CJK TC");
                    fonts.Add("Source Han Sans");
                    fonts.Add("WenQuanYi Micro Hei");
                    fonts.Add("WenQuanYi Zen Hei");
                    fonts.Add(FontFamily.Default.Name);

                    return new FontFamily(string.Join(",", fonts));
                }

                // Distro default fonts vary (often DejaVu Sans), so use the Inter bundled by WithInterFont().
                return new FontFamily("fonts:Inter#Inter");
            }
            else
            {
                return FontFamily.Default;
            }

            return new FontFamily(string.Join(",", fonts));
        }
        catch (Exception e)
        {
            Logger.Error(e);

            return FontFamily.Default;
        }
    }

    /// <summary>
    /// Setup tasks to be run shortly before any window is shown
    /// </summary>
    private void Setup()
    {
        using var _ = CodeTimer.StartNew();

        // Setup uri handler for `stabilitymatrix://` protocol
        Program.UriHandler.RegisterUriScheme();

        // Write a correct .desktop entry for AppImage runs so the app appears in the launcher
        if (Compat.IsLinux)
        {
            LinuxDesktopIntegration.CreateDesktopFile();
        }

        // Setup activation protocol handlers (uri handler on macOS)
        if (Compat.IsMacOS && this.TryGetFeature<IActivatableLifetime>() is { } activatableLifetime)
        {
            Logger.Debug("ActivatableLifetime available, setting up activation protocol handlers");
            activatableLifetime.Activated += OnActivated;
        }

        // Update font when culture/language changes
        EventManager.Instance.CultureChanged += (_, _) => SetFontFamily(GetPlatformDefaultFontFamily());
    }

    private void ShowMainWindow()
    {
        if (DesktopLifetime is null)
            return;

        var mainWindow = Services.GetRequiredService<MainWindow>();
        VisualRoot = mainWindow;

        DesktopLifetime.MainWindow = mainWindow;
        DesktopLifetime.Exit += OnApplicationLifetimeExit;
        DesktopLifetime.ShutdownRequested += OnShutdownRequested;

        AppDomain.CurrentDomain.ProcessExit += OnExit;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

        // Since we're manually shutting down NLog in OnExit
        LogManager.AutoShutdown = false;
    }

    [MemberNotNull(nameof(serviceProvider))]
    private void ConfigureServiceProvider()
    {
        var services = ConfigureServices();

        BeforeBuildServiceProvider?.Invoke(null, services);

        serviceProvider = services.BuildServiceProvider();

        var settingsManager = Services.GetRequiredService<ISettingsManager>();

        // Apply the user's log level once settings load, and whenever it changes
        settingsManager.Loaded += (_, _) =>
            AppLogLevelApplier.ApplyToActiveConfiguration(settingsManager.Settings.LogLevel);
        settingsManager.RegisterPropertyChangedHandler(
            settings => settings.LogLevel,
            AppLogLevelApplier.ApplyToActiveConfiguration
        );

        if (Program.Args.DataDirectoryOverride is not null)
        {
            var normalizedDataDirPath = Path.GetFullPath(Program.Args.DataDirectoryOverride);

            if (Compat.IsWindows)
            {
                // ReSharper disable twice LocalizableElement
                normalizedDataDirPath = normalizedDataDirPath.Replace("\\\\", "\\");
            }

            settingsManager.SetLibraryDirOverride(normalizedDataDirPath);
        }

        if (settingsManager.TryFindLibrary())
        {
            Cultures.SetSupportedCultureOrDefault(
                settingsManager.Settings.Language,
                settingsManager.Settings.NumberFormatMode
            );
        }
        else
        {
            Cultures.TrySetSupportedCulture(Settings.GetDefaultCulture());
        }

        Services.GetRequiredService<ProgressManagerViewModel>().StartEventListener();
    }

    internal static void ConfigurePageViewModels(IServiceCollection services)
    {
        services.AddSingleton<MainWindowViewModel>(provider => new MainWindowViewModel(
            provider.GetRequiredService<ISettingsManager>(),
            provider.GetRequiredService<IDiscordRichPresenceService>(),
            provider.GetRequiredService<IServiceManager<ViewModelBase>>(),
            provider.GetRequiredService<ITrackedDownloadService>(),
            provider.GetRequiredService<IModelIndexService>(),
            provider.GetRequiredService<Lazy<IModelDownloadLinkHandler>>(),
            provider.GetRequiredService<INotificationService>(),
            provider.GetRequiredService<IAppNotificationService>(),
            provider.GetRequiredService<IAnalyticsHelper>(),
            provider.GetRequiredService<IUpdateHelper>(),
            provider.GetRequiredService<ISecretsManager>(),
            provider.GetRequiredService<INavigationService<MainWindowViewModel>>(),
            provider.GetRequiredService<INavigationService<SettingsViewModel>>(),
            provider.GetRequiredService<IDocumentationNavigationService>(),
            provider.GetRequiredService<Lazy<IDistributedSubscriber<string, Uri>>>(),
            provider.GetRequiredService<IUvCacheService>(),
            provider.GetRequiredService<IUvCachePurgeRunner>(),
            provider.GetRequiredService<RunningPackageService>()
        )
        {
            Pages =
            {
                provider.GetRequiredService<PackageManagerViewModel>(),
                provider.GetRequiredService<InferenceViewModel>(),
                provider.GetRequiredService<BananaVisionPageViewModel>(),
                provider.GetRequiredService<CheckpointsPageViewModel>(),
                provider.GetRequiredService<CheckpointBrowserViewModel>(),
                provider.GetRequiredService<OutputsPageViewModel>(),
                provider.GetRequiredService<InstalledWorkflowsViewModel>(),
            },
            FooterPages = { provider.GetRequiredService<SettingsViewModel>() },
        });
    }

    [MemberNotNull(nameof(Config))]
    internal static IServiceCollection ConfigureServices(bool disableMessagePipeInterprocess = false)
    {
        var services = new ServiceCollection();

        // --- Configuration ---
        Config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

        services.AddOptions();
        services.AddSingleton(Config);

        services.Configure<DebugOptions>(Config.GetSection("Debug"));
        services.Configure<ApiOptions>(Config.GetSection("Api"));

        var apiOptions = Config.GetSection("Api").Get<ApiOptions>() ?? new ApiOptions();

        // --- Logging ---
        ConditionalAddLogViewer(services);
        var logConfig = ConfigureLogging();

        services.AddLogging(builder =>
        {
            // builder.ClearProviders();
            builder
                .AddFilter("Microsoft.Extensions.Http", LogLevel.Warning)
                .AddFilter("Microsoft.Extensions.Http.DefaultHttpClientFactory", LogLevel.Warning)
                .AddFilter("Microsoft", LogLevel.Warning)
                .AddFilter("System", LogLevel.Warning);

            builder.SetMinimumLevel(LogLevel.Trace);

#if SM_LOG_WINDOW
            builder.AddNLog(
                logConfig,
                new NLogProviderOptions
                {
                    IgnoreEmptyEventId = false,
                    CaptureEventId = EventIdCaptureType.Legacy,
                }
            );
#else
            builder.AddNLog(logConfig);
#endif
        });

        // --- Services ---
        services.AddMemoryCache();
        services.AddLazyInstance();

        // Named pipe interprocess communication on Windows and Linux for uri handling
        if (!disableMessagePipeInterprocess && (Compat.IsWindows || Compat.IsLinux))
        {
            // On Linux, named pipes use Unix domain sockets which leave stale socket files
            // if the app crashes or exits without cleanup. Delete the stale file if no other
            // instance is running, so the new instance can bind successfully.
            if (Compat.IsLinux)
            {
                CleanupStaleUnixSocket("StabilityMatrix");
            }

            services.AddMessagePipe().AddNamedPipeInterprocess("StabilityMatrix");
        }
        else
        {
            // Use activation events on macOS, so just in-memory message pipe
            services.AddMessagePipe().AddInMemoryDistributedMessageBroker();
        }

        // Register services by attributes
        services.AddServicesByAttributes();

        ConfigurePageViewModels(services);

        services.AddServiceManagerWithCurrentCollectionServices<ViewModelBase>(s =>
            s.ServiceType.GetCustomAttributes<ManagedServiceAttribute>().Any()
        );

        // Other services
        services.AddSingleton<ITrackedDownloadService, TrackedDownloadService>();
        services.AddSingleton<IDisposable>(provider =>
            (IDisposable)provider.GetRequiredService<ITrackedDownloadService>()
        );

        // Rich presence
        services.AddSingleton<IDiscordRichPresenceService, DiscordRichPresenceService>();
        services.AddSingleton<IDisposable>(provider =>
            provider.GetRequiredService<IDiscordRichPresenceService>()
        );

        if (Compat.IsWindows)
        {
            services.AddSingleton<IPrerequisiteHelper, WindowsPrerequisiteHelper>();
        }
        else if (Compat.IsLinux || Compat.IsMacOS)
        {
            services.AddSingleton<IPrerequisiteHelper, UnixPrerequisiteHelper>();
        }

        if (!Design.IsDesignMode)
        {
            services.AddSingleton<ILiteDbContext, LiteDbContext>();
            services.AddSingleton<IDisposable>(p => p.GetRequiredService<ILiteDbContext>());

            // BananaVision has its own database to preserve conversations when main DB is cleared
            services.AddSingleton<IBananaVisionDbContext, BananaVisionDbContext>();
            services.AddSingleton<IDisposable>(p => p.GetRequiredService<IBananaVisionDbContext>());
        }

        // Image generation services
        services.AddSingleton<IImageGenerationProvider, GeminiImageGenerationProvider>();
        services.AddSingleton<IImageGenerationProvider, Gemini31FlashImageGenerationProvider>();
        services.AddSingleton<IImageGenerationProvider, Gemini3ProImageGenerationProvider>();
        services.AddSingleton<IImageGenerationProvider, FluxKontextProvider>();
        services.AddSingleton<IImageGenerationProvider, QwenImageEditProvider>();
        services.AddSingleton<IImageGenerationProvider, Flux2KleinProvider>();
        services.AddSingleton<IImageGenerationChatService, ImageGenerationChatService>();

        services.AddTransient<IGitHubClient, GitHubClient>(_ =>
        {
            var client = new GitHubClient(new ProductHeaderValue("StabilityMatrix"));
            // var githubApiKey = Config["GithubApiKey"];
            // if (string.IsNullOrWhiteSpace(githubApiKey))
            //     return client;
            //
            // client.Credentials = new Credentials(
            //     ""
            // );
            return client;
        });

        // Configure Refit and Polly
        var jsonSerializerOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };
        jsonSerializerOptions.Converters.Add(new ObjectToInferredTypesConverter());
        jsonSerializerOptions.Converters.Add(new DefaultUnknownEnumConverter<CivitFileType>());
        jsonSerializerOptions.Converters.Add(new DefaultUnknownEnumConverter<CivitModelType>());
        jsonSerializerOptions.Converters.Add(new DefaultUnknownEnumConverter<CivitModelFormat>());
        jsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        jsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;

        var defaultRefitSettings = new RefitSettings
        {
            ContentSerializer = new SystemTextJsonContentSerializer(jsonSerializerOptions),
        };

        // Refit settings for IApiFactory
        var defaultSystemTextJsonSettings = SystemTextJsonContentSerializer.GetDefaultJsonSerializerOptions();
        defaultSystemTextJsonSettings.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        var apiFactoryRefitSettings = new RefitSettings
        {
            ContentSerializer = new SystemTextJsonContentSerializer(defaultSystemTextJsonSettings),
        };

        // HTTP Policies
        var retryStatusCodes = new[]
        {
            HttpStatusCode.RequestTimeout, // 408
            HttpStatusCode.InternalServerError, // 500
            HttpStatusCode.BadGateway, // 502
            HttpStatusCode.ServiceUnavailable, // 503
            HttpStatusCode.GatewayTimeout, // 504
        };

        // Default retry policy: ~30s max
        var retryPolicy = HttpPolicyExtensions
            .HandleTransientHttpError()
            .Or<TimeoutRejectedException>()
            .OrResult(r => retryStatusCodes.Contains(r.StatusCode))
            .WaitAndRetryAsync(
                Backoff.DecorrelatedJitterBackoffV2(
                    medianFirstRetryDelay: TimeSpan.FromMilliseconds(750),
                    retryCount: 6
                ),
                onRetry: (result, timeSpan, retryCount, _) =>
                {
                    if (retryCount > 3)
                    {
                        Logger.Info(
                            "Retry attempt {Count}/{Max} after {Seconds:N2}s due to ({Status}) {Msg}",
                            retryCount,
                            6,
                            timeSpan.TotalSeconds,
                            result?.Result?.StatusCode,
                            result?.Result?.ToString()
                        );
                    }
                }
            )
            // 10s timeout for each attempt
            .WrapAsync(Policy.TimeoutAsync<HttpResponseMessage>(TimeSpan.FromSeconds(60)));

        // Longer retry policy: ~60s max
        var retryPolicyLonger = HttpPolicyExtensions
            .HandleTransientHttpError()
            .Or<TimeoutRejectedException>()
            .OrResult(r => retryStatusCodes.Contains(r.StatusCode))
            .WaitAndRetryAsync(
                Backoff.DecorrelatedJitterBackoffV2(
                    medianFirstRetryDelay: TimeSpan.FromMilliseconds(1000),
                    retryCount: 7
                ),
                onRetry: (result, timeSpan, retryCount, _) =>
                {
                    if (retryCount > 4)
                    {
                        Logger.Info(
                            "Retry attempt {Count}/{Max} after {Seconds:N2}s due to ({Status}) {Msg}",
                            retryCount,
                            7,
                            timeSpan.TotalSeconds,
                            result?.Result?.StatusCode,
                            result?.Result?.ToString()
                        );
                    }
                }
            )
            // 30s timeout for each attempt
            .WrapAsync(Policy.TimeoutAsync<HttpResponseMessage>(TimeSpan.FromSeconds(120)));

        // Shorter local retry policy: ~5s total
        var localRetryPolicy = HttpPolicyExtensions
            .HandleTransientHttpError()
            .Or<TimeoutRejectedException>()
            .OrResult(r => retryStatusCodes.Contains(r.StatusCode))
            .WaitAndRetryAsync(
                Backoff.DecorrelatedJitterBackoffV2(
                    medianFirstRetryDelay: TimeSpan.FromMilliseconds(320),
                    retryCount: 5
                )
            )
            // 3s timeout for each attempt
            .WrapAsync(Policy.TimeoutAsync<HttpResponseMessage>(TimeSpan.FromSeconds(3)));

        // named client for update
        services.AddHttpClient("UpdateClient").AddPolicyHandler(retryPolicy);

        // Add Refit clients
        // Note: HttpClient.Timeout should be high to allow Polly to handle timeouts instead
        services
            .AddRefitClient<ICivitApi>(defaultRefitSettings)
            .ConfigureHttpClient(c =>
            {
                c.BaseAddress = new Uri("https://civitai.com");
                c.Timeout = TimeSpan.FromHours(1);
            })
            .AddPolicyHandler(retryPolicyLonger);

        services
            .AddRefitClient<ICivitTRPCApi>(defaultRefitSettings)
            .ConfigureHttpClient(c =>
            {
                c.BaseAddress = new Uri("https://civitai.com");
                c.Timeout = TimeSpan.FromHours(1);
            })
            .AddPolicyHandler(retryPolicyLonger);

        services
            .AddRefitClient<ILykosModelDiscoveryApi>(defaultRefitSettings)
            .ConfigureHttpClient(c =>
            {
                c.BaseAddress = new Uri("https://discovery.lykos.ai/api/v1");
                c.Timeout = TimeSpan.FromHours(1);
                c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "");
            })
            .AddPolicyHandler(retryPolicy)
            .AddHttpMessageHandler(serviceProvider => new TokenAuthHeaderHandler(
                serviceProvider.GetRequiredService<LykosAuthTokenProvider>()
            ));

        services
            .AddRefitClient<IPyPiApi>(defaultRefitSettings)
            .ConfigureHttpClient(c =>
            {
                c.BaseAddress = new Uri("https://pypi.org");
                c.Timeout = TimeSpan.FromHours(1);
            })
            .AddPolicyHandler(retryPolicyLonger);

        services
            .AddRefitClient<ILykosAuthApiV1>(defaultRefitSettings)
            .ConfigureHttpClient(
                (sp, c) =>
                {
                    var options = sp.GetRequiredService<IOptions<ApiOptions>>().Value;
                    c.BaseAddress = options.LykosAuthApiBaseUrl;
                    c.Timeout = TimeSpan.FromHours(1);
                }
            )
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddPolicyHandler(retryPolicy)
            .AddHttpMessageHandler(serviceProvider => new TokenAuthHeaderHandler(
                serviceProvider.GetRequiredService<LykosAuthTokenProvider>()
            ));

        services
            .AddRefitClient<ILykosAuthApiV2>(defaultRefitSettings)
            .ConfigureHttpClient(
                (sp, c) =>
                {
                    var options = sp.GetRequiredService<IOptions<ApiOptions>>().Value;
                    c.BaseAddress = options.LykosAuthApiBaseUrl;
                    c.Timeout = TimeSpan.FromHours(1);
                    c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "");
                }
            )
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddPolicyHandler(retryPolicy)
            .AddHttpMessageHandler(serviceProvider => new TokenAuthHeaderHandler(
                serviceProvider.GetRequiredService<LykosAuthTokenProvider>()
            ));

        services
            .AddRefitClient<IRecommendedModelsApi>(defaultRefitSettings)
            .ConfigureHttpClient(
                (sp, c) =>
                {
                    var options = sp.GetRequiredService<IOptions<ApiOptions>>().Value;
                    c.BaseAddress = options.LykosAuthApiBaseUrl;
                    c.Timeout = TimeSpan.FromHours(1);
                }
            )
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddPolicyHandler(retryPolicy);

        services
            .AddRefitClient<IPromptGenApi>(defaultRefitSettings)
            .ConfigureHttpClient(
                (sp, c) =>
                {
                    var options = sp.GetRequiredService<IOptions<ApiOptions>>().Value;
                    c.BaseAddress = options.LykosPromptGenApiBaseUrl;
                    c.Timeout = TimeSpan.FromHours(1);
                    c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "");
                }
            )
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddPolicyHandler(retryPolicyLonger)
            .AddHttpMessageHandler(serviceProvider => new TokenAuthHeaderHandler(
                serviceProvider.GetRequiredService<LykosAuthTokenProvider>()
            ));

        services
            .AddRefitClient<ILykosAnalyticsApi>(defaultRefitSettings)
            .ConfigureHttpClient(
                (sp, c) =>
                {
                    var options = sp.GetRequiredService<IOptions<ApiOptions>>().Value;
                    c.BaseAddress = options.LykosAnalyticsApiBaseUrl;
                    c.Timeout = TimeSpan.FromMinutes(5);
                }
            )
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddPolicyHandler(retryPolicy);

        services
            .AddRefitClient<IHuggingFaceApi>(defaultRefitSettings) // Assuming defaultRefitSettings is suitable
            .ConfigureHttpClient(c =>
            {
                c.BaseAddress = new Uri("https://huggingface.co");
                c.Timeout = TimeSpan.FromHours(1); // Or a more appropriate timeout like 60 seconds, consistent with retry policy
            })
            .AddPolicyHandler(retryPolicy); // Assuming retryPolicy is suitable

        services
            .AddRefitClient<IGeminiApi>(defaultRefitSettings)
            .ConfigureHttpClient(c =>
            {
                c.BaseAddress = new Uri("https://generativelanguage.googleapis.com");
                c.Timeout = TimeSpan.FromMinutes(5); // Higher timeout for image generation
            })
            .AddHttpMessageHandler<GeminiApiKeyHandler>()
            .AddPolicyHandler(retryPolicyLonger);

        // Register GeminiApiKeyHandler
        services.AddTransient<GeminiApiKeyHandler>();

        // Apizr clients
        services.AddApizrManagerFor<IOpenModelDbApi, OpenModelDbManager>(options =>
        {
            options
                .WithRefitSettings(
                    new RefitSettings(
                        new SystemTextJsonContentSerializer(OpenModelDbApiJsonContext.Default.Options)
                    )
                )
                .ConfigureHttpClientBuilder(c => c.AddPolicyHandler(retryPolicy))
                .WithInMemoryCacheHandler()
                .WithLogging(HttpTracerMode.ExceptionsOnly, HttpMessageParts.AllButResponseBody);
        });
        services.AddSingleton<OpenModelDbManager>(sp =>
            (OpenModelDbManager)sp.GetRequiredService<IApizrManager<IOpenModelDbApi>>()
        );

        // Add Refit client managers
        services.AddHttpClient("A3Client").AddPolicyHandler(localRetryPolicy);

        services
            .AddHttpClient("DontFollowRedirects")
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddPolicyHandler(retryPolicy);

        // Add Refit client factory
        services.AddSingleton<IApiFactory, ApiFactory>(provider => new ApiFactory(
            provider.GetRequiredService<IHttpClientFactory>()
        )
        {
            RefitSettings = apiFactoryRefitSettings,
        });

        // Add OpenId
        services
            .AddOpenIddict()
            .AddClient(options =>
            {
                options.AllowDeviceCodeFlow().AllowRefreshTokenFlow();

                options.DisableTokenStorage();
                options.AddEphemeralEncryptionKey().AddEphemeralSigningKey();

                options.UseSystemNetHttp().SetProductInformation("StabilityMatrix", "2.0");

                options.AddRegistration(
                    new OpenIddictClientRegistration
                    {
                        ProviderName = OpenIdClientConstants.LykosAccount.ProviderName,
                        Issuer = apiOptions.LykosAccountApiBaseUrl,
                        ClientId = "ai.lykos.stabilitymatrix",
                        Scopes =
                        {
                            OpenIddictConstants.Scopes.Profile,
                            OpenIddictConstants.Scopes.Email,
                            OpenIddictConstants.Scopes.OpenId,
                            "api",
                            OpenIddictConstants.Scopes.OfflineAccess,
                        },
                        RedirectUri = Program.MessagePipeUri.Append("/callback/login/lykos"),
                    }
                );
            });

        return services;
    }

    /// <summary>
    /// Requests shutdown of the Current Application.
    /// </summary>
    /// <remarks>This returns asynchronously *without waiting* for Shutdown</remarks>
    /// <param name="exitCode">Exit code for the application.</param>
    /// <param name="skipConfirmation">
    /// When true, the running-packages exit confirmation in <see cref="OnShutdownRequested"/>
    /// is bypassed (used by the quick-hide hotkey's Exit mode).
    /// </param>
    /// <exception cref="NullReferenceException">If Application.Current is null</exception>
    public static void Shutdown(int exitCode = 0, bool skipConfirmation = false)
    {
        if (Current is null)
            throw new NullReferenceException("Current Application was null when Shutdown called");

        if (skipConfirmation && Current is App app)
        {
            app.isExitConfirmed = true;
        }

        if (Current.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            try
            {
                var result = lifetime.TryShutdown(exitCode);
                Debug.WriteLine($"Shutdown: {result}");

                if (result)
                {
                    Environment.Exit(exitCode);
                }
            }
            catch (InvalidOperationException)
            {
                // Ignore in case already shutting down
            }
        }
        else
        {
            Environment.Exit(exitCode);
        }
    }

    private static TaskDialog CreateExitConfirmDialog(string detail)
    {
        var dialog = DialogHelper.CreateTaskDialog(Languages.Resources.Label_ConfirmExit, detail);

        dialog.ShowProgressBar = false;
        dialog.FooterVisibility = TaskDialogFooterVisibility.Never;

        dialog.Buttons = new List<TaskDialogButton>
        {
            new("Exit", TaskDialogStandardResult.Yes),
            TaskDialogButton.CancelButton,
        };
        dialog.Buttons[0].IsDefault = true;

        return dialog;
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        Logger.Trace("Start OnShutdownRequested");

        if (e.Cancel)
            return;

        // Confirm exit while packages are running. This covers every quit path — the window
        // close button, ⌘Q, the app menu Quit, and dock Quit — since they all end up here.
        if (!isExitConfirmed && !isAsyncDisposeStarted && serviceProvider is not null)
        {
            var runningPackageService = serviceProvider.GetRequiredService<RunningPackageService>();
            var hasRunningModifications = serviceProvider
                .GetRequiredService<ProgressManagerViewModel>()
                .HasRunningPackageModifications;

            if (runningPackageService.RunningPackages.Count > 0 || hasRunningModifications)
            {
                e.Cancel = true;

                // Avoid stacking dialogs if another shutdown request arrives while this one is open
                if (isConfirmingExit)
                    return;

                isConfirmingExit = true;
                Dispatcher
                    .UIThread.InvokeAsync(async () =>
                    {
                        try
                        {
                            var dialog = CreateExitConfirmDialog(
                                hasRunningModifications
                                    ? Languages.Resources.Label_ConfirmExitDetail_InProgress
                                    : Languages.Resources.Label_ConfirmExitDetail
                            );
                            if (
                                (TaskDialogStandardResult)await dialog.ShowAsync(true)
                                == TaskDialogStandardResult.Yes
                            )
                            {
                                isExitConfirmed = true;
                                DesktopLifetime?.MainWindow?.Hide();
                                Shutdown();
                            }
                        }
                        finally
                        {
                            isConfirmingExit = false;
                        }
                    })
                    .SafeFireAndForget();
                return;
            }
        }

        // If an async dispose is already running, cancel until it completes so we don't
        // Environment.Exit before settings/database flushes finish
        if (isAsyncDisposeStarted)
        {
            if (!isAsyncDisposeComplete)
                e.Cancel = true;
            return;
        }

        // Cancel shutdown for now to dispose
        e.Cancel = true;
        isAsyncDisposeStarted = true;

        Logger.Trace("OnShutdownRequested Canceled: Disposing IAsyncDisposables");

        Dispatcher
            .UIThread.InvokeAsync(async () =>
            {
                if (serviceProvider is null)
                {
                    Logger.Warn("Service Provider is null, skipping Async Dispose");
                    return;
                }

                var settingsManager = Services.GetRequiredService<ISettingsManager>();

                Logger.Debug("Disposing App Services");
                try
                {
                    OnServiceProviderDisposing(serviceProvider);
                    isServiceProviderDisposeStarted = true;
                    await serviceProvider.DisposeAsync();
                    isAsyncDisposeComplete = true;
                }
                catch (Exception disposeEx)
                {
                    Logger.Error(disposeEx, "Failed to dispose ServerProvider");
                }

                Logger.Debug("Flushing SettingsManager");
                try
                {
                    var cts = new CancellationTokenSource(5000);
                    await settingsManager.FlushAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    Logger.Error("Timeout Flushing SettingsManager");
                }
            })
            .ContinueWith(_ =>
            {
                // Shutdown again
                Logger.Debug("Finished async shutdown tasks, shutting down");

                if (Dispatcher.UIThread.SupportsRunLoops)
                {
                    Dispatcher.UIThread.Invoke(() => Shutdown());
                }

                Environment.Exit(0);
            })
            .SafeFireAndForget();
    }

    private void OnApplicationLifetimeExit(object? sender, ControlledApplicationLifetimeExitEventArgs args)
    {
        Logger.Debug("OnApplicationLifetimeExit: {@Args}", args);

        OnExit(sender, args);
    }

    private void OnExit(object? sender, EventArgs _)
    {
        // Skip if already run
        if (isOnExitComplete)
        {
            return;
        }

        // Skip if another OnExit is running
        if (!onExitSemaphore.Wait(0))
        {
            // Block until the other OnExit is done to delay shutdown
            onExitSemaphore.Wait();
            onExitSemaphore.Release();
            return;
        }

        try
        {
            if (serviceProvider is null)
            {
                Logger.Warn("Service Provider is null, skipping OnExit");
                return;
            }

            // Dispose services only if the async dispose never reached the container
            if (isServiceProviderDisposeStarted)
            {
                Logger.Debug("OnExit: Service provider already disposed, skipping");
            }
            else
            {
                Logger.Debug("OnExit: Disposing App Services");

                try
                {
                    OnServiceProviderDisposing(serviceProvider);
                    serviceProvider.Dispose();
                }
                catch (Exception disposeEx)
                {
                    // The process is on its way out either way, so a failed dispose is logged
                    // rather than surfaced as a crash dialog for an exit the user asked for
                    Logger.Error(disposeEx, "OnExit: Failed to dispose App Services");
                }
            }

            Logger.Debug("OnExit: Finished");
        }
        finally
        {
            isOnExitComplete = true;
            onExitSemaphore.Release();

            LogManager.Shutdown();
        }
    }

    /// <summary>
    /// On Linux, .NET named pipes use Unix domain sockets. If the app exits without cleanup,
    /// the socket file remains and prevents the next instance from binding.
    /// This deletes the stale socket file if no other instance holds it.
    /// </summary>
    private static void CleanupStaleUnixSocket(string pipeName)
    {
        try
        {
            var tempPath = Path.GetTempPath();
            var socketPath = Path.Combine(tempPath, $"CoreFxPipe_{pipeName}");

            if (!File.Exists(socketPath))
                return;

            // Try connecting to see if another instance is actually listening
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.Unix,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Unspecified
            );

            try
            {
                socket.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath));
                // Connected successfully - another instance is running, don't delete
            }
            catch (System.Net.Sockets.SocketException ex)
                when (ex.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused)
            {
                // A refused connection means the socket file exists but nothing is listening anymore.
                File.Delete(socketPath);
                Logger.Info("Deleted stale Unix domain socket: {SocketPath}", socketPath);
            }
        }
        catch (Exception e)
        {
            Logger.Warn(e, "Failed to clean up stale Unix domain socket");
        }
    }

    private static void OnServiceProviderDisposing(ServiceProvider serviceProvider)
    {
        // Force materialize SharedFolders so its DisposeAsync is called
        // since it's not used by anything at the moment
        _ = serviceProvider.GetService<ISharedFolders>();

        // Remove the NamedPipeWorker disposable if present
        // causes crash on avalonia dispatcher thread for some reason
        // https://github.com/dotnet/runtime/issues/39902
        var disposables = serviceProvider.GetDisposables();
        disposables.RemoveAll(d => d is NamedPipeWorker);

        Logger.Trace("Disposing {Count} Disposables", disposables.Count);
    }

    private static void Dispatcher_UnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (Program.ShowExceptionDialog(e.Exception, true))
        {
            e.Handled = true;
        }
    }

    private static void TaskScheduler_UnobservedTaskException(
        object? sender,
        UnobservedTaskExceptionEventArgs e
    )
    {
        if (e.Observed || e.Exception is not Exception unobservedEx)
            return;

        try
        {
            var notificationService = Services.GetRequiredService<INotificationService>();

            Dispatcher.UIThread.Invoke(() =>
            {
                var originException = unobservedEx.InnerException ?? unobservedEx;
                notificationService.ShowPersistent(
                    $"Unobserved Task Exception - {originException.GetType().Name}",
                    originException.Message
                );
            });

            // Consider the exception observed if we were able to show a notification
            e.SetObserved();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to show Unobserved Task Exception notification");
        }
    }

    private static async void OnActivated(object? sender, ActivatedEventArgs args)
    {
        if (args is not ProtocolActivatedEventArgs protocolArgs)
        {
            Logger.Warn("Activated with unknown args: {Args}", args);
            return;
        }

        if (protocolArgs.Kind is ActivationKind.OpenUri)
        {
            Logger.Info("Activated with Protocol OpenUri: {Uri}", protocolArgs.Uri);

            // Ensure the uri scheme is our custom scheme
            if (
                !protocolArgs.Uri.Scheme.Equals(Program.UriHandler.Scheme, StringComparison.OrdinalIgnoreCase)
            )
            {
                Logger.Warn("Unknown scheme for OpenUri: {Uri}", protocolArgs.Uri);
                return;
            }

            var publisher = Services.GetRequiredService<IDistributedPublisher<string, Uri>>();

            await publisher.PublishAsync(UriHandler.IpcKeySend, protocolArgs.Uri);
        }
    }

    private static LoggingConfiguration ConfigureLogging()
    {
        var setupBuilder = LogManager.Setup();

        ConditionalAddLogViewerNLog(setupBuilder);

        LogManager
            .Setup()
            .SetupExtensions(builder => builder.RegisterTarget<RichConsoleTarget>("RichConsole"));

        setupBuilder.LoadConfigurationFromSection(Config);
        setupBuilder.LoadConfiguration(builder =>
        {
            // Filter some sources to be 'Warn' level or above only
            builder.ForLogger("System.*").WriteToNil(NLog.LogLevel.Warn);
            builder.ForLogger("Microsoft.*").WriteToNil(NLog.LogLevel.Warn);
            builder.ForLogger("Microsoft.Extensions.Http.*").WriteToNil(NLog.LogLevel.Warn);
            // Info or above
            builder.ForLogger("OpenIddict.*").WriteToNil(NLog.LogLevel.Warn);

            // Disable some trace logging by default, unless overriden by app settings
            var typesToDisableTrace = new[]
            {
                typeof(ConsoleViewModel),
                typeof(LoadableViewModelBase),
                typeof(TextEditorCompletionBehavior),
                typeof(CompletionProvider),
            };

            foreach (var type in typesToDisableTrace)
            {
                // Skip if app settings already set a level for this type
                if (
                    Config[$"Logging:LogLevel:{type.FullName}"] is { } levelStr
                    && Enum.TryParse<LogLevel>(levelStr, true, out _)
                )
                {
                    continue;
                }

                // Set minimum level to Debug for these types
                builder.ForLogger(type.FullName).WriteToNil(NLog.LogLevel.Debug);
            }

            // Debug console logging
            /*if (Debugger.IsAttached)
            {
                builder
                    .ForLogger()
                    .FilterMinLevel(NLog.LogLevel.Trace)
                    .WriteTo(
                        new DebuggerTarget("debugger")
                        {
                            Layout = "[${level:uppercase=true}]\t${logger:shortName=true}\t${message}"
                        }
                    )
                    .WithAsync();
            }*/

            // Console logging
            var consoleTarget = new RichConsoleTarget("console") { Theme = RichNLogTheme.Code2 };
            // Minimum levels for the console and file are replaced by the user's setting once settings load
            var defaultMinLevel = Settings.DefaultLogLevel.ToNLogLevel();
            builder.ForLogger().FilterMinLevel(defaultMinLevel).WriteTo(consoleTarget).WithAsync();

            // File logging
            // Use Compat.AppDataHome so logs follow --home-dir overrides
            var fileTarget = LogFileTarget.Create(Compat.LogsDir);
            builder.ForLogger().FilterMinLevel(defaultMinLevel).WriteTo(fileTarget).WithAsync();

#if SM_LOG_WINDOW
            // LogViewer target when debug mode
            builder
                .ForLogger()
                .FilterMinLevel(NLog.LogLevel.Trace)
                .WriteTo(new DataStoreLoggerTarget { Layout = "${message}" });
#endif
        });

        // Sentry
        if (SentrySdk.IsEnabled)
        {
            LogManager.Configuration.AddSentry(o =>
            {
                o.InitializeSdk = false;
                o.Layout = "${message}";
                o.ShutdownTimeoutSeconds = 5;
                o.IncludeEventDataOnBreadcrumbs = true;
                o.BreadcrumbLayout = "${logger}: ${message}";
                // Debug and higher are stored as breadcrumbs (default is Info)
                o.MinimumBreadcrumbLevel = NLog.LogLevel.Debug;
                // Error and higher is sent as event (default is Error)
                o.MinimumEventLevel = NLog.LogLevel.Error;
            });
        }

        LogManager.ReconfigExistingLoggers();

        return LogManager.Configuration;
    }

    /// <summary>
    /// Opens a dialog to save the current view as a screenshot.
    /// </summary>
    /// <remarks>Only available in debug builds.</remarks>
    [Conditional("DEBUG")]
    internal static void DebugSaveScreenshot(int dpi = 96)
    {
        const int scale = 2;
        dpi *= scale;

        var results = new List<MemoryStream>();
        var targets = new List<Visual?> { VisualRoot };

        foreach (var visual in targets.Where(x => x != null))
        {
            var rect = new Rect(visual!.Bounds.Size);

            var pixelSize = new PixelSize((int)rect.Width * scale, (int)rect.Height * scale);
            var dpiVector = new Vector(dpi, dpi);

            var ms = new MemoryStream();

            using (var bitmap = new RenderTargetBitmap(pixelSize, dpiVector))
            {
                bitmap.Render(visual);
                bitmap.Save(ms);
            }

            results.Add(ms);
        }

        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dest = await StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions()
                {
                    SuggestedFileName = "screenshot.png",
                    ShowOverwritePrompt = true,
                }
            );

            if (dest?.TryGetLocalPath() is { } localPath)
            {
                var localFile = new FilePath(localPath);
                foreach (var (i, stream) in results.Enumerate())
                {
                    var name = localFile.NameWithoutExtension;
                    if (results.Count > 1)
                    {
                        name += $"_{i + 1}";
                    }

                    localFile = localFile.Directory!.JoinFile(name + ".png");
                    localFile.Create();

                    await using var fileStream = localFile.Info.OpenWrite();
                    stream.Seek(0, SeekOrigin.Begin);
                    await stream.CopyToAsync(fileStream);
                }
            }
        });
    }

    [Conditional("SM_LOG_WINDOW")]
    private static void ConditionalAddLogViewer(IServiceCollection services)
    {
#if SM_LOG_WINDOW
        services.AddLogViewer();
#endif
    }

    [Conditional("SM_LOG_WINDOW")]
    private static void ConditionalAddLogViewerNLog(ISetupBuilder setupBuilder)
    {
#if SM_LOG_WINDOW
        setupBuilder.SetupExtensions(extensionBuilder =>
            extensionBuilder.RegisterTarget<DataStoreLoggerTarget>("DataStoreLogger")
        );
#endif
    }
}
