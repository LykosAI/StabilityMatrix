using System.Text.RegularExpressions;
using Injectio.Attributes;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Cache;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Progress;
using StabilityMatrix.Core.Processes;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Core.Models.Packages;

[RegisterSingleton<BasePackage, NyxDiffusion>(Duplicate = DuplicateStrategy.Append)]
public partial class NyxDiffusion(
    IGithubApiCache githubApi,
    ISettingsManager settingsManager,
    IDownloadService downloadService,
    IPrerequisiteHelper prerequisiteHelper,
    IPyInstallationManager pyInstallationManager,
    IPipWheelService pipWheelService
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
    public override string Name => "nyxdiffusion";
    public override string DisplayName { get; set; } = "NyxDiffusion";
    public override string Author => "KazeKaze93";

    public override string Blurb =>
        "Make cheap drafts, pick the best and finish only those. Pictures, video, sound and 3D on ComfyUI's core, without a node graph";

    public override string LicenseType => "AGPL-3.0";
    public override string LicenseUrl => "https://github.com/KazeKaze93/nyxdiffusion/blob/main/LICENSE";

    public override string Disclaimer =>
        "Pictures and settings are kept in the NyxDiffusion folder of your Data Directory, and stay there when the package is uninstalled.";

    // Fetches the release's prebuilt server if it is missing, then starts it with the Python engine.
    public override string LaunchCommand => "launch.py";

    public override Uri PreviewImageUri =>
        new("https://raw.githubusercontent.com/KazeKaze93/nyxdiffusion/main/docs/images/pick.jpg");

    public override string MainBranch => "main";

    // The server and the page are built for releases only, so a branch has nothing to run.
    public override bool ShouldIgnoreBranches => true;
    public override PackageVersionType AvailableVersionTypes => PackageVersionType.GithubRelease;

    public override PackageDifficulty InstallerSortOrder => PackageDifficulty.Simple;
    public override bool OfferInOneClickInstaller => false;

    // Upstream's locked requirements are for 3.12.
    public override PyVersion RecommendedPythonVersion => Python.PyInstallationManager.Python_3_12_10;
    public override PyVersion? MinimumPythonVersion => Python.PyInstallationManager.Python_3_12_10;

    public override IEnumerable<TorchIndex> AvailableTorchIndices => [TorchIndex.Cpu, TorchIndex.Cuda];

    // The library is outside the package folder, see DataDirectory.
    public override string OutputFolderName => string.Empty;
    public override Dictionary<SharedOutputType, IReadOnlyList<string>>? SharedOutputFolders => null;

    /// <remarks>
    /// Configuration, because upstream reads Stability Matrix's model layout itself: it only has to
    /// be told the folder, which RunPackage does. There is no config file to write and no links.
    /// </remarks>
    public override SharedFolderMethod RecommendedSharedFolderMethod => SharedFolderMethod.Configuration;

    public override IEnumerable<SharedFolderMethod> AvailableSharedFolderMethods =>
        [SharedFolderMethod.Configuration, SharedFolderMethod.None];

    public override SharedFolderLayout? SharedFolderLayout => null;

    /// <summary>
    /// The library: a database next to the pictures it lists. Not in the package folder, which an
    /// uninstall deletes, and not in Images, where the Outputs page can move files away from it.
    /// </summary>
    private DirectoryPath DataDirectory => new(SettingsManager.LibraryDir, "NyxDiffusion");

    public override List<LaunchOptionDefinition> LaunchOptions =>
        [
            new()
            {
                Name = "Port",
                Type = LaunchOptionType.String,
                Description = "The page keeps its layout for each address, so a new port starts afresh",
                DefaultValue = "8290",
                Options = ["--port"],
            },
            new()
            {
                Name = "VRAM",
                Type = LaunchOptionType.Bool,
                Description = "Managed automatically when none is set",
                Options = ["--highvram", "--lowvram", "--novram"],
            },
            new()
            {
                Name = "Reserve VRAM",
                Type = LaunchOptionType.String,
                Description = "GB of VRAM to leave for the system and other programs",
                Options = ["--reserve-vram"],
            },
            new()
            {
                Name = "Use CPU",
                Type = LaunchOptionType.Bool,
                InitialValue = GetRecommendedTorchVersion() == TorchIndex.Cpu,
                Options = ["--cpu"],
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

        // Torch is in upstream's lock too, with its hash, so everything goes in as one step.
        progress?.Report(new ProgressReport(-1f, "Installing requirements...", isIndeterminate: true));
        var torchIndex = options.PythonOptions.TorchIndex ?? GetRecommendedTorchVersion();
        await venvRunner
            .PipInstall(["-r", RequirementsLock(torchIndex, Compat.IsLinux)], onConsoleOutput)
            .ConfigureAwait(false);

        progress?.Report(new ProgressReport(-1f, "Downloading the server...", isIndeterminate: true));
        await venvRunner.CustomInstall([LaunchCommand, "--fetch"], onConsoleOutput).ConfigureAwait(false);

        progress?.Report(new ProgressReport(1, "Install complete", isIndeterminate: false));
    }

    internal static string RequirementsLock(TorchIndex torchIndex, bool isLinux)
    {
        var cpu = torchIndex == TorchIndex.Cuda ? string.Empty : "-cpu";
        var linux = isLinux ? "-linux" : string.Empty;
        return $"app/python/python{cpu}{linux}.lock";
    }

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

        if (await WarnIfNvidiaDriverBelowCu130MinimumAsync(VenvRunner, onConsoleOutput).ConfigureAwait(false))
        {
            return;
        }

        var sharedFolderMethod = installedPackage.PreferredSharedFolderMethod
            ?? RecommendedSharedFolderMethod;
        string[] models =
            sharedFolderMethod == SharedFolderMethod.Configuration
                ? ["--models-root", SettingsManager.ModelsDirectory]
                : [];

        // Set before the user's own arguments, so those win.
        VenvRunner.RunDetached(
            [
                Path.Combine(installLocation, options.Command ?? LaunchCommand),
                "--data",
                DataDirectory.FullPath,
                .. models,
                .. options.Arguments,
            ],
            HandleConsoleOutput,
            OnExit
        );

        return;

        void HandleConsoleOutput(ProcessOutput s)
        {
            onConsoleOutput?.Invoke(s);

            if (ReadyUrl(s.Text) is not { } url)
                return;

            WebUrl = url;
            OnStartupComplete(WebUrl);
        }
    }

    /// <summary>
    /// The page's address from launch.py's own line, printed once both the server and the engine
    /// answer. Their logs name other addresses before that.
    /// </summary>
    internal static string? ReadyUrl(string line)
    {
        var match = ReadyRegex().Match(line);
        return match.Success ? match.Groups["url"].Value : null;
    }

    [GeneratedRegex(@"^NyxDiffusion is ready: (?<url>http://127\.0\.0\.1:\d+)")]
    private static partial Regex ReadyRegex();
}
