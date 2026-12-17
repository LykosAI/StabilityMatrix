using System.Diagnostics;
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

[RegisterSingleton<BasePackage, OneTrainer>(Duplicate = DuplicateStrategy.Append)]
public class OneTrainer(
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
    public override string Name => "OneTrainer";
    public override string DisplayName { get; set; } = "OneTrainer";
    public override string Author => "Nerogar";
    public override string Blurb =>
        "OneTrainer is a one-stop solution for all your stable diffusion training needs";
    public override string LicenseType => "AGPL-3.0";
    public override string LicenseUrl => "https://github.com/Nerogar/OneTrainer/blob/master/LICENSE.txt";
    public override string LaunchCommand => "scripts/train_ui.py";

    public override Uri PreviewImageUri =>
        new("https://github.com/Nerogar/OneTrainer/blob/master/resources/icons/icon.png?raw=true");

    public override string OutputFolderName => string.Empty;
    public override SharedFolderMethod RecommendedSharedFolderMethod => SharedFolderMethod.None;
    public override IEnumerable<TorchIndex> AvailableTorchIndices => [TorchIndex.Cuda, TorchIndex.Rocm];
    public override PackageType PackageType => PackageType.SdTraining;
    public override IEnumerable<SharedFolderMethod> AvailableSharedFolderMethods =>
        new[] { SharedFolderMethod.None };
    public override PackageDifficulty InstallerSortOrder => PackageDifficulty.Nightmare;
    public override bool OfferInOneClickInstaller => false;
    public override bool ShouldIgnoreReleases => true;

    public override PyVersion RecommendedPythonVersion => Python.PyInstallationManager.Python_3_12_10;

    protected override IRocmPackageHelper? RocmPackageHelper => rocmPackageHelper;

    protected override RocmPackageProfile? GetRocmProfile(PyVersion pythonVersion) =>
        OneTrainerRocmProfile.Default;

    public override TorchIndex GetRecommendedTorchVersion()
    {
        if (Compat.IsWindows && rocmPackageHelper.GetCompatibility().IsCompatible)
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
        progress?.Report(new ProgressReport(-1f, "Setting up venv", isIndeterminate: true));
        await using var venvRunner = await SetupVenvPure(
                installLocation,
                pythonVersion: options.PythonOptions.PythonVersion
            )
            .ConfigureAwait(false);

        var torchVersion = options.PythonOptions.TorchIndex ?? GetRecommendedTorchVersion();

        // ROCm installs stay with the helper, which installs the per-architecture torch trio.
        var isRocmInstall =
            torchVersion == TorchIndex.Rocm && rocmPackageHelper.GetCompatibility().IsCompatible;
        PipInstallConfig? rocmConfig = null;

        if (isRocmInstall)
        {
            await TryInstallRocmTorchAsync(
                    venvRunner,
                    options,
                    installedPackage,
                    progress,
                    onConsoleOutput,
                    cancellationToken
                )
                .ConfigureAwait(false);

            rocmConfig = await BuildRocmInstallConfigAsync(
                    venvRunner,
                    options.PythonOptions.PythonVersion ?? RecommendedPythonVersion,
                    cancellationToken
                )
                .ConfigureAwait(false);

            progress?.Report(new ProgressReport(-1f, "Installing requirements", isIndeterminate: true));

            // This file supplies the shared dependencies without any device packages.
            await StandardPipInstallProcessAsync(
                    venvRunner,
                    options,
                    installedPackage,
                    rocmConfig with
                    {
                        RequirementsFilePaths = ["requirements-default.txt"],
                    },
                    onConsoleOutput,
                    progress,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            progress?.Report(new ProgressReport(-1f, "Installing requirements", isIndeterminate: true));

            var requirementsFileName = torchVersion switch
            {
                TorchIndex.Cuda => "requirements-cuda.txt",
                TorchIndex.Rocm => "requirements-rocm.txt",
                _ => "requirements-default.txt",
            };

            await venvRunner.PipInstall(["-r", requirementsFileName], onConsoleOutput).ConfigureAwait(false);
        }

        // Shared requirements-global.txt (both paths)
        var requirementsGlobal = new FilePath(installLocation, "requirements-global.txt");
        var pipArgs = rocmConfig is null
            ? new PipInstallArgs()
            : new PipInstallArgs([.. rocmConfig.ExtraPipArgs]);
        pipArgs = pipArgs.WithParsedFromRequirementsTxt(
            (await requirementsGlobal.ReadAllTextAsync(cancellationToken).ConfigureAwait(false)).Replace(
                "-e ",
                ""
            ),
            "scipy==1.15.1; sys_platform != 'win32'"
        );

        if (installedPackage.PipOverrides != null)
        {
            pipArgs = pipArgs.WithUserOverrides(installedPackage.PipOverrides);
        }

        await venvRunner.PipInstall(pipArgs, onConsoleOutput).ConfigureAwait(false);

        if (torchVersion == TorchIndex.Rocm)
        {
            progress?.Report(new ProgressReport(-1f, "Verifying ROCm torch...", isIndeterminate: true));

            try
            {
                await rocmPackageHelper
                    .VerifyInstalledRocmTorchAsync(
                        venvRunner,
                        DisplayName,
                        onConsoleOutput,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                // Reported, not thrown: a wheel pair that does not import is recoverable by hand, and aborting
                // would leave the package unregistered and unlaunchable.
                onConsoleOutput?.Invoke(ProcessOutput.FromStdErrLine(exception.Message));
            }
        }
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

    public override List<LaunchOptionDefinition> LaunchOptions => [LaunchOptionDefinition.Extras];
    public override Dictionary<SharedFolderType, IReadOnlyList<string>>? SharedFolders { get; }
    public override Dictionary<SharedOutputType, IReadOnlyList<string>>? SharedOutputFolders { get; }
    public override string MainBranch => "master";
}
