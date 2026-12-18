using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Processes;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Core;

[TestClass]
public class RocmPackageHelperTests
{
    [TestMethod]
    public void IsUsableRocmTorchBuild_ReturnsTrue_WhenHipMetadataExists()
    {
        var isUsable = RocmPackageHelper.IsUsableRocmTorchBuild(
            version: "test-version",
            hipVersion: "test-hip-version"
        );

        Assert.IsTrue(isUsable);
    }

    [TestMethod]
    public void IsUsableRocmTorchBuild_ReturnsTrue_WhenVersionContainsRocm()
    {
        var isUsable = RocmPackageHelper.IsUsableRocmTorchBuild(
            version: "test-version+rocm",
            hipVersion: null
        );

        Assert.IsTrue(isUsable);
    }

    [TestMethod]
    public void IsUsableRocmTorchBuild_ReturnsFalse_WhenNoRocmMetadataExists()
    {
        var isUsable = RocmPackageHelper.IsUsableRocmTorchBuild(version: "test-version", hipVersion: null);

        Assert.IsFalse(isUsable);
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
    [DataRow("2.14.0+cpu", null)]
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
    public void ResolveTarget_LinuxAmdFeed_KeepsDeviceExtras()
    {
        // The feed publishes linux_x86_64 device packages, so the extra applies on both platforms.
        var target = RocmSupport.ResolveTarget("gfx1100");

        Assert.AreEqual(RocmSupport.StableMultiArchPythonPackageIndexUrl, target.IndexUrl);
        Assert.AreEqual("device-gfx1100", target.DeviceExtra);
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
    [DataRow("torchvision", "device-gfx1201", "torchvision[device-gfx1201]")]
    [DataRow("torch", null, "torch")]
    [DataRow("torchvision", "", "torchvision")]
    public void BuildTorchSpecifier_UsesDeviceExtrasOnlyWhenTheIndexHasThem(
        string package,
        string? deviceExtra,
        string expected
    )
    {
        Assert.AreEqual(expected, RocmPackageHelper.BuildTorchSpecifier(package, deviceExtra));
    }

    [TestMethod]
    public void ApplyDeviceVisibility_PinsSelectedDeviceWhenSeveralAmdGpusExist()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        RocmPackageHelper.ApplyDeviceVisibility(
            environment,
            new RocmRuntimeContext
            {
                IsSupported = true,
                AmdDeviceCount = 2,
                DeviceIndex = 1,
            }
        );

        Assert.AreEqual("1", environment["ROCR_VISIBLE_DEVICES"]);
    }

    [TestMethod]
    public void ApplyDeviceVisibility_LeavesSingleGpuMachinesAlone()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        RocmPackageHelper.ApplyDeviceVisibility(
            environment,
            new RocmRuntimeContext
            {
                IsSupported = true,
                AmdDeviceCount = 1,
                DeviceIndex = 0,
            }
        );

        Assert.IsFalse(environment.ContainsKey("ROCR_VISIBLE_DEVICES"));
    }

    [TestMethod]
    public void ApplyDeviceVisibility_SkipsWhenThePlatformReportsNoIndex()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        RocmPackageHelper.ApplyDeviceVisibility(
            environment,
            new RocmRuntimeContext
            {
                IsSupported = true,
                AmdDeviceCount = 2,
                DeviceIndex = null,
            }
        );

        Assert.IsFalse(environment.ContainsKey("ROCR_VISIBLE_DEVICES"));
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

    [TestMethod]
    public void BuildRocmTorchArgs_UserTorchOverrideReplacesPinnedTorch()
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
                Name = "torch",
                Constraint = "==",
                Version = "2.13.0",
                Action = PipPackageSpecifierOverrideAction.Update,
            },
        };

        var text = args.WithUserOverrides(overrides).ToString();

        // The override must replace the pin rather than be appended next to it (pip cannot satisfy both).
        StringAssert.Contains(text, "torch==2.13.0");
        Assert.IsFalse(text.Contains("torch[device-gfx1201]==2.14.0"), text);
    }

    [TestMethod]
    public void BuildRocmTorchArgs_UserTorchvisionOverrideReplacesPinnedTorchvision()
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
                Name = "torchvision",
                Constraint = "==",
                Version = "0.28.0",
                Action = PipPackageSpecifierOverrideAction.Update,
            },
        };

        var text = args.WithUserOverrides(overrides).ToString();

        StringAssert.Contains(text, "torchvision==0.28.0");
        Assert.IsFalse(text.Contains("torchvision[device-gfx1201]==0.29.0a0"), text);
    }
}
