using System.Text.RegularExpressions;
using Injectio.Attributes;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Cache;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models.Progress;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Processes;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Core.Models.Packages;

[RegisterSingleton<BasePackage, Fizgig>(Duplicate = DuplicateStrategy.Append)]
public partial class Fizgig(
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
    public override string Name => "Fizgig";
    public override string DisplayName { get; set; } = "Fizgig";
    public override string Author => "shootthesound";

    public override string Blurb =>
        "LoRA trainer and workbench for image, video and music models, with tools to profile, edit and extract LoRAs";

    // Shown in the install browser before the user commits to installing.
    public override string Disclaimer =>
        Compat.IsWindows
            ? "Visual Studio Build Tools for C++ Desktop Development will be installed system-wide if not already present (may require admin privileges). "
                + "They are shared with other software and remain installed after Fizgig is uninstalled."
            : string.Empty;

    public override string LicenseType => "Apache-2.0";
    public override string LicenseUrl => "https://github.com/shootthesound/Fizgig/blob/master/LICENSE";

    // Keep this aligned with Fizgig's shipped Windows launcher, which starts fizgig.py.
    // lora_trainer_gui.py is no longer the launch entry point in the current upstream tree.
    public override string LaunchCommand => "fizgig.py";

    public override Uri PreviewImageUri =>
        new("https://github.com/shootthesound/Fizgig/blob/master/src/fizgig/web/static/icon.png?raw=true");

    public override string MainBranch => "master";
    public override PackageType PackageType => PackageType.SdTraining;
    public override PackageDifficulty InstallerSortOrder => PackageDifficulty.Advanced;
    public override bool OfferInOneClickInstaller => false;
    public override bool IsCompatible => HardwareHelper.HasNvidiaGpu() || HasRocmSupport();
    public override IEnumerable<TorchIndex> AvailableTorchIndices => [TorchIndex.Cuda, TorchIndex.Rocm];

    private bool HasRocmSupport() => rocmPackageHelper.GetCompatibility().IsCompatible;

    protected override IRocmPackageHelper? RocmPackageHelper => rocmPackageHelper;

    protected override RocmPackageProfile? GetRocmProfile(PyVersion pythonVersion) =>
        FizgigRocmProfile.Default;

    public override TorchIndex GetRecommendedTorchVersion()
    {
        var preferNvidia = SettingsManager.Settings.PreferredGpu?.IsNvidia ?? HardwareHelper.HasNvidiaGpu();
        if (preferNvidia)
        {
            return TorchIndex.Cuda;
        }

        return HasRocmSupport() ? TorchIndex.Rocm : base.GetRecommendedTorchVersion();
    }

    public override PyVersion RecommendedPythonVersion => Python.PyInstallationManager.Python_3_12_10;

    // Tkinter for the GUI itself; VcBuildTools for triton / torch.compile's inductor backend,
    // which the Compile Blocks speedup needs on Windows.
    public override IEnumerable<PackagePrerequisite> Prerequisites =>
        base.Prerequisites.Concat([PackagePrerequisite.Tkinter, PackagePrerequisite.VcBuildTools]);

    public override List<LaunchOptionDefinition> LaunchOptions => [LaunchOptionDefinition.Extras];

    // Trained LoRAs, not images.
    public override string OutputFolderName => string.Empty;
    public override Dictionary<SharedOutputType, IReadOnlyList<string>>? SharedOutputFolders => null;

    /// <remarks>
    /// None only, like the other trainers. output_loras also receives sample images and multi-GB
    /// resume-state folders, so linking it into the shared Lora folder would leak those into other
    /// packages. Users who want trained LoRAs there can point Fizgig's Output Directory at it.
    /// models/ can't be shared either: Fizgig flattens every weight it downloads into that one
    /// directory, which doesn't map onto the per-type shared folders.
    /// </remarks>
    public override SharedFolderMethod RecommendedSharedFolderMethod => SharedFolderMethod.None;

    public override IEnumerable<SharedFolderMethod> AvailableSharedFolderMethods => [SharedFolderMethod.None];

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

        // hqq ships as an sdist whose setup.py kicks off a CUDA kernel build during egg_info
        // unless DISABLE_CUDA is set. Fizgig only uses its pure-PyTorch path, and its own
        // requirements.txt warns never to install that line without this.
        venvRunner.UpdateEnvironmentVariables(env => env.SetItem("DISABLE_CUDA", "1"));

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

            // Torch installs first so the filtered requirements below cannot resolve a CUDA build.
            await TryInstallRocmTorchAsync(
                    venvRunner,
                    options,
                    installedPackage,
                    progress,
                    onConsoleOutput,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var rocmConfig = await rocmPackageHelper
                .BuildRocmInstallConfigAsync(
                    venvRunner,
                    RequireRocmProfile(options.PythonOptions.PythonVersion ?? RecommendedPythonVersion),
                    cancellationToken
                )
                .ConfigureAwait(false);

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
            return;
        }

        // Mirrors upstream's uv_install_deps.py: torch goes in first from the CUDA index, then
        // the rest of requirements.txt without that index. The torch pins stay in the second
        // step so nothing can swap the CUDA build for a PyPI one.
        var (extraIndexUrl, torchSpecs) = await ParseRequirementsAsync(
                Path.Combine(installLocation, "requirements.txt"),
                cancellationToken
            )
            .ConfigureAwait(false);

        var config = new PipInstallConfig
        {
            RequirementsFilePaths = ["requirements.txt"],
            RequirementsExcludePattern = "--extra-index-url.*",
            PrePipInstallArgs =
                extraIndexUrl is not null && torchSpecs.Count > 0
                    ? [.. torchSpecs, "--extra-index-url", extraIndexUrl]
                    : [],
            SkipTorchInstall = true,
            // pywebview finds no window engine inside the venv on Linux, since a distro's GTK bindings
            // aren't visible there. Mirrors install_linux_window in upstream's install_fizgig.py.
            PostInstallPipArgs = Compat.IsLinux ? ["pywebview[qt]>=5,<7"] : [],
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
    }

    private static readonly string[] TorchEcosystem = ["torch", "torchvision", "torchaudio"];

    /// <summary>
    /// Port of _parse_requirements in upstream's uv_install_deps.py: returns the single
    /// --extra-index-url and the torch-ecosystem requirement lines.
    /// </summary>
    private static async Task<(string? ExtraIndexUrl, List<string> TorchSpecs)> ParseRequirementsAsync(
        string requirementsPath,
        CancellationToken cancellationToken
    )
    {
        string? extraIndexUrl = null;
        var torchSpecs = new List<string>();

        var lines = await File.ReadAllLinesAsync(requirementsPath, cancellationToken).ConfigureAwait(false);
        foreach (var raw in lines)
        {
            var code = raw.Split('#', 2)[0].Trim();
            if (code.StartsWith("--extra-index-url", StringComparison.Ordinal))
            {
                if (extraIndexUrl is not null)
                {
                    throw new InvalidOperationException(
                        "Fizgig's requirements.txt declares more than one --extra-index-url"
                    );
                }

                var parts = code.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2)
                {
                    extraIndexUrl = parts[1];
                }
                continue;
            }

            if (code.Length > 0)
            {
                var pkg = RequirementNameEndRegex().Split(code, 2)[0];
                if (TorchEcosystem.Contains(pkg))
                {
                    torchSpecs.Add(code);
                }
            }
        }

        return (extraIndexUrl, torchSpecs);
    }

    [GeneratedRegex(@"[=<>!~\s\[;]")]
    private static partial Regex RequirementNameEndRegex();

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

        // Fizgig opens the web UI in its own app window, so there is no local URL to wait for and
        // startup is complete as soon as the process is up.
        VenvRunner.RunDetached(
            [Path.Combine(installLocation, options.Command ?? LaunchCommand), .. options.Arguments],
            onConsoleOutput,
            OnExit
        );
    }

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
