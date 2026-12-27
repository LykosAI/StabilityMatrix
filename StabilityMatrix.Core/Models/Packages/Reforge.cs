using System.Collections.Immutable;
using Injectio.Attributes;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Cache;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Progress;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Processes;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Core.Models.Packages;

[RegisterSingleton<BasePackage, Reforge>(Duplicate = DuplicateStrategy.Append)]
public class Reforge(
    IGithubApiCache githubApi,
    ISettingsManager settingsManager,
    IDownloadService downloadService,
    IPrerequisiteHelper prerequisiteHelper,
    IPyInstallationManager pyInstallationManager,
    IPipWheelService pipWheelService,
    IRocmPackageHelper rocmPackageHelper
)
    : SDWebForge(
        githubApi,
        settingsManager,
        downloadService,
        prerequisiteHelper,
        pyInstallationManager,
        pipWheelService
    )
{
    public override string Name => "reforge";
    public override string Author => "Panchovix";
    public override string RepositoryName => "stable-diffusion-webui-reForge";
    public override string DisplayName { get; set; } = "Stable Diffusion WebUI reForge";
    public override string Blurb =>
        "Stable Diffusion WebUI reForge is a platform on top of Stable Diffusion WebUI (based on Gradio) to make development easier, optimize resource management, speed up inference, and study experimental features.";
    public override string LicenseUrl =>
        "https://github.com/Panchovix/stable-diffusion-webui-reForge/blob/main/LICENSE.txt";
    public override Uri PreviewImageUri => new("https://cdn.lykos.ai/sm/packages/reforge/preview.webp");
    public override PackageDifficulty InstallerSortOrder => PackageDifficulty.Recommended;
    public override bool OfferInOneClickInstaller => true;
    public override PackageType PackageType => PackageType.SdInference;
    public override PyVersion RecommendedPythonVersion => Python.PyInstallationManager.Python_3_12_10;

    public override Dictionary<SharedFolderType, IReadOnlyList<string>> SharedFolders =>
        new()
        {
            [SharedFolderType.StableDiffusion] = ["models/Stable-diffusion/sd"],
            [SharedFolderType.Lora] = ["models/Lora"],
            [SharedFolderType.LyCORIS] = ["models/LyCORIS"],
            [SharedFolderType.ESRGAN] = ["models/ESRGAN"],
            [SharedFolderType.GFPGAN] = ["models/GFPGAN"],
            [SharedFolderType.RealESRGAN] = ["models/RealESRGAN"],
            [SharedFolderType.SwinIR] = ["models/SwinIR"],
            [SharedFolderType.ApproxVAE] = ["models/VAE-approx"],
            [SharedFolderType.VAE] = ["models/VAE"],
            [SharedFolderType.DeepDanbooru] = ["models/deepbooru"],
            [SharedFolderType.Karlo] = ["models/karlo"],
            [SharedFolderType.Embeddings] = ["embeddings"],
            [SharedFolderType.Hypernetwork] = ["models/hypernetworks"],
            [SharedFolderType.ControlNet] = ["models/ControlNet/ControlNet"],
            [SharedFolderType.Codeformer] = ["models/Codeformer"],
            [SharedFolderType.LDSR] = ["models/LDSR"],
            [SharedFolderType.AfterDetailer] = ["models/adetailer"],
            [SharedFolderType.T2IAdapter] = ["models/ControlNet/T2IAdapter"],
            [SharedFolderType.IpAdapter] = ["models/ipadapter/IpAdapter"],
            [SharedFolderType.IpAdapters15] = ["models/ipadapter/IpAdapters15"],
            [SharedFolderType.IpAdaptersXl] = ["models/ipadapter/IpAdaptersXl"],
            [SharedFolderType.SVD] = ["models/svd"],
            [SharedFolderType.TextEncoders] = ["models/text_encoders"],
            [SharedFolderType.DiffusionModels] = ["models/diffusion_models"],
            [SharedFolderType.ClipVision] = ["models/clip_vision"],
            [SharedFolderType.ModelPatches] = ["models/model_patches"],
            [SharedFolderType.LatentUpscaleModels] = ["models/latent_upscale_models"],
            [SharedFolderType.AudioEncoders] = ["models/audio_encoders"],
            [SharedFolderType.GeometryEstimation] = ["models/geometry_estimation"],
            [SharedFolderType.BackgroundRemoval] = ["models/background_removal"],
        };

    private static readonly string[] ObsoleteSharedFolderPaths =
    [
        "models/Stable-diffusion/unet",
        "models/text_encoder",
        "models/controlnet/ControlNet",
        "models/controlnet/T2IAdapter",
        "models/controlnet/IpAdapter",
        "models/controlnet/DiffusersIpAdapters",
        "models/controlnet/DiffusersIpAdaptersXL",
    ];

    public override async Task SetupModelFolders(
        DirectoryPath installDirectory,
        SharedFolderMethod sharedFolderMethod
    )
    {
        await RemoveObsoleteSharedFolderLinks(installDirectory).ConfigureAwait(false);
        await base.SetupModelFolders(installDirectory, sharedFolderMethod).ConfigureAwait(false);
    }

    public override async Task RemoveModelFolderLinks(
        DirectoryPath installDirectory,
        SharedFolderMethod sharedFolderMethod
    )
    {
        await base.RemoveModelFolderLinks(installDirectory, sharedFolderMethod).ConfigureAwait(false);
        await RemoveObsoleteSharedFolderLinks(installDirectory).ConfigureAwait(false);
    }

    private async Task RemoveObsoleteSharedFolderLinks(DirectoryPath installDirectory)
    {
        var currentPaths = SharedFolders!
            .Values.SelectMany(paths => paths)
            .Select(path => path.Replace('\\', '/'))
            .ToHashSet(Compat.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var relativePath in ObsoleteSharedFolderPaths)
        {
            var normalized = relativePath.Replace('\\', '/');
            if (currentPaths.Contains(normalized))
            {
                continue;
            }

            var link = installDirectory.JoinDir(relativePath);
            if (!link.Exists || !link.IsSymbolicLink)
            {
                continue;
            }

            await link.DeleteAsync(false).ConfigureAwait(false);
        }
    }

    private const string StableDiffusionRepoOverride =
        "https://github.com/joypaul162/Stability-AI-stablediffusion.git";

    public override List<LaunchOptionDefinition> LaunchOptions
    {
        get
        {
            var baseLaunchOptions = new List<LaunchOptionDefinition>(base.LaunchOptions);
            baseLaunchOptions.RemoveAll(option =>
                option.Name is "Pin Shared Memory" or "CUDA Stream" or "No half-precision VAE"
            );
            var extrasIndex = baseLaunchOptions.FindIndex(x => x.Name == LaunchOptionDefinition.Extras.Name);
            var insertIndex = extrasIndex >= 0 ? extrasIndex : baseLaunchOptions.Count;

            // Adjust inherited launch defaults for the Windows ROCm path before inserting reForge-specific options.
            // Makes the reForge-specific attention options visible in the UI and leaves them unset by default
            // for non-Windows-ROCm installs so reForge can keep using its normal internal attention selection.
            ReforgeWindowsRocmProfile.Default.ApplyWindowsRocmLaunchDefaults(
                baseLaunchOptions,
                rocmPackageHelper
            );

            baseLaunchOptions.InsertRange(
                insertIndex,
                [
                    new LaunchOptionDefinition
                    {
                        Name = "VRAM Headroom",
                        Type = LaunchOptionType.String,
                        DefaultValue = "0",
                        Description = "Extra VRAM in GB for dynamic VRAM to keep free",
                        Options = ["--vram-headroom"],
                    },
                    new LaunchOptionDefinition
                    {
                        Name = "Attention Kernel",
                        Type = LaunchOptionType.Bool,
                        InitialValue = ReforgeWindowsRocmProfile.Default.GetPreferredCrossAttentionArgument(
                            rocmPackageHelper
                        ),
                        MaxSelectedOptions = 1,
                        Options =
                        [
                            "--attention-split",
                            "--attention-quad",
                            "--attention-pytorch",
                            "--xformers",
                            "--use-flash-attention",
                            "--use-sage-attention",
                            "--use-ck-attention",
                        ],
                    },
                    new LaunchOptionDefinition
                    {
                        Name = "VAE Precision",
                        Type = LaunchOptionType.Bool,
                        InitialValue = Compat.IsMacOS ? "--vae-in-fp32" : null,
                        MaxSelectedOptions = 1,
                        Options = ["--vae-in-fp32", "--vae-in-fp16", "--vae-in-bf16"],
                    },
                    new LaunchOptionDefinition
                    {
                        Name = "Memory Management",
                        Type = LaunchOptionType.Bool,
                        Description = "Use for troubleshooting or compatibility.",
                        Options =
                        [
                            "--disable-dynamic-vram",
                            "--disable-pinned-memory",
                            "--disable-async-offload",
                        ],
                    },
                ]
            );

            return baseLaunchOptions;
        }
    }

    // Prefer ROCm on Linux AMD systems and use the helper-managed Windows ROCm install/launch flow when supported.
    public override TorchIndex GetRecommendedTorchVersion()
    {
        var preferRocm =
            (Compat.IsLinux && (SettingsManager.Settings.PreferredGpu?.IsAmd ?? HardwareHelper.PreferRocm()))
            || rocmPackageHelper.GetCompatibility().IsCompatible;

        if (AvailableTorchIndices.Contains(TorchIndex.Rocm) && preferRocm)
        {
            return TorchIndex.Rocm;
        }

        return base.GetRecommendedTorchVersion();
    }

    public override async Task InstallPackage(
        string installLocation,
        InstalledPackage installedPackage,
        InstallPackageOptions options,
        IProgress<ProgressReport>? progress = null,
        Action<ProcessOutput>? onConsoleOutput = null,
        CancellationToken cancellationToken = default
    )
    {
        var torchIndex = options.PythonOptions.TorchIndex ?? GetRecommendedTorchVersion();

        if (!rocmPackageHelper.ShouldApplyWindowsLaunchEnvironment(torchIndex))
        {
            await base.InstallPackage(
                    installLocation,
                    installedPackage,
                    options,
                    progress,
                    onConsoleOutput,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        progress?.Report(new ProgressReport(-1f, "Setting up venv", isIndeterminate: true));
        var dependencies = PrepareDependencies(installLocation, options);
        await using var venvRunner = await SetupVenvPure(
                installLocation,
                pythonVersion: options.PythonOptions.PythonVersion
            )
            .ConfigureAwait(false);

        var profile = ReforgeWindowsRocmProfile.CreateProfile(
            GetRequirementsPaths(installLocation),
            dependencies
        );
        var config = rocmPackageHelper.BuildWindowsNativeInstallConfig(profile);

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

        await rocmPackageHelper
            .InstallWindowsNativeTorchAsync(
                venvRunner,
                installedPackage,
                profile,
                progress,
                onConsoleOutput,
                cancellationToken
            )
            .ConfigureAwait(false);

        progress?.Report(new ProgressReport(1f, "Install complete", isIndeterminate: false));
    }

    internal override ForgeDependencies PrepareDependencies(
        string installLocation,
        InstallPackageOptions options
    ) => ForgeDependencies.PrepareReforge(installLocation, options.PythonOptions.PythonVersion);

    protected override string GetTorchVersionSpec(TorchIndex torchIndex, bool isLegacyNvidia) =>
        torchIndex == TorchIndex.Cuda
            ? isLegacyNvidia
                ? "==2.14.1"
                : "==2.15.0"
            : base.GetTorchVersionSpec(torchIndex, isLegacyNvidia);

    protected override string GetTorchvisionVersionSpec(TorchIndex torchIndex, bool isLegacyNvidia) =>
        torchIndex == TorchIndex.Cuda
            ? isLegacyNvidia
                ? "==0.29.1"
                : "==0.29.2"
            : base.GetTorchvisionVersionSpec(torchIndex, isLegacyNvidia);

    protected override string GetCudaIndex(bool isLegacyNvidia) => isLegacyNvidia ? "cu126" : "cu134";

    protected override ImmutableDictionary<string, string> GetEnvVars(
        ImmutableDictionary<string, string> env,
        InstalledPackage installedPackage
    )
    {
        var selectedTorchIndex = installedPackage.PreferredTorchIndex ?? GetRecommendedTorchVersion();

        env = base.GetEnvVars(env, installedPackage);
        env = env.SetItem("STABLE_DIFFUSION_REPO", StableDiffusionRepoOverride);

        if (Compat.IsMacOS)
        {
            env = env.SetItem("PYTORCH_ENABLE_MPS_FALLBACK", "1");
        }

        if (!rocmPackageHelper.ShouldApplyWindowsLaunchEnvironment(selectedTorchIndex))
        {
            return env;
        }

        return env.SetItems(rocmPackageHelper.BuildLaunchEnvironment(ReforgeWindowsRocmProfile.Default));
    }

    protected override IReadOnlyList<string> GetLaunchNoticeLines(InstalledPackage installedPackage)
    {
        var selectedTorchIndex = installedPackage.PreferredTorchIndex ?? GetRecommendedTorchVersion();
        return rocmPackageHelper.GetWindowsLaunchNoticeLines(selectedTorchIndex);
    }
}
