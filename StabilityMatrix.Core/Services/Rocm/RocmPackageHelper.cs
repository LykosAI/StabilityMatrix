using Injectio.Attributes;
using NLog;
using StabilityMatrix.Core.Exceptions;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Models.Progress;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Processes;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Core.Services.Rocm;

/// <summary>
/// Provides the shared ROCm helper surface area used by ROCm-capable packages.
/// </summary>
[RegisterSingleton<IRocmPackageHelper, RocmPackageHelper>]
public class RocmPackageHelper : IRocmPackageHelper
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private static readonly StringComparer EnvComparer = StringComparer.OrdinalIgnoreCase;

    private const string RocmSdkDevelPackageName = "rocm-sdk-devel";

    // The ROCm torch install only ever needs to move the torch trio. Bundling or upgrading anything
    // wider lets the resolver re-evaluate transitive dependencies against AMD's feed.
    private static readonly string[] RocmTorchPackageNames = ["torch", "torchvision", "torchaudio"];
    private static readonly string[] RocmTorchUpgradePackageArgs = BuildRepeatablePackageArgs(
        "--upgrade-package",
        RocmTorchPackageNames
    );
    private static readonly string[] RocmTorchReinstallPackageArgs = BuildRepeatablePackageArgs(
        "--reinstall-package",
        RocmTorchPackageNames
    );
    private static readonly string[] LaunchNoticeLines =
    [
        "Stability Matrix ROCm Notice: AMD ROCm support is experimental. Please report any issues to Stability Matrix first so it can be determined whether the issue is package-specific.",
        "Because this setup may not be officially supported by package developers, only contact upstream support for issues clearly caused by the package itself.",
    ];

    private readonly ISettingsManager settingsManager;

    // Hardware enumeration is expensive, so the resolved state is kept. It is also keyed on the preferred
    // GPU, because that preference is one of its inputs: the picker in Settings changes it mid-session, and
    // an install started afterwards has to use the newly chosen card rather than the one resolved at launch.
    private readonly object machineStateLock = new();
    private RocmMachineState? cachedMachineState;
    private string? cachedMachineStatePreference;

    public RocmPackageHelper(ISettingsManager settingsManager)
    {
        this.settingsManager = settingsManager;
    }

    /// <summary>
    /// The machine state for the current preferred GPU, re-resolved whenever that preference changes.
    /// </summary>
    private RocmMachineState MachineState
    {
        get
        {
            // Index as well as name: two adapters can carry the same name, and switching between them is a
            // real change of input even though the name alone would look identical.
            var preference = settingsManager.Settings.PreferredGpu is { } preferredGpu
                ? $"{preferredGpu.Index}:{preferredGpu.Name}"
                : null;

            lock (machineStateLock)
            {
                if (cachedMachineState is null || cachedMachineStatePreference != preference)
                {
                    cachedMachineState = ResolveMachineState();
                    cachedMachineStatePreference = preference;
                }

                return cachedMachineState;
            }
        }
    }

    /// <summary>
    /// Evaluates the current machine state and returns the resolved ROCm compatibility result.
    /// </summary>
    public RocmCompatibilityResult GetCompatibility()
    {
        return BuildCompatibilityResult();
    }

    /// <summary>
    /// Resolves launch-time ROCm runtime details from the current machine state.
    /// This is used to build helper-managed environment variables for package launch.
    /// </summary>
    private RocmRuntimeContext ResolveRuntimeContext()
    {
        var state = MachineState;
        if (!state.IsCompatible)
        {
            return new RocmRuntimeContext
            {
                IsSupported = false,
                FailureReason = state.FailureReason,
                SelectedGpu = state.SelectedGpu,
                RuntimeGfxArch = state.RuntimeGfxArch,
            };
        }

        return new RocmRuntimeContext
        {
            IsSupported = true,
            SelectedGpu = state.SelectedGpu,
            RuntimeGfxArch = state.RuntimeGfxArch,
            AmdDeviceCount = state.AmdDeviceCount,
            DeviceIndex = state.DeviceIndex,
        };
    }

    /// <summary>
    /// Builds the final launch environment for a ROCm-capable package by combining helper defaults,
    /// package-specific environment values, and optional user overrides.
    /// </summary>
    public IReadOnlyDictionary<string, string> BuildLaunchEnvironment(RocmPackageProfile profile)
    {
        var runtimeContext = ResolveRuntimeContext();

        if (!runtimeContext.IsSupported)
            return new Dictionary<string, string>();

        var helperEnvironment = BuildHelperLaunchEnvironment(runtimeContext, profile);
        var packageEnvironment = profile.ExtraEnvironmentFactory?.Invoke(runtimeContext)
            ?? new Dictionary<string, string>();

        var mergedEnvironment = MergeLaunchEnvironment(
            helperEnvironment,
            packageEnvironment,
            profile.EnvironmentOptions
        );

        return mergedEnvironment;
    }

    private IReadOnlyList<string> GetLaunchNoticeLines()
    {
        return LaunchNoticeLines;
    }

    /// <inheritdoc />
    public bool ShouldApplyLaunchEnvironment(TorchIndex selectedTorchIndex)
    {
        if (selectedTorchIndex != TorchIndex.Rocm)
            return false;
        return GetCompatibility().IsCompatible;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetLaunchNoticeLines(TorchIndex selectedTorchIndex)
    {
        return ShouldApplyLaunchEnvironment(selectedTorchIndex) ? GetLaunchNoticeLines() : [];
    }

    /// <summary>
    /// Ensures <c>rocm-sdk-devel</c> is installed from the resolved ROCm index, on the same ROCm line as
    /// the installed torch build. Nightly builds match on their build date token, stable builds on the
    /// ROCm version in torch's local label, and only when neither matches is the newest build used.
    /// </summary>
    public async Task EnsureRocmSdkDevelAsync(
        IPyVenvRunner venvRunner,
        IProgress<ProgressReport>? progress = null,
        Action<ProcessOutput>? onConsoleOutput = null,
        CancellationToken cancellationToken = default,
        RocmInstallTarget? target = null
    )
    {
        var installTarget = target ?? RocmSupport.ResolveTarget(MachineState.RuntimeGfxArch);

        if (!installTarget.SupportsSdkDevel)
        {
            Logger.Info(
                "The {IndexKind} index does not publish {Package}; skipping the SDK devel step.",
                installTarget.IndexKind,
                RocmSdkDevelPackageName
            );
            return;
        }

        var indexUrl = installTarget.IndexUrl;

        var torchInfo = await venvRunner.PipShow("torch").ConfigureAwait(false);
        if (torchInfo is null)
        {
            throw new InvalidOperationException(
                "torch is not installed in this environment. Install the ROCm torch build first."
            );
        }

        if (!IsUsableRocmTorchBuild(torchInfo.Version, null))
        {
            throw new InvalidOperationException(
                $"Installed torch is not a usable ROCm build (detected version: {torchInfo.Version})."
            );
        }

        var nightlyBuildDateToken = TryGetNightlyBuildDateToken(torchInfo.Version);
        var rocmVersion = TryGetRocmVersionLabel(torchInfo.Version);
        var installedRocmSdkDevel = await venvRunner.PipShow(RocmSdkDevelPackageName).ConfigureAwait(false);

        // Already on the right line: a nightly build with the matching date token, or a stable build
        // matching the ROCm version the torch wheel was compiled against.
        if (
            (
                !string.IsNullOrWhiteSpace(nightlyBuildDateToken)
                && HasNightlyBuildDateToken(installedRocmSdkDevel?.Version, nightlyBuildDateToken)
            ) || IsRocmSdkDevelMatch(installedRocmSdkDevel?.Version, rocmVersion)
        )
        {
            return;
        }

        var indexResult = await venvRunner
            .PipIndex(
                RocmSdkDevelPackageName,
                indexUrl,
                includePrerelease: installTarget.IndexKind == RocmIndexKind.AmdNightly
            )
            .ConfigureAwait(false);

        var selection = SelectSdkDevelVersion(
            indexResult?.AvailableVersions,
            rocmVersion,
            nightlyBuildDateToken
        );

        if (selection is not { } chosen)
        {
            throw new InvalidOperationException(
                $"No {RocmSdkDevelPackageName} builds were found on the ROCm index."
            );
        }

        var versionToInstall = chosen.Version;
        var matchingVersion = chosen.IsExactMatch ? versionToInstall : null;

        if (!string.IsNullOrWhiteSpace(matchingVersion))
        {
            progress?.Report(
                new ProgressReport(
                    -1f,
                    $"Installing {RocmSdkDevelPackageName} {matchingVersion} for ROCm...",
                    isIndeterminate: true
                )
            );
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(rocmVersion))
            {
                Logger.Warn(
                    "No {Package} build matches the ROCm {RocmVersion} line of the installed torch "
                        + "({TorchVersion}); installing {Version} instead. Builds against the development "
                        + "SDK may then not load in this environment.",
                    RocmSdkDevelPackageName,
                    rocmVersion,
                    torchInfo.Version,
                    versionToInstall
                );
            }

            progress?.Report(
                new ProgressReport(
                    -1f,
                    $"Falling back to latest available {RocmSdkDevelPackageName} build {versionToInstall} for ROCm...",
                    isIndeterminate: true
                )
            );
        }

        await venvRunner
            .PipInstall(
                new PipInstallArgs()
                    .AddArg("--upgrade")
                    .AddKeyedArgs("--index-url", ["--index-url", indexUrl])
                    .AddArg($"{RocmSdkDevelPackageName}=={versionToInstall}"),
                onConsoleOutput
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the standard pip install config for helper-managed ROCm package installs.
    /// </summary>
    public async Task<PipInstallConfig> BuildRocmInstallConfigAsync(
        IPyVenvRunner venvRunner,
        RocmPackageProfile profile,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var target = RocmSupport.ResolveTarget(MachineState.RuntimeGfxArch, profile.Index);
        List<(string Name, string Version)> installed = [];

        foreach (var packageName in RocmTorchPackageNames)
        {
            var info = await venvRunner.PipShow(packageName).ConfigureAwait(false);
            if (info is not null)
            {
                installed.Add((packageName, info.Version));
            }
        }

        var installedNames = installed
            .Select(entry => entry.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingNames = new[] { "torch", "torchvision" }
            .Where(name => !installedNames.Contains(name))
            .ToList();

        if (missingNames.Count > 0)
        {
            throw new InvalidOperationException(
                $"ROCm setup could not be completed because {string.Join(", ", missingNames)} was not found after installation. "
                    + "Retry the package install, and attach the console output to a bug report if this repeats."
            );
        }

        return BuildRocmConstrainedInstallConfig(profile, target.IndexUrl, installed);
    }

    /// <summary>
    /// Pins the already-installed torch trio into the profile's install config and always adds the ROCm
    /// index as an extra index. The pins carry the local label, which a PyPI wheel of the same public
    /// version cannot satisfy, so a requirement that depends on torch resolves to the ROCm build instead of
    /// pulling the CUDA build and its nvidia-* stack.
    /// </summary>
    internal static PipInstallConfig BuildRocmConstrainedInstallConfig(
        RocmPackageProfile profile,
        string indexUrl,
        IReadOnlyList<(string Name, string Version)> installedTorchPackages
    )
    {
        var extraArgs = profile.InstallConfig.ExtraPipArgs.ToList();
        extraArgs.Add("--extra-index-url");
        extraArgs.Add(indexUrl);
        extraArgs.AddRange(installedTorchPackages.Select(entry => $"{entry.Name}=={entry.Version}"));

        return profile.InstallConfig with
        {
            SkipTorchInstall = true,
            ExtraPipArgs = extraArgs,
        };
    }

    /// <summary>
    /// Installs the ROCm torch wheel set from the resolved index and verifies that the resulting torch
    /// installation reports usable ROCm metadata.
    /// </summary>
    public async Task InstallRocmTorchAsync(
        IPyVenvRunner venvRunner,
        InstalledPackage installedPackage,
        RocmPackageProfile profile,
        IProgress<ProgressReport>? progress = null,
        Action<ProcessOutput>? onConsoleOutput = null,
        CancellationToken cancellationToken = default
    )
    {
        var state = MachineState;
        if (!state.IsCompatible)
        {
            throw new InvalidOperationException(
                state.FailureReason ?? "ROCm installation is not supported for the current machine."
            );
        }

        var target = RocmSupport.ResolveTarget(state.RuntimeGfxArch, profile.Index);

        var installConfig = profile.InstallConfig;
        var indexUrl = target.IndexUrl;
        var usesNightlyIndex = target.IndexKind == RocmIndexKind.AmdNightly;

        // A fresh venv has no pip, and version discovery shells out to it.
        await venvRunner.PipInstall("--upgrade pip wheel", onConsoleOutput).ConfigureAwait(false);

        // AMD's feeds select device code through a per-architecture extra; the upstream PyTorch feeds
        // either ship one multi-architecture wheel (e.g: 7.2) or explicitly force-install all device
        // extras (e.g. 7.14), so an index without device extras is still installable.
        if (target.SupportsDeviceExtras && target.DeviceExtra is { } deviceExtra)
        {
            await EnsureDevicePackageAvailableAsync(
                    venvRunner,
                    target,
                    deviceExtra,
                    state.RuntimeGfxArch,
                    onConsoleOutput,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // Pair torch with a torchvision on the same ROCm runtime, then verify the pair actually runs: the
        // declared requirements do not express the runtime and are not always present.
        progress?.Report(new ProgressReport(-1f, "Resolving ROCm torch...", isIndeterminate: true));

        var torchCandidates = await ResolveTorchInstallCandidatesAsync(
                venvRunner,
                indexUrl,
                target.DeviceExtra,
                usesNightlyIndex,
                profile.TorchPin,
                onConsoleOutput,
                cancellationToken
            )
            .ConfigureAwait(false);

        progress?.Report(new ProgressReport(-1f, "Installing ROCm torch...", isIndeterminate: true));

        await InstallFirstWorkingTorchAsync(
                venvRunner,
                installedPackage,
                installConfig,
                indexUrl,
                torchCandidates,
                onConsoleOutput,
                cancellationToken
            )
            .ConfigureAwait(false);

        // A development SDK that is already present has to follow the torch build it sits beside, or the
        // headers and libraries come from a different ROCm line than the runtime loading them.
        if (await venvRunner.PipShow(RocmSdkDevelPackageName).ConfigureAwait(false) is not null)
        {
            await EnsureRocmSdkDevelAsync(venvRunner, progress, onConsoleOutput, cancellationToken, target)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Applies the profile's upgrade/reinstall flags and any user pip overrides to a ROCm torch install command.
    /// Scope is deliberately limited to the torch trio. A blanket <c>--upgrade</c> lets the resolver move
    /// transitive dependencies against AMD's feed, numpy foremost, where the only build may be
    /// numpy 2.5.2 (cp312+). A blanket <c>--force-reinstall</c> reinstalls the whole graph for the same reason.
    /// Packages that must follow the torch build, amd-torch-device-gfx* and triton, are exact-pinned by the
    /// wheel metadata, so they are still replaced to satisfy the resolved pin.
    /// </summary>
    internal static PipInstallArgs ApplyRocmTorchInstallOptions(
        PipInstallArgs args,
        PipInstallConfig installConfig,
        IEnumerable<PipPackageSpecifierOverride>? pipOverrides
    )
    {
        if (installConfig.UpgradePackages)
        {
            args = args.AddKeyedArgs("--upgrade-package", RocmTorchUpgradePackageArgs);
        }

        if (installConfig.ForceReinstallTorch)
        {
            args = args.AddKeyedArgs("--reinstall-package", RocmTorchReinstallPackageArgs);
        }

        if (pipOverrides != null)
        {
            args = args.WithUserOverrides(pipOverrides.ToList());
        }

        return args;
    }

    /// <summary>
    /// Expands a repeatable flag so each package gets its own <c>flag value</c> pair.
    /// </summary>
    private static string[] BuildRepeatablePackageArgs(string flag, IEnumerable<string> packages) =>
        packages.SelectMany(package => new[] { flag, package }).ToArray();

    /// <summary>
    /// Requirement form for a torch package on the resolved index: a per-architecture extra on AMD's
    /// feeds, a plain requirement on the upstream PyTorch feeds, which ship one multi-architecture wheel
    /// or all supported device libraries.
    /// </summary>
    internal static string BuildTorchSpecifier(string packageName, string? deviceExtra) =>
        string.IsNullOrWhiteSpace(deviceExtra) ? packageName : $"{packageName}[{deviceExtra}]";

    internal static PipInstallArgs BuildRocmTorchArgs(
        string indexUrl,
        string torchSpecifier,
        string torchvisionSpecifier,
        string torchaudioSpecifier = "torchaudio"
    )
    {
        return new PipInstallArgs()
            .AddKeyedArgs("--index-url", ["--index-url", indexUrl])
            .AddArg(new Argument(key: "torch", value: torchSpecifier))
            .AddArg(new Argument(key: "torchvision", value: torchvisionSpecifier))
            .AddArg(new Argument(key: "torchaudio", value: torchaudioSpecifier));
    }

    /// <summary>
    /// Confirms the index publishes the device package for the resolved architecture before the install
    /// starts. An architecture this build does not know, such as a newly released GPU, is accepted by the
    /// compatibility gate, so this is where "AMD has not published device code for it yet" is caught, with a
    /// message instead of a pip resolution failure. A failed lookup never blocks an install that would
    /// otherwise work.
    /// </summary>
    private static async Task EnsureDevicePackageAvailableAsync(
        IPyVenvRunner venvRunner,
        RocmInstallTarget target,
        string deviceExtra,
        string? gfxArch,
        Action<ProcessOutput>? onConsoleOutput,
        CancellationToken cancellationToken
    )
    {
        var packageName = $"amd-torch-{deviceExtra}";

        PipIndexResult? index;
        try
        {
            index = await venvRunner
                .PipIndex(packageName, target.IndexUrl, includePrerelease: true)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.Warn(
                exception,
                "Could not check {Package} on the ROCm index; continuing with the install.",
                packageName
            );
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (index?.AvailableVersions is { Count: > 0 })
        {
            return;
        }

        onConsoleOutput?.Invoke(
            ProcessOutput.FromStdErrLine(
                $"ROCm: {packageName} is not published on the {target.IndexKind} index."
            )
        );

        throw new InvalidOperationException(
            $"AMD's index publishes no '{packageName}', so there is no device code for "
                + $"'{gfxArch ?? "this GPU"}' yet. ROCm cannot be installed for this GPU until AMD ships a "
                + "device package, or until the package's index override names one that does."
        );
    }

    internal static string BuildPreVegaFailureReason(IReadOnlyList<RocmDetectedDevice> preVegaDevices)
    {
        var described = string.Join(
            ", ",
            preVegaDevices.Select(device =>
                $"{RocmSupport.TryGetCanonicalArchitecture(device.GfxArch)} ({device.BoardName ?? "no board name"})"
            )
        );

        return $"Only pre-Vega AMD GPUs were detected: {described}. ROCm requires gfx900 or newer.";
    }

    /// <summary>
    /// Builds a compatibility result from the current machine state.
    /// </summary>
    private RocmCompatibilityResult BuildCompatibilityResult()
    {
        var state = MachineState;

        return new RocmCompatibilityResult
        {
            IsCompatible = state.IsCompatible,
            FailureReason = state.FailureReason,
            SelectedGpu = state.SelectedGpu,
            ResolvedGfxArch = state.RuntimeGfxArch,
        };
    }

    private RocmMachineState ResolveMachineState()
    {
        if (settingsManager.Settings.PreferredGpu is { } preferredGpu && !preferredGpu.IsAmd)
        {
            return new RocmMachineState
            {
                IsCompatible = false,
                FailureReason = !string.IsNullOrWhiteSpace(preferredGpu.Name)
                    ? $"Preferred GPU '{preferredGpu.Name}' is not an AMD GPU."
                    : "Preferred GPU is not an AMD GPU.",
            };
        }

        var amdGpus = GetAmdGpuCandidates().ToList();
        if (amdGpus.Count == 0)
        {
            return new RocmMachineState
            {
                IsCompatible = false,
                FailureReason = "No AMD GPU was detected for ROCm evaluation.",
            };
        }

        var supportedAmdGpus = amdGpus.Where(RocmSupport.IsSupportedGpu).ToList();

        // The driver answers on both platforms: KFD topology on Linux, OpenCL on Windows. Its answer can
        // name an architecture the adapter-name table has never heard of, which is the point of asking it.
        var driverDevices = RocmArchDetector.Devices;
        var supportedDriverDevices = GetRocmCapableDevices(driverDevices);

        var preVegaDevices = driverDevices
            .Where(device => RocmSupport.IsPreVegaArchitecture(device.GfxArch))
            .ToList();
        if (supportedDriverDevices.Count == 0 && preVegaDevices.Count > 0)
        {
            return new RocmMachineState
            {
                IsCompatible = false,
                FailureReason = BuildPreVegaFailureReason(preVegaDevices),
            };
        }

        // A weak integrated part is named and then refused outright. ROCm publishes builds for some of
        // these targets, but a Vega iGPU or a two-compute-unit RDNA2 part has too little compute
        // and memory to be practical, and if a discrete card were present it would already be in the
        // candidate list.
        var weakDevices = driverDevices
            .Where(device => RocmSupport.IsWeakIntegratedArchitecture(device.GfxArch))
            .ToList();
        if (supportedDriverDevices.Count == 0 && weakDevices.Count > 0)
        {
            var described = string.Join(
                ", ",
                weakDevices.Select(device =>
                    $"{RocmSupport.TryGetCanonicalArchitecture(device.GfxArch)} ({device.ComputeUnits} units, {device.BoardName ?? "no board name"})"
                )
            );

            return new RocmMachineState
            {
                IsCompatible = false,
                FailureReason =
                    $"Only an integrated GPU without practical ROCm support was detected: {described}. "
                    + "ROCm is not offered for this part; use the DirectML or ZLUDA package instead.",
            };
        }

        // Only fail when neither source produced a supported architecture.
        if (supportedAmdGpus.Count == 0 && supportedDriverDevices.Count == 0)
        {
            return new RocmMachineState
            {
                IsCompatible = false,
                FailureReason = "No AMD GPU with a supported ROCm architecture was detected.",
            };
        }

        var preferredAdapter = TryResolvePreferredAmdGpu(amdGpus, settingsManager.Settings.PreferredGpu);
        var driverDevice = ChooseDriverDevice(supportedDriverDevices, amdGpus, preferredAdapter);
        var detectedArch = driverDevice is null
            ? null
            : RocmSupport.TryGetCanonicalArchitecture(driverDevice.GfxArch);

        var selectedGpu = ResolveAdapterForDevice(amdGpus, supportedAmdGpus, preferredAdapter, driverDevice);

        var runtimeGfxArch = detectedArch
            ?? (
                selectedGpu is null
                    ? null
                    : RocmSupport.TryGetCanonicalArchitecture(selectedGpu.GetAmdGfxArch())
            )
            ?? GetSupportedFallbackGfxArch(supportedAmdGpus);

        var isCompatible = !string.IsNullOrWhiteSpace(runtimeGfxArch);

        if (isCompatible)
        {
            Logger.Info(
                "ROCm machine state: arch {GfxArch} from {Source}, adapter {Adapter}, {DeviceCount} AMD device(s) reported by the driver, {DetectedCount} supported.",
                runtimeGfxArch,
                driverDevice?.Source ?? "adapter name table",
                selectedGpu?.Name ?? "none",
                driverDevices.Count,
                supportedDriverDevices.Count
            );

            if (!RocmSupport.IsKnownArchitecture(runtimeGfxArch))
            {
                Logger.Info(
                    "ROCm: {GfxArch} is not an architecture this build knows; installation checks the index for its device package, and feature defaults follow the detected architecture lineage.",
                    runtimeGfxArch
                );
            }

            var architectures = supportedDriverDevices
                .Select(device => device.GfxArch)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (architectures.Count > 1)
            {
                Logger.Info(
                    "ROCm: several supported architectures are present ({Architectures}); only {Chosen} receives a device package.",
                    string.Join(", ", architectures),
                    runtimeGfxArch
                );
            }
        }

        return new RocmMachineState
        {
            IsCompatible = isCompatible,
            FailureReason = isCompatible
                ? null
                : "No supported AMD GFX architecture could be resolved for ROCm.",
            SelectedGpu = selectedGpu,
            RuntimeGfxArch = runtimeGfxArch,
            AmdDeviceCount = driverDevices.Count > 0 ? driverDevices.Count : amdGpus.Count,
            DeviceIndex = driverDevice?.DeviceIndex,
        };
    }

    /// <summary>
    /// Device the install should target: the preferred adapter by PCI address or board name, otherwise the
    /// device with the most video memory, then the most compute units, then the lowest index. Memory comes
    /// from the matching system adapter; devices without a match fall back to compute units.
    /// </summary>
    internal static RocmDetectedDevice? ChooseDriverDevice(
        IReadOnlyList<RocmDetectedDevice> devices,
        IReadOnlyList<GpuInfo> adapters,
        GpuInfo? preferredAdapter
    )
    {
        if (devices.Count == 0)
        {
            return null;
        }

        if (preferredAdapter is not null)
        {
            if (!string.IsNullOrWhiteSpace(preferredAdapter.PciAddress))
            {
                var addressMatches = devices
                    .Where(device =>
                        RocmSupport.PciAddressesMatch(device.PciAddress, preferredAdapter.PciAddress)
                    )
                    .ToList();

                if (addressMatches.Count == 1)
                {
                    return addressMatches[0];
                }
            }

            if (!string.IsNullOrWhiteSpace(preferredAdapter.Name))
            {
                var nameMatches = devices
                    .Where(device => RocmSupport.BoardNamesMatch(device.BoardName, preferredAdapter.Name))
                    .ToList();

                if (nameMatches.Count == 1)
                {
                    return nameMatches[0];
                }
            }
        }

        return devices
            .OrderByDescending(device => GetAdapterMemoryBytes(adapters, device))
            .ThenByDescending(device => device.ComputeUnits)
            .ThenBy(device => device.DeviceIndex)
            .First();
    }

    private static ulong GetAdapterMemoryBytes(IReadOnlyList<GpuInfo> adapters, RocmDetectedDevice device)
    {
        if (device.PciAddress is { } pciAddress)
        {
            var addressed = adapters.FirstOrDefault(gpu =>
                RocmSupport.PciAddressesMatch(gpu.PciAddress, pciAddress)
            );
            if (addressed is not null)
            {
                return addressed.MemoryBytes;
            }
        }

        if (device.BoardName is { } boardName)
        {
            return adapters
                .FirstOrDefault(gpu => RocmSupport.BoardNamesMatch(boardName, gpu.Name))
                ?.MemoryBytes
                ?? 0;
        }

        return 0;
    }

    /// <summary>
    /// Adapter belonging to the chosen device, for the state record: by PCI address, then board name,
    /// then the user's preference, then the first supported adapter.
    /// </summary>
    internal static GpuInfo? ResolveAdapterForDevice(
        IReadOnlyList<GpuInfo> amdGpus,
        IReadOnlyList<GpuInfo> supportedAmdGpus,
        GpuInfo? preferredAdapter,
        RocmDetectedDevice? device
    )
    {
        if (device?.PciAddress is { } pciAddress)
        {
            var addressed = amdGpus
                .Where(gpu => RocmSupport.PciAddressesMatch(gpu.PciAddress, pciAddress))
                .ToList();

            if (addressed.Count > 0)
            {
                if (preferredAdapter is not null && addressed.Contains(preferredAdapter))
                {
                    return preferredAdapter;
                }

                return addressed[0];
            }
        }

        if (device?.BoardName is { } boardName)
        {
            var named = amdGpus.Where(gpu => RocmSupport.BoardNamesMatch(boardName, gpu.Name)).ToList();

            // More than one adapter can carry the same board name, for instance when the same card appears
            // twice in the display class. Requiring exactly one match used to fall through to a positional
            // guess, which is how a device on gfx1201 ended up labelled with an unrelated APU.
            if (named.Count > 0)
            {
                if (preferredAdapter is not null && named.Contains(preferredAdapter))
                {
                    return preferredAdapter;
                }

                return named[0];
            }
        }

        if (preferredAdapter is not null)
        {
            return preferredAdapter;
        }

        // No positional fallback on purpose. RocmDetectedDevice.DeviceIndex is a position in the driver's
        // device list, and the adapter list is a different list in a different order, so indexing one with
        // the other only produces a confident wrong answer.

        return supportedAmdGpus.FirstOrDefault() ?? amdGpus.FirstOrDefault();
    }

    /// <summary>
    /// Driver devices worth installing ROCm for: well-formed gfx targets that are not weak integrated parts.
    /// Shared so the installer, the machine state and the hardware helpers all answer the same question.
    /// </summary>
    internal static List<RocmDetectedDevice> GetRocmCapableDevices(IEnumerable<RocmDetectedDevice> devices) =>
        devices
            .Where(device => RocmSupport.TryGetCanonicalArchitecture(device.GfxArch) is not null)
            .Where(device => !RocmSupport.IsPreVegaArchitecture(device.GfxArch))
            .Where(device => !RocmSupport.IsWeakIntegratedArchitecture(device.GfxArch))
            .ToList();

    /// <summary>
    /// Returns AMD GPUs from Stability Matrix's internal hardware model.
    /// This is the canonical GPU source for the ROCm helper and intentionally avoids package-local probing.
    /// </summary>
    private static IReadOnlyList<GpuInfo> GetAmdGpuCandidates()
    {
        return HardwareHelper.IterGpuInfo().Where(gpu => gpu.IsAmd).ToList();
    }

    /// <summary>
    /// Resolves the preferred AMD GPU when the configured preference is still present in the current hardware list.
    /// </summary>
    private static GpuInfo? TryResolvePreferredAmdGpu(
        IEnumerable<GpuInfo> availableGpus,
        GpuInfo? preferredGpu
    )
    {
        if (preferredGpu is null || !preferredGpu.IsAmd)
            return null;

        var preferredMatch = availableGpus.FirstOrDefault(gpu =>
            RocmSupport.PciAddressesMatch(gpu.PciAddress, preferredGpu.PciAddress)
        ) ?? availableGpus.FirstOrDefault(gpu => gpu.Equals(preferredGpu));
        if (preferredMatch is not null)
            return preferredMatch;

        if (!string.IsNullOrWhiteSpace(preferredGpu.Name))
        {
            Logger.Info(
                "Preferred GPU {PreferredGpuName} was ignored for ROCm detection because it is not present in current hardware enumeration.",
                preferredGpu.Name
            );
        }

        return null;
    }

    /// <summary>
    /// Resolves the first supported AMD GFX architecture from the current machine state when no preferred GPU applies.
    /// </summary>
    private static string? GetSupportedFallbackGfxArch(IEnumerable<GpuInfo> availableGpus)
    {
        return availableGpus
            .Where(RocmSupport.IsSupportedGpu)
            .Select(gpu => RocmSupport.TryGetCanonicalArchitecture(gpu.GetAmdGfxArch()))
            .FirstOrDefault(RocmSupport.IsSupportedArchitecture);
    }

    private const int TorchPinCount = 2;

    internal readonly record struct TorchInstallCandidate(
        string TorchSpecifier,
        string TorchvisionSpecifier,
        string TorchaudioSpecifier,
        bool AllowPrerelease
    );

    /// <summary>
    /// Builds the torch candidates, newest first, each pinned to a torchvision on the same ROCm runtime. A
    /// final unpinned candidate covers a runtime whose torch ships before its torchvision, and an index that
    /// will not answer the listing. A profile pin replaces that search with the exact upstream trio.
    /// </summary>
    private async Task<IReadOnlyList<TorchInstallCandidate>> ResolveTorchInstallCandidatesAsync(
        IPyVenvRunner venvRunner,
        string indexUrl,
        string? deviceExtra,
        bool usesNightlyIndex,
        RocmTorchPin? torchPin,
        Action<ProcessOutput>? onConsoleOutput,
        CancellationToken cancellationToken
    )
    {
        var torchSpecifierBase = BuildTorchSpecifier("torch", deviceExtra);
        var torchvisionSpecifierBase = BuildTorchSpecifier("torchvision", deviceExtra);
        var candidates = new List<TorchInstallCandidate>(TorchPinCount + 1);

        if (torchPin is { } pin)
        {
            candidates.Add(
                new TorchInstallCandidate(
                    $"{torchSpecifierBase}=={pin.Torch}",
                    $"{torchvisionSpecifierBase}=={pin.Torchvision}",
                    string.IsNullOrWhiteSpace(pin.Torchaudio)
                        ? "torchaudio"
                        : $"torchaudio=={pin.Torchaudio}",
                    AllowPrerelease: usesNightlyIndex
                )
            );
        }
        else
        {
            try
            {
                // torch: finals only on the stable channel, pre/dev builds on the nightly channel.
                var torchIndex = await venvRunner
                    .PipIndex("torch", indexUrl, includePrerelease: usesNightlyIndex)
                    .ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                // Nightly can pair on an alpha, so its listing has to include pre-releases.
                var torchvisionIndex = await venvRunner
                    .PipIndex("torchvision", indexUrl, includePrerelease: usesNightlyIndex)
                    .ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                var torchVersions = (torchIndex?.AvailableVersions ?? [])
                    .Where(version => !string.IsNullOrWhiteSpace(version))
                    .Where(version =>
                        usesNightlyIndex || !RocmTorchVersionResolver.IsDevelopmentRelease(version)
                    );

                // One candidate per torch release: the same minor is published for several runtimes, and a pair
                // is only counted once one of them has a torchvision.
                var pairedReleases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var torchVersion in torchVersions)
                {
                    if (candidates.Count >= TorchPinCount)
                    {
                        break;
                    }

                    var pair = RocmTorchVersionResolver.SelectPairForTorch(
                        torchVersion,
                        torchvisionIndex?.AvailableVersions,
                        allowPrerelease: usesNightlyIndex
                    );

                    if (pair is not { } selected)
                    {
                        var runtime = RocmTorchVersionResolver.TryGetRocmRuntimeLabel(torchVersion)
                            ?? "unknown";

                        onConsoleOutput?.Invoke(
                            ProcessOutput.FromStdErrLine(
                                $"ROCm: no torchvision build on runtime {runtime} accepts torch {torchVersion}; trying an older torch."
                            )
                        );
                        continue;
                    }

                    if (!pairedReleases.Add(RocmTorchVersionResolver.StripLocalVersion(torchVersion)))
                    {
                        continue;
                    }

                    candidates.Add(
                        new TorchInstallCandidate(
                            $"{torchSpecifierBase}=={selected.Torch}",
                            $"{torchvisionSpecifierBase}=={selected.Torchvision}",
                            "torchaudio",
                            AllowPrerelease: usesNightlyIndex
                        )
                    );
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Logger.Warn(exception, "Failed to list ROCm torch versions from the ROCm index.");
            }

            candidates.Add(
                new TorchInstallCandidate(
                    torchSpecifierBase,
                    torchvisionSpecifierBase,
                    "torchaudio",
                    usesNightlyIndex
                )
            );
        }

        foreach (var candidate in candidates)
        {
            Logger.Info(
                "ROCm torch install candidate: {Torch} with {Torchvision} and {Torchaudio} (allow prerelease: {AllowPrerelease})",
                candidate.TorchSpecifier,
                candidate.TorchvisionSpecifier,
                candidate.TorchaudioSpecifier,
                candidate.AllowPrerelease
            );
        }

        return candidates;
    }

    /// <summary>
    /// Installs candidates until one verifies. Acceptance depends on the installed build running, not on the
    /// declared requirements, which cannot express the ROCm runtime.
    /// </summary>
    internal async Task InstallFirstWorkingTorchAsync(
        IPyVenvRunner venvRunner,
        InstalledPackage installedPackage,
        PipInstallConfig installConfig,
        string indexUrl,
        IReadOnlyList<TorchInstallCandidate> candidates,
        Action<ProcessOutput>? onConsoleOutput,
        CancellationToken cancellationToken
    )
    {
        Exception? lastFailure = null;
        var installed = false;

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var torchArgs = ApplyRocmTorchInstallOptions(
                BuildRocmTorchArgs(
                    indexUrl,
                    candidate.TorchSpecifier,
                    candidate.TorchvisionSpecifier,
                    candidate.TorchaudioSpecifier
                ),
                installConfig,
                installedPackage.PipOverrides
            );

            if (candidate.AllowPrerelease)
            {
                torchArgs = torchArgs.AddArg("--pre");
            }

            try
            {
                await venvRunner.PipInstall(torchArgs, onConsoleOutput).ConfigureAwait(false);

                await VerifyRocmTorchInstallAsync(venvRunner, onConsoleOutput, cancellationToken)
                    .ConfigureAwait(false);

                installed = true;
                break;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                lastFailure = exception;

                Logger.Warn(
                    exception,
                    "ROCm torch install candidate failed: {Torch} with {Torchvision}",
                    candidate.TorchSpecifier,
                    candidate.TorchvisionSpecifier
                );

                onConsoleOutput?.Invoke(
                    ProcessOutput.FromStdErrLine(
                        $"ROCm: {candidate.TorchSpecifier} with {candidate.TorchvisionSpecifier} did not install or verify; trying the next candidate."
                    )
                );
            }
        }

        if (!installed)
        {
            throw new InvalidOperationException(
                "No ROCm torch and torchvision combination could be installed and verified on this machine.",
                lastFailure
            );
        }

        if (installConfig.PostTorchInstallPipArgs.Any())
        {
            var postTorchInstallPipArgs = new PipInstallArgs([.. installConfig.PostTorchInstallPipArgs]);

            if (installedPackage.PipOverrides != null)
            {
                postTorchInstallPipArgs = postTorchInstallPipArgs.WithUserOverrides(
                    installedPackage.PipOverrides
                );
            }

            await venvRunner.PipInstall(postTorchInstallPipArgs, onConsoleOutput).ConfigureAwait(false);
        }
    }

    private const string RocmTorchVerificationScript = """
        import torch
        import torchvision

        boxes = torch.tensor([[0.0, 0.0, 10.0, 10.0]])
        scores = torch.tensor([0.9])
        torchvision.ops.nms(boxes, scores, 0.5)

        if not torch.version.hip and 'rocm' not in torch.__version__.lower():
            raise RuntimeError(f'torch {torch.__version__} is not a ROCm build')
        if not torch.cuda.is_available():
            raise RuntimeError(
                f'torch {torch.__version__} (hip {torch.version.hip}) reported no usable GPU'
            )

        print(
            f'Torch verification: version={torch.__version__}, '
            f'torchvision={torchvision.__version__}, '
            f'hip={torch.version.hip}, cuda={torch.cuda.is_available()}'
        )
        """;

    /// <summary>
    /// Verifies that the installed torch and torchvision pair imports, runs a compiled torchvision op, and
    /// can use the GPU after a helper-managed install.
    /// </summary>
    private static async Task VerifyRocmTorchInstallAsync(
        IPyVenvRunner venvRunner,
        Action<ProcessOutput>? onConsoleOutput,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var result = await venvRunner.Run($"-c \"{RocmTorchVerificationScript}\"").ConfigureAwait(false);

        var output = (result.StandardOutput ?? string.Empty).Trim();
        var error = (result.StandardError ?? string.Empty).Trim();

        if (result.ExitCode != 0)
        {
            var details = string.IsNullOrWhiteSpace(error) ? output : error;
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(details)
                    ? $"Torch verification exited with code {result.ExitCode}."
                    : $"Torch verification failed: {details}"
            );
        }

        if (!string.IsNullOrWhiteSpace(output))
        {
            onConsoleOutput?.Invoke(ProcessOutput.FromStdOutLine(output));
        }
    }

    internal static bool IsUsableRocmTorchBuild(string? version, string? hipVersion)
    {
        if (!string.IsNullOrWhiteSpace(hipVersion))
            return true;

        return !string.IsNullOrWhiteSpace(version)
            && version.Contains("rocm", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetNightlyBuildDateToken(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;

        var devIndex = version.IndexOf("dev", StringComparison.OrdinalIgnoreCase);
        if (devIndex < 0)
            return null;

        var startIndex = devIndex + 3;
        if (version.Length < startIndex + 8)
            return null;

        var token = version.Substring(startIndex, 8);
        return token.All(char.IsDigit) ? token : null;
    }

    private static bool HasNightlyBuildDateToken(string? version, string nightlyBuildDateToken)
    {
        return !string.IsNullOrWhiteSpace(version)
            && !string.IsNullOrWhiteSpace(nightlyBuildDateToken)
            && version.Contains($"dev{nightlyBuildDateToken}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ROCm version a torch build was compiled against, taken from its local label: 2.14.0+rocm10.0.0
    /// becomes 10.0.0. Returns null when the build carries no rocm local label.
    /// </summary>
    internal static string? TryGetRocmVersionLabel(string? torchVersion)
    {
        if (string.IsNullOrWhiteSpace(torchVersion))
        {
            return null;
        }

        var plusIndex = torchVersion.IndexOf('+');
        if (plusIndex < 0 || plusIndex == torchVersion.Length - 1)
        {
            return null;
        }

        var localLabel = torchVersion[(plusIndex + 1)..].Trim();
        const string prefix = "rocm";
        if (!localLabel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var version = localLabel[prefix.Length..].Trim();
        return version.Length == 0 ? null : version;
    }

    /// <summary>True when a rocm-sdk-devel build sits on the given ROCm version line.</summary>
    internal static bool IsRocmSdkDevelMatch(string? sdkDevelVersion, string? rocmVersion)
    {
        return !string.IsNullOrWhiteSpace(sdkDevelVersion)
            && !string.IsNullOrWhiteSpace(rocmVersion)
            && string.Equals(sdkDevelVersion.Trim(), rocmVersion.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A rocm-sdk-devel build to install, and whether it matched the torch build exactly.</summary>
    internal readonly record struct SdkDevelSelection(string Version, bool IsExactMatch);

    /// <summary>
    /// Chooses the rocm-sdk-devel build for a torch install: the nightly build date token first, then the
    /// ROCm line of the torch wheel, and the newest published build only when neither matches.
    /// </summary>
    internal static SdkDevelSelection? SelectSdkDevelVersion(
        IReadOnlyList<string>? availableVersions,
        string? rocmVersion,
        string? nightlyBuildDateToken
    )
    {
        if (availableVersions is null || availableVersions.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(nightlyBuildDateToken))
        {
            var nightly = availableVersions.FirstOrDefault(version =>
                HasNightlyBuildDateToken(version, nightlyBuildDateToken)
            );

            if (nightly is not null)
            {
                return new SdkDevelSelection(nightly, true);
            }
        }

        if (!string.IsNullOrWhiteSpace(rocmVersion))
        {
            var exact = availableVersions.FirstOrDefault(version =>
                IsRocmSdkDevelMatch(version, rocmVersion)
            );

            if (exact is not null)
            {
                return new SdkDevelSelection(exact, true);
            }
        }

        return new SdkDevelSelection(availableVersions[0], false);
    }

    /// <summary>
    /// Builds helper-owned ROCm launch variables from the resolved runtime context and package profile.
    /// </summary>
    private IReadOnlyDictionary<string, string> BuildHelperLaunchEnvironment(
        RocmRuntimeContext runtimeContext,
        RocmPackageProfile profile
    )
    {
        var environment = new Dictionary<string, string>(EnvComparer);
        var options = profile.EnvironmentOptions;
        var gfxArch = runtimeContext.RuntimeGfxArch;

        ApplyDefaultLaunchEnvironment(environment, gfxArch, options);
        ApplyDeviceVisibility(environment, runtimeContext);

        return environment;
    }

    /// <summary>
    /// Pins the runtime to the GPU the helper selected when the machine exposes more than one, so an APU
    /// that enumerates first cannot become the device an app opens. Linux uses <c>ROCR_VISIBLE_DEVICES</c>,
    /// the lowest device filter on that platform. Windows is skipped because its adapter index comes from
    /// OpenCL while the runtime enumerates through HIP, and those orders are not guaranteed to match.
    /// Single-GPU machines are left alone, as are machines whose selection has no device index.
    /// </summary>
    internal static void ApplyDeviceVisibility(
        IDictionary<string, string> environment,
        RocmRuntimeContext runtimeContext
    )
    {
        ApplyDeviceVisibility(environment, runtimeContext, Compat.IsWindows);
    }

    internal static void ApplyDeviceVisibility(
        IDictionary<string, string> environment,
        RocmRuntimeContext runtimeContext,
        bool isWindows
    )
    {
        if (runtimeContext.AmdDeviceCount <= 1 || runtimeContext.DeviceIndex is not { } deviceIndex)
        {
            return;
        }

        if (isWindows)
        {
            Logger.Info(
                "Skipping automatic ROCm GPU pinning on Windows; OpenCL and HIP device enumeration orders are not guaranteed to match."
            );
            return;
        }

        environment["ROCR_VISIBLE_DEVICES"] = deviceIndex.ToString();
        Logger.Info(
            "Pinning ROCm device visibility to device {Index} of {Count} with ROCR_VISIBLE_DEVICES.",
            deviceIndex,
            runtimeContext.AmdDeviceCount
        );
    }

    private void ApplyDefaultLaunchEnvironment(
        IDictionary<string, string> environment,
        string? gfxArch,
        RocmEnvironmentOptions options
    )
    {
        SetIfNotNull(environment, "FLASH_ATTENTION_TRITON_AMD_ENABLE", options.FlashAttentionTritonAmdEnable);
        SetIfNotNull(environment, "MIOPEN_FIND_MODE", options.MiopenFindMode);
        SetIfNotNull(environment, "MIOPEN_SEARCH_CUTOFF", options.MiopenSearchCutoff);
        SetIfNotNull(environment, "MIOPEN_FIND_ENFORCE", options.MiopenFindEnforce);
        SetIfNotNull(environment, "PYTORCH_ALLOC_CONF", options.PyTorchAllocConf);

        if (options.ApplyAotritonExperimental && RocmSupport.SupportsAotritonExperimental(gfxArch))
        {
            environment["TORCH_ROCM_AOTRITON_ENABLE_EXPERIMENTAL"] = "1";
        }

        if (options.ApplyLegacySdpFallback && RocmSupport.PreferMathSdpaFallback(gfxArch))
        {
            environment["TORCH_BACKENDS_CUDA_FLASH_SDP_ENABLED"] = "0";
            environment["TORCH_BACKENDS_CUDA_MEM_EFF_SDP_ENABLED"] = "0";
            environment["TORCH_BACKENDS_CUDA_MATH_SDP_ENABLED"] = "1";
        }
    }

    private static void SetIfNotNull(IDictionary<string, string> environment, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            environment[key] = value;
        }
    }

    /// <summary>
    /// Merges helper-owned and package-specific launch environment variables.
    /// </summary>
    private IReadOnlyDictionary<string, string> MergeLaunchEnvironment(
        IReadOnlyDictionary<string, string> helperEnvironment,
        IReadOnlyDictionary<string, string> packageEnvironment,
        RocmEnvironmentOptions options
    )
    {
        var merged = new Dictionary<string, string>(EnvComparer);

        foreach (var source in new[] { helperEnvironment, packageEnvironment })
        {
            if (ReferenceEquals(source, packageEnvironment) && !options.IncludePackageOverrides)
                continue;

            foreach (var pair in source)
            {
                merged[pair.Key] = pair.Value;
            }
        }

        // Neutralize inherited system ROCm/HIP SDK variables so the venv's self-contained SDK is used.
        // User overrides below can still intentionally re-set these keys.
        if (options.SanitizeRocmSdkEnvironment)
        {
            ApplyRocmSdkEnvironmentSanitization(merged);
        }

        if (
            options.IncludeUserOverrides
            && settingsManager.Settings.EnvironmentVariables is { Count: > 0 } userOverrides
        )
        {
            foreach (var pair in userOverrides)
            {
                merged[pair.Key] = pair.Value;
            }
        }

        return merged;
    }

    /// <summary>
    /// Marks the inherited system ROCm/HIP SDK variables for removal from the child process, so the
    /// venv's self-contained SDK wins over any system install that happens to be on PATH.
    /// </summary>
    internal static void ApplyRocmSdkEnvironmentSanitization(IDictionary<string, string> environment)
    {
        foreach (var key in RocmSupport.ConflictingRocmEnvironmentVariables)
        {
            environment[key] = ProcessRunner.UnsetEnvironmentVariable;
        }
    }
}
