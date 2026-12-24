using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AsyncAwaitBestPractices;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommandLine;
using MessagePipe;
using Microsoft.Extensions.DependencyInjection;
using NLog;
using Polly.Contrib.WaitAndRetry;
using Projektanker.Icons.Avalonia;
using Projektanker.Icons.Avalonia.FontAwesome;
using Semver;
using Sentry;
using StabilityMatrix.Avalonia.Controls.VendorLabs;
using StabilityMatrix.Avalonia.Controls.VendorLabs.Cache;
using StabilityMatrix.Avalonia.Helpers;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Avalonia.ViewModels.Dialogs;
using StabilityMatrix.Avalonia.Views.Dialogs;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Processes;
using StabilityMatrix.Core.Updater;

namespace StabilityMatrix.Avalonia;

public static class Program
{
    private static Logger? _logger;
    private static Logger Logger => _logger ??= LogManager.GetCurrentClassLogger();

    private static Mutex? singleInstanceMutex;

    public const string ShowWindowIpcKey = "show_window";

    public static AppArgs Args { get; private set; } = new();

    public static bool IsDebugBuild { get; private set; }

    public static Stopwatch StartupTimer { get; } = new();

    public static UriHandler UriHandler { get; } = new("stabilitymatrix", "StabilityMatrix");

    public static Uri MessagePipeUri { get; } = new("stabilitymatrix://app");

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        StartupTimer.Start();
        ProcessRunner.SanitizeCurrentProcessPythonEnvironment();

        SetDebugBuild();

        var parseResult = Parser
            .Default.ParseArguments<AppArgs>(args)
            .WithNotParsed(errors =>
            {
                foreach (var error in errors)
                {
                    Console.Error.WriteLine(error.ToString());
                }
            });

        if (
            parseResult.Errors.Any(x =>
                x.Tag is ErrorType.HelpRequestedError or ErrorType.VersionRequestedError
            )
        )
        {
            Environment.Exit(0);
            return;
        }

        Args = parseResult.Value ?? new AppArgs();

        if (Args.HomeDirectoryOverride is { } homeDirArg)
        {
            // Resolve relative paths now, so later consumers (file browser, file:// URIs) get absolute paths
            var homeDir = Path.GetFullPath(homeDirArg);
            Compat.SetAppDataHome(homeDir);
            GlobalConfig.HomeDir = homeDir;
        }

        // Launched for custom URI scheme, handle and
        // on macOS we use activation events so ignore this.
        // Windows registers the scheme handler with --uri, but on Linux the .desktop handler
        // invokes us with the URI as a bare positional argument (%u), so accept that form too.
        var uriArg = Args.Uri
            ?? args.FirstOrDefault(a =>
                a.StartsWith($"{UriHandler.Scheme}://", StringComparison.OrdinalIgnoreCase)
            );

        if (!Compat.IsMacOS && uriArg is not null)
        {
            if (Uri.TryCreate(uriArg, UriKind.Absolute, out var uri))
            {
                HandleUriScheme(uri);
            }
            else
            {
                Console.Error.WriteLine($"Invalid URI argument: {uriArg}");
                Environment.Exit(1);
            }
        }

        if (Args.WaitForExitPid is { } waitExitPid)
        {
            WaitForPidExit(waitExitPid, TimeSpan.FromSeconds(30));
        }

        HandleUpdateReplacement();
        HandleUpdateCleanup();

        // Avalonia on Linux runs on X11 (XWayland under Wayland) and throws "XOpenDisplay failed" without one
        if (Compat.IsLinux && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            Console.Error.WriteLine(
                "No display found: the DISPLAY environment variable is not set. "
                    + "Stability Matrix needs a desktop session with X11 or XWayland."
            );
            Environment.Exit(1);
        }

        // Single-instance check: if another instance is running, signal it to show and exit
        if (!Compat.IsMacOS)
        {
            singleInstanceMutex = new Mutex(true, "StabilityMatrix_SingleInstance", out var createdNew);
            if (!createdNew)
            {
                if (Args.WaitForExitPid is null)
                {
                    SignalExistingInstanceAndExit();
                    return;
                }

                // Relaunched by an update or restart: the previous process may still hold the mutex
                AcquireMutexFromExitingInstance(singleInstanceMutex, TimeSpan.FromSeconds(30));
            }
        }

        var infoVersion = Assembly
            .GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        Compat.AppVersion = SemVersion.Parse(infoVersion ?? "0.0.0", SemVersionStyles.Strict);

        // Configure exception dialog for unhandled exceptions
        if (!Debugger.IsAttached || Args.DebugExceptionDialog)
        {
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        }

        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

        // Configure Sentry
        if (!Args.NoSentry && (!Debugger.IsAttached || Args.DebugSentry))
        {
            ConfigureSentry();
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// Waits for the single-instance mutex held by a process that is shutting down.
    /// </summary>
    private static void AcquireMutexFromExitingInstance(Mutex mutex, TimeSpan timeout)
    {
        try
        {
            if (!mutex.WaitOne(timeout))
            {
                Logger.Warn(
                    "Timed out ({Timeout:g}) waiting for the previous instance to release the single-instance mutex",
                    timeout
                );
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous process exited without releasing it; this thread owns it now.
        }
    }

    /// <summary>
    /// Sends a show-window signal to the existing instance via named pipe and exits.
    /// </summary>
    [DoesNotReturn]
    private static void SignalExistingInstanceAndExit()
    {
        try
        {
            var services = new ServiceCollection();
            services.AddMessagePipe().AddNamedPipeInterprocess("StabilityMatrix");
            using var provider = services.BuildServiceProvider();
            var publisher = provider.GetRequiredService<IDistributedPublisher<string, Uri>>();

            publisher
                .PublishAsync(ShowWindowIpcKey, new Uri("stabilitymatrix://show-window"))
                .AsTask()
                .Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Failed to signal existing instance: {e.Message}");
        }

        Environment.Exit(0);
    }

    [DoesNotReturn]
    private static void HandleUriScheme(Uri uri)
    {
        Console.Error.WriteLine($"Handling URI: {uri}");

        if (!string.Equals(uri.Scheme, UriHandler.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Unknown URI scheme: {uri.Scheme}");
            Environment.Exit(1);
        }

        try
        {
            UriHandler.SendAndExit(uri);
            Environment.Exit(0);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Uri handler encountered an error: {e.Message}");
            Environment.Exit(1);
        }
    }

    /// <summary>
    /// Called in <see cref="BuildAvaloniaApp"/> and UI tests to setup static configurations
    /// </summary>
    internal static void SetupAvaloniaApp()
    {
        IconProvider.Current.Register<FontAwesomeIconProvider>();

        // Use our custom image loader for custom local load error handling
        ImageLoader.AsyncImageLoader.Dispose();
        ImageLoader.AsyncImageLoader = new FallbackRamCachedWebImageLoader();

        // Setup BetterAsyncImage cache provider
        BetterAsyncImageCacheProvider.DefaultCache = new ImageCache(
            new CacheOptions
            {
                BaseCachePath = Path.Combine(Path.GetTempPath(), "StabilityMatrix", "Cache"),
                CacheDuration = TimeSpan.FromDays(1),
                MaxMemoryCacheCount = 100,
            }
        );
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
    {
        SetupAvaloniaApp();

        var app = AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();

        // .With<T>() replaces the registered options instance wholesale, so each platform's
        // options must be composed into a single object before applying.
        var win32Options = new Win32PlatformOptions { OverlayPopups = Args.UseOverlayPopups };
        var x11Options = new X11PlatformOptions { OverlayPopups = true, WmClass = "stabilitymatrix" };
        var macOptions = new AvaloniaNativePlatformOptions { OverlayPopups = true };

        if (Args.UseOpenGlRendering)
        {
            win32Options.RenderingMode = [Win32RenderingMode.Wgl, Win32RenderingMode.Software];
        }

        if (Args.UseVulkanRendering)
        {
            win32Options.RenderingMode = [Win32RenderingMode.Vulkan];
            x11Options.RenderingMode = [X11RenderingMode.Vulkan];
        }

        if (Args.DisableGpuRendering)
        {
            win32Options.RenderingMode = [Win32RenderingMode.Software];
            x11Options.RenderingMode = [X11RenderingMode.Software];
            macOptions.RenderingMode = [AvaloniaNativeRenderingMode.Software];
        }

        return app.With(win32Options).With(x11Options).With(macOptions);
    }

    private static void HandleUpdateReplacement()
    {
        // Check if we're in the named update folder or the legacy update folder for 1.2.0 -> 2.0.0
        if (Compat.AppCurrentDir.Name is not (UpdateHelper.UpdateFolderName or "Update"))
            return;

        if (Compat.AppCurrentDir.Parent is not { } parentDir)
            return;

        // Copy our current file to the parent directory, overwriting the old app file

        var isCopied = false;

        foreach (
            var delay in Backoff.DecorrelatedJitterBackoffV2(
                TimeSpan.FromMilliseconds(300),
                retryCount: 6,
                fastFirst: true
            )
        )
        {
            try
            {
                if (Compat.IsMacOS)
                {
                    var currentApp = Compat.AppBundleCurrentPath!;
                    var targetApp = parentDir.JoinDir(Compat.GetAppName());

                    // Since macOS has issues with signature caching, delete the target app first
                    if (targetApp.Exists)
                    {
                        targetApp.Delete(true);
                    }

                    currentApp.CopyTo(targetApp);
                }
                else
                {
                    var currentExe = Compat.AppCurrentPath;
                    var targetExe = parentDir.JoinFile(Compat.GetExecutableName());

                    currentExe.CopyTo(targetExe, true);
                }

                isCopied = true;
                break;
            }
            catch (Exception)
            {
                Thread.Sleep(delay);
            }
        }

        if (!isCopied)
        {
            Logger.Error("Failed to copy current executable to parent directory");
            Environment.Exit(1);
        }

        var targetAppOrBundle = Path.Combine(parentDir, Compat.GetAppName());

        // Ensure permissions are set for unix
        if (Compat.IsUnix)
        {
            File.SetUnixFileMode(
                targetAppOrBundle, // 0755
                UnixFileMode.UserRead
                    | UnixFileMode.UserWrite
                    | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead
                    | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead
                    | UnixFileMode.OtherExecute
            );
        }

        // Start the new app while passing our own PID to wait for exit
        ProcessRunner.StartApp(
            targetAppOrBundle,
            new[] { "--wait-for-exit-pid", $"{Environment.ProcessId}" }
        );

        // Shutdown the current app
        Environment.Exit(0);
    }

    private static void HandleUpdateCleanup()
    {
        // Delete update folder if it exists in current directory
        if (UpdateHelper.UpdateFolder is { Exists: true } updateDir)
        {
            try
            {
                updateDir.Delete(true);
            }
            catch (Exception e)
            {
                Logger.Error(e, "Failed to delete update folder");
            }
        }
    }

    /// <summary>
    /// Wait for an external process to exit,
    /// ignores if process is not found, already exited, or throws an exception
    /// </summary>
    /// <param name="pid">External process PID</param>
    /// <param name="timeout">Timeout to wait for process to exit</param>
    private static void WaitForPidExit(int pid, TimeSpan timeout)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            process.WaitForExitAsync(new CancellationTokenSource(timeout).Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            Logger.Warn("Timed out ({Timeout:g}) waiting for process {Pid} to exit", timeout, pid);
        }
        catch (SystemException e)
        {
            Logger.Warn(e, "Failed to wait for process {Pid} to exit", pid);
        }
        catch (Exception e)
        {
            Logger.Error(e, "Unexpected error during WaitForPidExit");
            throw;
        }
    }

    private static void ConfigureSentry()
    {
        SentrySdk.Init(o =>
        {
            o.Dsn =
                "https://eac7a5ea065d44cf9a8565e0f1817da2@o4505314753380352.ingest.sentry.io/4505314756067328";
            o.StackTraceMode = StackTraceMode.Enhanced;
            o.TracesSampleRate = 1.0;
            o.IsGlobalModeEnabled = true;
            // Enables Sentry's "Release Health" feature.
            o.AutoSessionTracking = true;
            // 1.0 to capture 100% of transactions for performance monitoring.
            o.TracesSampleRate = 1.0;
#if DEBUG
            o.Environment = "Development";
#endif
            // Filters
            o.SetBeforeSend(
                (sentryEvent, _) =>
                {
                    // Ignore websocket errors from ComfyClient
                    if (sentryEvent.Logger == "Websocket.Client.WebsocketClient")
                    {
                        return null;
                    }

                    return sentryEvent;
                }
            );
        });
    }

    private static void TaskScheduler_UnobservedTaskException(
        object? sender,
        UnobservedTaskExceptionEventArgs e
    )
    {
        if (e.Exception is Exception ex)
        {
            Logger.Error(ex, "Unobserved Task Exception");
        }
    }

    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is not Exception ex)
            return;

        ShowExceptionDialog(ex, false);
    }

    internal static bool ShowExceptionDialog(Exception ex, bool isRecoverable)
    {
        SentryId? sentryId = null;

        // Exception automatically logged by Sentry if enabled
        if (SentrySdk.IsEnabled)
        {
            ex.SetSentryMechanism(
                isRecoverable ? "Dispatcher.UnhandledException" : "AppDomain.UnhandledException",
                handled: isRecoverable
            );

            sentryId = SentrySdk.CaptureException(ex);

            if (!isRecoverable)
            {
                SentrySdk.FlushAsync().SafeFireAndForget();
            }

            Logger.Warn(ex, "Unhandled {Type}: {Message}", ex.GetType().Name, ex.Message);
        }
        else
        {
            Logger.Fatal(ex, "Unhandled {Type}: {Message}", ex.GetType().Name, ex.Message);
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            var viewModel = new ExceptionViewModel
            {
                Exception = ex,
                SentryId = sentryId,
                IsRecoverable = isRecoverable,
            };

            var dialog = new ExceptionDialog { DataContext = viewModel };

            // We can only show dialog if main window exists, and is visible
            if (lifetime.MainWindow is { PlatformImpl: not null, IsVisible: true } mainWindow)
            {
                // Configure for dialog mode
                dialog.ShowAsDialog = true;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;

                // Show synchronously without blocking UI thread
                // https://github.com/AvaloniaUI/Avalonia/issues/4810#issuecomment-704259221
                var cts = new CancellationTokenSource();

                dialog
                    .ShowDialog(mainWindow)
                    .ContinueWith(
                        _ =>
                        {
                            cts.Cancel();
                            if (!isRecoverable || !viewModel.IsContinueResult)
                            {
                                ExitWithException(ex);
                            }
                        },
                        TaskScheduler.FromCurrentSynchronizationContext()
                    );

                Dispatcher.UIThread.MainLoop(cts.Token);
                return viewModel.IsContinueResult;
            }
            else
            {
                // No parent window available
                var cts = new CancellationTokenSource();
                // Exit on token cancellation only if not recoverable or user didn't choose continue
                cts.Token.Register(() =>
                {
                    if (!isRecoverable || !viewModel.IsContinueResult)
                    {
                        ExitWithException(ex);
                    }
                });

                dialog.ShowWithCts(cts);

                Dispatcher.UIThread.MainLoop(cts.Token);
                return viewModel.IsContinueResult;
            }
        }

        return false;
    }

    [DoesNotReturn]
    public static void ExitWithException(Exception exception)
    {
        if (SentrySdk.IsEnabled)
        {
            SentrySdk.Flush();
        }
        App.Shutdown(1);
        Dispatcher.UIThread.InvokeShutdown();
        Environment.Exit(Marshal.GetHRForException(exception));
    }

    [Conditional("DEBUG")]
    private static void SetDebugBuild()
    {
        IsDebugBuild = true;
    }
}
