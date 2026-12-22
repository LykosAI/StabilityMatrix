using NSubstitute;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Models.Settings;
using StabilityMatrix.Core.Processes;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Core;

/// <summary>
/// Checks ROCm package orchestration, including constrained torch installs, SDK devel selection, target
/// resolution, and launch environment handling.
/// </summary>
[TestClass]
public class RocmPackageHelperTests
{
    [DataTestMethod]
    [DataRow("test-version", "test-hip-version", true)]
    [DataRow("test-version+rocm", null, true)]
    [DataRow("test-version", null, false)]
    public void IsUsableRocmTorchBuild_ChecksRocmMetadata(string? version, string? hipVersion, bool expected)
    {
        Assert.AreEqual(expected, RocmPackageHelper.IsUsableRocmTorchBuild(version, hipVersion));
    }

    [TestMethod]
    public void BuildPreVegaFailureReason_NamesTheDetectedDeviceAndMinimumGfx()
    {
        var reason = RocmPackageHelper.BuildPreVegaFailureReason([
            new RocmDetectedDevice
            {
                GfxArch = "gfx803",
                DeviceIndex = 0,
                ComputeUnits = 36,
                BoardName = "AMD Test Pre-Vega",
                Source = "kfd",
            },
        ]);

        StringAssert.Contains(reason, "gfx803");
        StringAssert.Contains(reason, "AMD Test Pre-Vega");
        StringAssert.Contains(reason, "gfx900");
    }

    [TestMethod]
    public async Task EnsureRocmSdkDevelAsync_UsesTheSuppliedTargetIndex()
    {
        const string indexUrl = "https://nightly.example/rocm/whl-next/";
        var venv = Substitute.For<IPyVenvRunner>();
        venv.PipShow("torch").Returns(new PipShowResult { Name = "torch", Version = "2.14.0+rocm10.1.0" });
        venv.PipShow("rocm-sdk-devel").Returns((PipShowResult?)null);
        venv.PipIndex("rocm-sdk-devel", indexUrl, true)
            .Returns(new PipIndexResult { AvailableVersions = ["10.1.0"] });
        var helper = new RocmPackageHelper(Substitute.For<ISettingsManager>());

        await helper.EnsureRocmSdkDevelAsync(
            venv,
            target: new RocmInstallTarget
            {
                IndexKind = RocmIndexKind.AmdNightly,
                IndexUrl = indexUrl,
                SupportsDeviceExtras = true,
                SupportsSdkDevel = true,
            }
        );

        await venv.Received(1).PipIndex("rocm-sdk-devel", indexUrl, true);
    }

    [DataTestMethod]
    [DataRow(false, true, "torch")]
    [DataRow(true, false, "torchvision")]
    public async Task BuildRocmInstallConfigAsync_ReportsMissingTorchPackages(
        bool torchInstalled,
        bool torchvisionInstalled,
        string missingPackage
    )
    {
        var settings = Substitute.For<ISettingsManager>();
        settings.Settings.Returns(new Settings());
        var venv = Substitute.For<IPyVenvRunner>();
        venv.PipShow("torch")
            .Returns(
                torchInstalled ? new PipShowResult { Name = "torch", Version = "2.15.0+rocm10.2.0" } : null
            );
        venv.PipShow("torchvision")
            .Returns(
                torchvisionInstalled
                    ? new PipShowResult { Name = "torchvision", Version = "0.29.2+rocm10.2.0" }
                    : null
            );
        var helper = new RocmPackageHelper(settings);

        var exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            helper.BuildRocmInstallConfigAsync(venv, new RocmPackageProfile())
        );

        StringAssert.Contains(exception.Message, missingPackage);
    }

    [TestMethod]
    public async Task InstallFirstWorkingTorchAsync_RunsPostTorchInstallOnceAfterRetry()
    {
        var venv = Substitute.For<IPyVenvRunner>();
        var verificationAttempts = 0;
        venv.Run(Arg.Any<ProcessArgs>())
            .Returns(_ =>
            {
                verificationAttempts++;
                return new ProcessResult
                {
                    ExitCode = verificationAttempts == 1 ? 1 : 0,
                    StandardOutput = "verification",
                };
            });
        var helper = new RocmPackageHelper(Substitute.For<ISettingsManager>());
        RocmPackageHelper.TorchInstallCandidate[] candidates =
        [
            new("torch==2.15.0", "torchvision==0.29.2", "torchaudio", false),
            new("torch==2.14.0", "torchvision==0.29.2", "torchaudio", false),
        ];

        await helper.InstallFirstWorkingTorchAsync(
            venv,
            new InstalledPackage(),
            new PipInstallConfig { PostTorchInstallPipArgs = ["post-install-package"] },
            "https://example.invalid/rocm/",
            candidates,
            null,
            CancellationToken.None
        );

        Assert.AreEqual(2, verificationAttempts);
        await venv.Received(1)
            .PipInstall(
                Arg.Is<ProcessArgs>(args => args.ToString().Contains("post-install-package")),
                Arg.Any<Action<ProcessOutput>?>()
            );
        await venv.Received(3).PipInstall(Arg.Any<ProcessArgs>(), Arg.Any<Action<ProcessOutput>?>());
    }

    [TestMethod]
    public void BuildRocmConstrainedInstallConfig_PinsInstalledTorchPackagesAndAddsIndex()
    {
        const string rocmIndex = "https://stable.repo.amd.com/rocm/whl-next/";
        var profile = new RocmPackageProfile
        {
            InstallConfig = new PipInstallConfig
            {
                RequirementsFilePaths = ["requirements.txt"],
                ExtraPipArgs = ["--extra-index-url", "https://pypi.example/simple"],
                PostInstallPipArgs = ["typing-extensions>=4.15.0"],
                UpgradePackages = true,
            },
        };

        var config = RocmPackageHelper.BuildRocmConstrainedInstallConfig(
            profile,
            rocmIndex,
            [
                ("torch", "2.15.0+rocm10.2.0"),
                ("torchvision", "0.29.2+rocm10.2.0"),
                ("torchaudio", "2.15.0+rocm10.2.0"),
            ]
        );

        CollectionAssert.AreEqual(
            new[]
            {
                "--extra-index-url",
                "https://pypi.example/simple",
                "--extra-index-url",
                rocmIndex,
                "torch==2.15.0+rocm10.2.0",
                "torchvision==0.29.2+rocm10.2.0",
                "torchaudio==2.15.0+rocm10.2.0",
            },
            config.ExtraPipArgs.ToList()
        );
        Assert.IsTrue(config.SkipTorchInstall);
        CollectionAssert.AreEqual(new[] { "requirements.txt" }, config.RequirementsFilePaths.ToList());
        CollectionAssert.AreEqual(new[] { "typing-extensions>=4.15.0" }, config.PostInstallPipArgs.ToList());
        Assert.IsTrue(config.UpgradePackages);
    }

    [TestMethod]
    public void BuildRocmConstrainedInstallConfig_PinsOnlyAvailablePackages()
    {
        const string rocmIndex = "https://stable.repo.amd.com/rocm/whl-next/";

        var config = RocmPackageHelper.BuildRocmConstrainedInstallConfig(
            new RocmPackageProfile(),
            rocmIndex,
            [("torch", "2.15.0+rocm10.2.0"), ("torchvision", "0.29.2+rocm10.2.0")]
        );

        CollectionAssert.AreEqual(
            new[]
            {
                "--extra-index-url",
                rocmIndex,
                "torch==2.15.0+rocm10.2.0",
                "torchvision==0.29.2+rocm10.2.0",
            },
            config.ExtraPipArgs.ToList()
        );
    }

    [TestMethod]
    public void BuildRocmConstrainedInstallConfig_AddsIndexWhenNoPackagesAreInstalled()
    {
        const string rocmIndex = "https://stable.repo.amd.com/rocm/whl-next/";
        var profile = new RocmPackageProfile
        {
            InstallConfig = new PipInstallConfig
            {
                ExtraPipArgs = ["--extra-index-url", "https://pypi.example/simple"],
            },
        };

        var config = RocmPackageHelper.BuildRocmConstrainedInstallConfig(profile, rocmIndex, []);

        CollectionAssert.AreEqual(
            new[] { "--extra-index-url", "https://pypi.example/simple", "--extra-index-url", rocmIndex },
            config.ExtraPipArgs.ToList()
        );
        Assert.IsTrue(config.SkipTorchInstall);
    }

    [TestMethod]
    public void BuildRocmTorchArgs_PinsTorchAndTorchvisionWithDeviceExtras()
    {
        var args = RocmPackageHelper.BuildRocmTorchArgs(
            "https://stable.repo.amd.com/rocm/whl-next/",
            "torch[device-gfx1201]==2.14.0",
            "torchvision[device-gfx1201]==0.29.0a0"
        );

        var text = args.ToString();

        StringAssert.Contains(text, "torch[device-gfx1201]==2.14.0");
        StringAssert.Contains(text, "torchvision[device-gfx1201]==0.29.0a0");
        StringAssert.Contains(text, "torchaudio");
    }

    [TestMethod]
    [DataRow("2.14.0+rocm10.0.0", "10.0.0")]
    [DataRow("2.14.0+rocm10.1.0", "10.1.0")]
    [DataRow("2.13.0+rocm7.2.0", "7.2.0")]
    [DataRow("2.14.0", null)]
    [DataRow("2.14.0+cu130", null)]
    [DataRow("", null)]
    public void TryGetRocmVersionLabel_ReadsTheLocalLabel(string torchVersion, string? expected)
    {
        Assert.AreEqual(expected, RocmPackageHelper.TryGetRocmVersionLabel(torchVersion));
    }

    [TestMethod]
    public void SelectSdkDevelVersion_PrefersTheRocmLineOfTheTorchBuild()
    {
        // The exact case from a gfx1100 install: torch landed on 10.0.0 because torchvision 0.29.0 only
        // exists for that line, and the newest devel on the index was 10.1.0.
        string[] available = ["10.1.0", "10.0.0"];

        var selection = RocmPackageHelper.SelectSdkDevelVersion(available, "10.0.0", null);

        Assert.IsNotNull(selection);
        Assert.AreEqual("10.0.0", selection.Value.Version);
        Assert.IsTrue(selection.Value.IsExactMatch);
    }

    [TestMethod]
    public void SelectSdkDevelVersion_PrefersTheNightlyDateToken()
    {
        string[] available = ["10.1.0.dev20261006", "10.1.0.dev20261001", "10.0.0"];

        var selection = RocmPackageHelper.SelectSdkDevelVersion(available, "10.1.0", "20261001");

        Assert.IsNotNull(selection);
        Assert.AreEqual("10.1.0.dev20261001", selection.Value.Version);
        Assert.IsTrue(selection.Value.IsExactMatch);
    }

    [TestMethod]
    public void SelectSdkDevelVersion_MatchesTheNightlyAlphaLabel()
    {
        string[] available = ["10.4.0a20261220", "10.3.0a20261219"];

        var selection = RocmPackageHelper.SelectSdkDevelVersion(available, "10.4.0a20261220", null);

        Assert.IsNotNull(selection);
        Assert.AreEqual("10.4.0a20261220", selection.Value.Version);
        Assert.IsTrue(selection.Value.IsExactMatch);
    }

    [TestMethod]
    public void SelectSdkDevelVersion_FallsBackToNewestWhenTheLineIsMissing()
    {
        string[] available = ["10.1.0"];

        var selection = RocmPackageHelper.SelectSdkDevelVersion(available, "10.0.0", null);

        Assert.IsNotNull(selection);
        Assert.AreEqual("10.1.0", selection.Value.Version);
        Assert.IsFalse(selection.Value.IsExactMatch);
    }

    [TestMethod]
    public void SelectSdkDevelVersion_ReturnsNullWhenNothingIsPublished()
    {
        Assert.IsNull(RocmPackageHelper.SelectSdkDevelVersion([], "10.0.0", null));
        Assert.IsNull(RocmPackageHelper.SelectSdkDevelVersion(null, "10.0.0", null));
    }

    [TestMethod]
    [DataRow("10.0.0", "10.0.0", true)]
    [DataRow("10.1.0", "10.0.0", false)]
    [DataRow("10.0.0", null, false)]
    [DataRow(null, "10.0.0", false)]
    public void IsRocmSdkDevelMatch_ComparesTheRocmLine(string? sdkDevel, string? rocm, bool expected)
    {
        Assert.AreEqual(expected, RocmPackageHelper.IsRocmSdkDevelMatch(sdkDevel, rocm));
    }

    [TestMethod]
    public void ResolveTarget_WindowsStable_KeepsAmdFeedAndDeviceExtra()
    {
        var target = RocmSupport.ResolveTarget("gfx1201");

        Assert.AreEqual(RocmIndexKind.AmdStable, target.IndexKind);
        Assert.AreEqual(RocmSupport.StableMultiArchPythonPackageIndexUrl, target.IndexUrl);
        Assert.AreEqual("device-gfx1201", target.DeviceExtra);
        Assert.IsTrue(target.SupportsDeviceExtras);
        Assert.IsTrue(target.SupportsSdkDevel);
    }

    [TestMethod]
    public void ResolveTarget_VegaUsesNightlyFeed()
    {
        var target = RocmSupport.ResolveTarget("gfx906");

        Assert.AreEqual(RocmIndexKind.AmdNightly, target.IndexKind);
        Assert.AreEqual(RocmSupport.NightlyMultiArchPythonPackageIndexUrl, target.IndexUrl);
    }

    [TestMethod]
    public void ResolveTarget_PyTorchOverride_DropsDeviceExtrasAndSdkDevel()
    {
        var target = RocmSupport.ResolveTarget("gfx1100", RocmIndexKind.PyTorchRocm72);

        Assert.AreEqual("https://download.pytorch.org/whl/rocm7.2", target.IndexUrl);
        Assert.IsNull(target.DeviceExtra);
        Assert.IsFalse(target.SupportsDeviceExtras);
        Assert.IsFalse(target.SupportsSdkDevel);
    }

    [TestMethod]
    public void ResolveTarget_UnidentifiedArch_HasNoDeviceExtra()
    {
        // Not a gfx target at all, so nothing can be named for it.
        var target = RocmSupport.ResolveTarget("not-a-gpu");

        Assert.IsNull(target.DeviceExtra);
        Assert.AreEqual(RocmIndexKind.AmdStable, target.IndexKind);
    }

    [TestMethod]
    public void ResolveTarget_ArchitectureThisBuildDoesNotKnow_StillNamesItsDevicePackage()
    {
        // A newly released family is identified from the driver and named on the index; whether AMD has
        // published device code for it is checked when the install resolves its packages.
        var target = RocmSupport.ResolveTarget("gfx1300");

        Assert.AreEqual("device-gfx1300", target.DeviceExtra);
        Assert.AreEqual(RocmIndexKind.AmdStable, target.IndexKind);
        Assert.IsFalse(RocmSupport.IsKnownArchitecture("gfx1300"));
    }

    [TestMethod]
    [DataRow("torch", "device-gfx1201", "torch[device-gfx1201]")]
    [DataRow("torchvision", null, "torchvision")]
    public void BuildTorchSpecifier_UsesDeviceExtrasOnlyWhenTheIndexHasThem(
        string package,
        string? deviceExtra,
        string expected
    )
    {
        Assert.AreEqual(expected, RocmPackageHelper.BuildTorchSpecifier(package, deviceExtra));
    }

    [DataTestMethod]
    [DataRow(2, 1, "1")]
    [DataRow(1, 0, null)]
    [DataRow(2, null, null)]
    public void ApplyDeviceVisibility_PinsOnlySelectedDeviceWhenSeveralAmdGpusExist(
        int deviceCount,
        int? deviceIndex,
        string? expected
    )
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        RocmPackageHelper.ApplyDeviceVisibility(
            environment,
            new RocmRuntimeContext
            {
                IsSupported = true,
                AmdDeviceCount = deviceCount,
                DeviceIndex = deviceIndex,
            },
            isWindows: false
        );

        if (expected is null)
        {
            Assert.IsFalse(environment.ContainsKey("ROCR_VISIBLE_DEVICES"));
        }
        else
        {
            Assert.AreEqual(expected, environment["ROCR_VISIBLE_DEVICES"]);
        }
    }

    [TestMethod]
    public void ApplyDeviceVisibility_SkipsPinOnWindows()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        RocmPackageHelper.ApplyDeviceVisibility(
            environment,
            new RocmRuntimeContext
            {
                IsSupported = true,
                AmdDeviceCount = 2,
                DeviceIndex = 1,
            },
            isWindows: true
        );

        Assert.IsFalse(environment.ContainsKey("ROCR_VISIBLE_DEVICES"));
        Assert.IsFalse(environment.ContainsKey("HIP_VISIBLE_DEVICES"));
    }

    [TestMethod]
    public void ApplyRocmSdkEnvironmentSanitization_MarksInheritedSdkVariablesForRemoval()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ROCM_PATH"] = "/opt/rocm",
            ["PATH"] = "/usr/bin",
        };

        RocmPackageHelper.ApplyRocmSdkEnvironmentSanitization(environment);

        foreach (var key in RocmSupport.ConflictingRocmEnvironmentVariables)
        {
            Assert.AreEqual(ProcessRunner.UnsetEnvironmentVariable, environment[key], key);
        }

        Assert.AreEqual("/usr/bin", environment["PATH"]);
    }

    [TestMethod]
    public void ApplyRocmTorchInstallOptions_ScopesUpgradeAndReinstallToTorchTrio()
    {
        var args = RocmPackageHelper.ApplyRocmTorchInstallOptions(
            new PipInstallArgs().AddArg("torch[device-gfx1201]==2.14.0"),
            new PipInstallConfig { UpgradePackages = true, ForceReinstallTorch = true },
            pipOverrides: null
        );

        var values = args.Arguments.Select(argument => argument.Value).ToList();
        var expectedTargets = new[] { "torch", "torchvision", "torchaudio" };

        // A blanket --upgrade would re-resolve numpy (and friends) against the multi-arch index; a blanket
        // --force-reinstall would reinstall the whole graph. Neither may come back.
        CollectionAssert.DoesNotContain(values, "--upgrade");
        CollectionAssert.DoesNotContain(values, "--force-reinstall");

        Assert.AreEqual(3, values.Count(value => value == "--upgrade-package"));
        Assert.AreEqual(3, values.Count(value => value == "--reinstall-package"));
        CollectionAssert.AreEqual(expectedTargets, TargetsOf(values, "--upgrade-package"));
        CollectionAssert.AreEqual(expectedTargets, TargetsOf(values, "--reinstall-package"));
    }

    [TestMethod]
    public void ApplyRocmTorchInstallOptions_WithoutUpgradePackages_ReinstallsTrioWithoutUpgrading()
    {
        var args = RocmPackageHelper.ApplyRocmTorchInstallOptions(
            new PipInstallArgs().AddArg("torch[device-gfx1201]==2.14.0"),
            new PipInstallConfig { UpgradePackages = false, ForceReinstallTorch = true },
            pipOverrides: null
        );

        var values = args.Arguments.Select(argument => argument.Value).ToList();

        CollectionAssert.DoesNotContain(values, "--upgrade");
        CollectionAssert.DoesNotContain(values, "--upgrade-package");
        Assert.AreEqual(3, values.Count(value => value == "--reinstall-package"));
    }

    private static string[] TargetsOf(List<string> values, string flag) =>
        values
            .Select((value, index) => (value, index))
            .Where(pair => pair.value == flag)
            .Select(pair => values[pair.index + 1])
            .ToArray();

    [DataTestMethod]
    [DataRow("torch", "torch[device-gfx1201]==2.14.0", "2.13.0", "torch==2.13.0")]
    [DataRow("torchvision", "torchvision[device-gfx1201]==0.29.0a0", "0.28.0", "torchvision==0.28.0")]
    public void BuildRocmTorchArgs_UserOverrideReplacesPinnedPackage(
        string packageName,
        string pinnedSpec,
        string overrideVersion,
        string expectedSpec
    )
    {
        var args = RocmPackageHelper.BuildRocmTorchArgs(
            "https://stable.repo.amd.com/rocm/whl-next/",
            "torch[device-gfx1201]==2.14.0",
            "torchvision[device-gfx1201]==0.29.0a0"
        );

        var overrides = new List<PipPackageSpecifierOverride>
        {
            new()
            {
                Name = packageName,
                Constraint = "==",
                Version = overrideVersion,
                Action = PipPackageSpecifierOverrideAction.Update,
            },
        };

        var text = args.WithUserOverrides(overrides).ToString();

        // The override must replace the pin rather than be appended next to it (pip cannot satisfy both).
        StringAssert.Contains(text, expectedSpec);
        Assert.IsFalse(text.Contains(pinnedSpec), text);
    }
}
