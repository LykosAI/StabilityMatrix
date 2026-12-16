using System.Text.RegularExpressions;
using Injectio.Attributes;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Cache;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Progress;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Processes;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Core.Models.Packages;

[RegisterSingleton<BasePackage, Omnichar>(Duplicate = DuplicateStrategy.Append)]
public partial class Omnichar(
    IGithubApiCache githubApi,
    ISettingsManager settingsManager,
    IDownloadService downloadService,
    IPrerequisiteHelper prerequisiteHelper,
    IPyInstallationManager pyInstallationManager,
    IPipWheelService pipWheelService,
    IRocmPackageHelper rocmPackageHelper
)
    : BaseGitPackage(
        githubApi,
        settingsManager,
        downloadService,
        prerequisiteHelper,
        pyInstallationManager,
        pipWheelService
    )
{
    public override string Name => "Omnichar";
    public override string RepositoryName => "OmniChar";
    public override string DisplayName { get; set; } = "Omnichar Studio";
    public override string Author => "omnichar";

    public override string Blurb =>
        "A node canvas for image and video where every frame keeps its history of takes. Runs Z-Image, Krea 2, FLUX.2, LTX and MiniMax H3 locally, with a LoRA trainer";

    public override string LicenseType => "GPL-3.0";
    public override string LicenseUrl => "https://github.com/omnichar/OmniChar/blob/main/LICENSE";

    // The repo also holds the web UI's source; the engine and its entry point live under core/.
    public override string LaunchCommand => "core/main.py";

    public override Uri PreviewImageUri =>
        new("https://raw.githubusercontent.com/omnichar/OmniChar/main/screenshots/hero.png");

    public override string MainBranch => "main";
    public override PackageDifficulty InstallerSortOrder => PackageDifficulty.Advanced;
    public override bool OfferInOneClickInstaller => false;

    // Matches upstream's .python-version.
    public override PyVersion RecommendedPythonVersion => Python.PyInstallationManager.Python_3_11_13;

    public override IEnumerable<TorchIndex> AvailableTorchIndices =>
        [TorchIndex.Cpu, TorchIndex.Cuda, TorchIndex.Rocm, TorchIndex.Mps];

    private bool HasRocmSupport() => rocmPackageHelper.GetCompatibility().IsCompatible;

    protected override IRocmPackageHelper? RocmPackageHelper => rocmPackageHelper;

    protected override RocmPackageProfile? GetRocmProfile(PyVersion pythonVersion) =>
        OmnicharRocmProfile.Default;

    public override TorchIndex GetRecommendedTorchVersion()
    {
        var preferNvidia = SettingsManager.Settings.PreferredGpu?.IsNvidia ?? HardwareHelper.HasNvidiaGpu();
        if (preferNvidia)
        {
            return TorchIndex.Cuda;
        }

        return HasRocmSupport() ? TorchIndex.Rocm : base.GetRecommendedTorchVersion();
    }

    // Takes are written into each project's own folder, not one shared output directory.
    public override string OutputFolderName => string.Empty;
    public override Dictionary<SharedOutputType, IReadOnlyList<string>>? SharedOutputFolders => null;

    /// <remarks>
    /// Symlink, because Omnichar has no model-paths config file to write; it scans its own
    /// ComfyUI-style category folders under core/models, and the whole of core/models is
    /// git-ignored upstream, so links there never collide with an update. Models it downloads and
    /// LoRAs it trains land in those folders too, so they reach the shared library.
    /// One source type per folder: a multi-source rule links each type in as a subfolder, which
    /// Omnichar's scanner would list as a single model. annotators/ (ControlNet preprocessor
    /// weights) and characters/ (.char files) have no shared folder type and stay local.
    /// </remarks>
    public override SharedFolderMethod RecommendedSharedFolderMethod => SharedFolderMethod.Symlink;

    public override IEnumerable<SharedFolderMethod> AvailableSharedFolderMethods =>
        [SharedFolderMethod.Symlink, SharedFolderMethod.None];

    public override SharedFolderLayout SharedFolderLayout =>
        new()
        {
            Rules =
            [
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.DiffusionModels],
                    TargetRelativePaths = ["core/models/diffusion_models"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.StableDiffusion],
                    TargetRelativePaths = ["core/models/checkpoints"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.VAE],
                    TargetRelativePaths = ["core/models/vae"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.TextEncoders],
                    TargetRelativePaths = ["core/models/text_encoders"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.Lora],
                    TargetRelativePaths = ["core/models/loras"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.ClipVision],
                    TargetRelativePaths = ["core/models/clip_vision"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.ControlNet],
                    TargetRelativePaths = ["core/models/controlnet"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.ESRGAN],
                    TargetRelativePaths = ["core/models/upscale_models"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.LatentUpscaleModels],
                    TargetRelativePaths = ["core/models/latent_upscale_models"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.ModelPatches],
                    TargetRelativePaths = ["core/models/model_patches"],
                },
                new SharedFolderLayoutRule
                {
                    SourceTypes = [SharedFolderType.Embeddings],
                    TargetRelativePaths = ["core/models/embeddings"],
                },
            ],
        };

    public override List<LaunchOptionDefinition> LaunchOptions =>
        [
            new()
            {
                Name = "Host",
                Type = LaunchOptionType.String,
                DefaultValue = "127.0.0.1",
                Options = ["--host"],
            },
            new()
            {
                Name = "Port",
                Type = LaunchOptionType.String,
                DefaultValue = "8848",
                Options = ["--port"],
            },
            new()
            {
                Name = "Listen",
                Type = LaunchOptionType.Bool,
                Description = "Bind 0.0.0.0 so other machines on your network can reach it",
                Options = ["--listen"],
            },
            new()
            {
                Name = "Memory Profile",
                Type = LaunchOptionType.Bool,
                Description = "Detected automatically when none is set",
                MaxSelectedOptions = 1,
                Options = ["--profile gpu-max", "--profile lowvram", "--profile cpu"],
            },
            new()
            {
                Name = "VRAM Budget",
                Type = LaunchOptionType.String,
                Description = "Treat the GPU as having this many GB of usable VRAM",
                Options = ["--vram-budget"],
            },
            new()
            {
                Name = "Multi-GPU Split",
                Type = LaunchOptionType.String,
                Description =
                    "Split one image's denoise across GPUs, e.g. pipefusion=2. Detected automatically with 2+ GPUs",
                Options = ["--multi-gpu"],
            },
            LaunchOptionDefinition.Extras,
        ];

    public override async Task InstallPackage(
        string installLocation,
        InstalledPackage installedPackage,
        InstallPackageOptions options,
        IProgress<ProgressReport>? progress = null,
        Action<ProcessOutput>? onConsoleOutput = null,
        CancellationToken cancellationToken = default
    )
    {
        progress?.Report(new ProgressReport(-1f, "Setting up venv", isIndeterminate: true));

        await using var venvRunner = await SetupVenvPure(
                installLocation,
                pythonVersion: options.PythonOptions.PythonVersion
            )
            .ConfigureAwait(false);

        var torchIndex = options.PythonOptions.TorchIndex ?? GetRecommendedTorchVersion();

        if (torchIndex == TorchIndex.Rocm)
        {
            if (!HasRocmSupport())
            {
                throw new InvalidOperationException(
                    rocmPackageHelper.GetCompatibility().FailureReason
                        ?? "This machine cannot use ROCm, so the ROCm torch build cannot be installed."
                );
            }

            await TryInstallRocmTorchAsync(
                    venvRunner,
                    options,
                    installedPackage,
                    progress,
                    onConsoleOutput,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var rocmProfile = RequireRocmProfile(
                options.PythonOptions.PythonVersion ?? RecommendedPythonVersion
            );
            var rocmConfig = await rocmPackageHelper
                .BuildRocmInstallConfigAsync(venvRunner, rocmProfile, cancellationToken)
                .ConfigureAwait(false);
            rocmConfig = rocmConfig with
            {
                PostInstallPipArgs = FrontendRequirement(options.VersionOptions.VersionTag),
            };

            await StandardPipInstallProcessAsync(
                    venvRunner,
                    options,
                    installedPackage,
                    rocmConfig,
                    onConsoleOutput,
                    progress,
                    cancellationToken
                )
                .ConfigureAwait(false);

            progress?.Report(new ProgressReport(1, "Install complete", isIndeterminate: false));
            return;
        }

        // Torch goes in first from the index picked for this GPU, so the engine's install below
        // finds it satisfied instead of pulling a second, generic build from PyPI.
        progress?.Report(new ProgressReport(-1f, "Installing torch...", isIndeterminate: true));
        var cuda =
            torchIndex == TorchIndex.Cuda
                ? PickCudaTorch(
                    SettingsManager.Settings.PreferredGpu?.ComputeCapabilityValue
                        ?? HardwareHelper
                            .IterGpuInfo()
                            .Where(gpu => gpu.IsNvidia)
                            .Max(gpu => gpu.ComputeCapabilityValue),
                    HardwareHelper.GetNvidiaDriverVersion()
                )
                : NonCudaTorch;
        var torchPipArgs = GetTorchPipArgs(torchIndex, cuda.Torch, cuda.Torchvision, cudaIndex: cuda.Index)
            .WithTorchAudio(cuda.Torchaudio);
        if (installedPackage.PipOverrides != null)
        {
            torchPipArgs = torchPipArgs.WithUserOverrides(installedPackage.PipOverrides);
        }
        await venvRunner.PipInstall(torchPipArgs, onConsoleOutput).ConfigureAwait(false);

        var config = new PipInstallConfig
        {
            // --no-sources: upstream's pyproject pins torch to cu126 on Windows for its own
            // launcher; the GPU check above decides here instead. "parallel" (xfuser) is left out,
            // as upstream's own "all" extra does, because it often fails to build.
            ExtraPipArgs = ["--no-sources", "-e", "./core[runtime,server,training]"],
            // The prebuilt web UI, so no Node toolchain is needed. Both halves release in lockstep.
            PostInstallPipArgs = FrontendRequirement(options.VersionOptions.VersionTag),
            SkipTorchInstall = true,
        };

        await StandardPipInstallProcessAsync(
                venvRunner,
                options,
                installedPackage,
                config,
                onConsoleOutput,
                progress,
                cancellationToken
            )
            .ConfigureAwait(false);

        progress?.Report(new ProgressReport(1, "Install complete", isIndeterminate: false));
    }

    private static readonly (string Index, string Torch, string Torchvision, string Torchaudio) NonCudaTorch =
        ("", "", "", "");

    /// <summary>
    /// Port of pick_torch_index and torch_pins_for in upstream's core/webui.sh. cu126 is the last
    /// index built for Maxwell to Volta and runs everything up to Hopper. Blackwell needs cu128 or
    /// newer, and cu130 needs a 580+ driver; cu128 stopped at torch 2.11, so it is pinned there.
    /// </summary>
    internal static (string Index, string Torch, string Torchvision, string Torchaudio) PickCudaTorch(
        decimal? computeCapability,
        Version? driverVersion
    )
    {
        if (computeCapability is not >= 10.0m)
        {
            return ("cu126", "", "", "");
        }

        if (driverVersion is not null && driverVersion.Major < 580)
        {
            return ("cu128", "==2.11.0", "==0.26.0", "==2.11.0");
        }

        return ("cu130", "", "", "");
    }

    internal static string[] FrontendRequirement(string? versionTag)
    {
        // Branch installs track main, which can run ahead of the newest published UI; --upgrade,
        // or an update keeps whichever UI was installed first.
        if (versionTag is null || !ReleaseTagRegex().IsMatch(versionTag))
        {
            return ["--upgrade", "omnichar-frontend"];
        }

        return [$"omnichar-frontend=={versionTag.TrimStart('v')}"];
    }

    [GeneratedRegex(@"^v?\d+(\.\d+){1,3}$")]
    private static partial Regex ReleaseTagRegex();

    public override async Task RunPackage(
        string installLocation,
        InstalledPackage installedPackage,
        RunPackageOptions options,
        Action<ProcessOutput>? onConsoleOutput = null,
        CancellationToken cancellationToken = default
    )
    {
        await SetupVenv(installLocation, pythonVersion: PyVersion.Parse(installedPackage.PythonVersion))
            .ConfigureAwait(false);

        // Upstream's defaults (./models, ./.inline, ./extensions) are relative to core/, and
        // they're git-ignored there.
        VenvRunner.WorkingDirectory = new DirectoryPath(installLocation, "core");

        // The build-constraints path is relative to the install dir, which is no longer the working
        // directory, and extension installs run uv from inside the engine.
        VenvRunner.UpdateEnvironmentVariables(env => env.Remove("UV_BUILD_CONSTRAINT"));

        // Updates come through Stability Matrix, so the engine shouldn't point users at pip.
        VenvRunner.UpdateEnvironmentVariables(env => env.SetItem("INLINE_NO_UPDATE_CHECK", "1"));

        var selectedTorchIndex = installedPackage.PreferredTorchIndex ?? GetRecommendedTorchVersion();

        if (rocmPackageHelper.ShouldApplyLaunchEnvironment(selectedTorchIndex))
        {
            VenvRunner.UpdateEnvironmentVariables(env =>
                env.SetItems(
                    rocmPackageHelper.BuildLaunchEnvironment(
                        RequireRocmProfile(PyVersion.Parse(installedPackage.PythonVersion))
                    )
                )
            );
        }

        foreach (var line in GetLaunchNoticeLines(installedPackage))
        {
            onConsoleOutput?.Invoke(ProcessOutput.FromStdOutLine($"{line}{Environment.NewLine}"));
        }

        if (await WarnIfNvidiaDriverBelowCu130MinimumAsync(VenvRunner, onConsoleOutput).ConfigureAwait(false))
        {
            return;
        }

        VenvRunner.RunDetached(
            [Path.Combine(installLocation, options.Command ?? LaunchCommand), .. options.Arguments],
            HandleConsoleOutput,
            OnExit
        );

        return;

        void HandleConsoleOutput(ProcessOutput s)
        {
            onConsoleOutput?.Invoke(s);

            // Uvicorn's line, not the engine's own "Serving on": it only prints once the port is bound.
            if (!s.Text.Contains("Uvicorn running on", StringComparison.OrdinalIgnoreCase))
                return;

            WebUrl = BrowserUrl(s.Text) ?? WebUrl;
            OnStartupComplete(WebUrl);
        }
    }

    /// <summary>
    /// The URL a browser can open from uvicorn's startup line. A wildcard bind (--listen, or
    /// --host ::) is reachable on loopback, which the browser can't use as a literal host.
    /// </summary>
    internal static string? BrowserUrl(string uvicornLine)
    {
        var match = WebUrlRegex().Match(uvicornLine);
        if (!match.Success)
        {
            return null;
        }

        var host = match.Groups["host"].Value switch
        {
            "0.0.0.0" or "[::]" => "127.0.0.1",
            var other => other,
        };
        return $"{match.Groups["scheme"].Value}://{host}:{match.Groups["port"].Value}";
    }

    [GeneratedRegex(@"(?<scheme>https?)://(?<host>\[[0-9A-Fa-f:.]+\]|[^\s:/\[\]]+):(?<port>\d+)")]
    private static partial Regex WebUrlRegex();

    private IReadOnlyList<string> GetLaunchNoticeLines(InstalledPackage installedPackage)
    {
        var selectedTorchIndex = installedPackage.PreferredTorchIndex ?? GetRecommendedTorchVersion();

        if (!rocmPackageHelper.ShouldApplyLaunchEnvironment(selectedTorchIndex))
        {
            return [];
        }

        return [.. rocmPackageHelper.GetLaunchNoticeLines(selectedTorchIndex)];
    }
}
