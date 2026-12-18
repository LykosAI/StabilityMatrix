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
    public void RocmSupport_TryGetMultiArchDeviceExtra_ReturnsExpectedExtra_ForSupportedArch()
    {
        var deviceExtra = RocmSupport.TryGetMultiArchDeviceExtra("gfx1201");

        Assert.AreEqual("device-gfx1201", deviceExtra);
    }

    [TestMethod]
    public void RocmSupport_TryGetMultiArchDeviceExtra_ReturnsExpectedExtra_ForCanonicalVega20Arch()
    {
        var deviceExtra = RocmSupport.TryGetMultiArchDeviceExtra("gfx906");

        Assert.AreEqual("device-gfx906", deviceExtra);
    }

    [TestMethod]
    public void RocmSupport_TryGetCanonicalArchitecture_ReturnsCanonicalArch_WhenAlreadyCanonical()
    {
        var canonicalArch = RocmSupport.TryGetCanonicalArchitecture("gfx906");

        Assert.AreEqual("gfx906", canonicalArch);
    }

    [DataTestMethod]
    [DataRow("gfx1201", "gfx1201")]
    [DataRow(" GFX1100 ", "gfx1100")]
    [DataRow("gfx90a", "gfx90a")]
    [DataRow("gfx1300", "gfx1300")]
    [DataRow("gfx1250", "gfx1250")]
    [DataRow("gfx", null)]
    [DataRow("gfx12zz", null)]
    [DataRow("gfx12011", null)]
    [DataRow("AMD Test Adapter A", null)]
    [DataRow(null, null)]
    public void RocmSupport_TryGetCanonicalArchitecture_AcceptsAnyWellFormedTarget(
        string? gfxArch,
        string? expected
    )
    {
        Assert.AreEqual(expected, RocmSupport.TryGetCanonicalArchitecture(gfxArch));
    }

    [DataTestMethod]
    [DataRow("gfx1201", true)]
    [DataRow("gfx1103", true)]
    [DataRow("gfx1150", true)]
    [DataRow("gfx906", true)]
    [DataRow("gfx1300", false)]
    [DataRow("gfx1250", false)]
    [DataRow(null, false)]
    public void RocmSupport_IsKnownArchitecture_SeparatesFeatureKnowledgeFromIdentification(
        string? gfxArch,
        bool expected
    )
    {
        Assert.AreEqual(expected, RocmSupport.IsKnownArchitecture(gfxArch));
    }

    [TestMethod]
    public void RocmSupport_SupportedArchitectureFollowsTheReportedTarget()
    {
        // A card the build has never seen is identified and installable, and modern lineage treats
        // it as modern, but it carries no feature knowledge for feed publication.
        Assert.IsTrue(RocmSupport.IsSupportedArchitecture("gfx1300"));
        Assert.IsFalse(RocmSupport.IsKnownArchitecture("gfx1300"));
        Assert.IsTrue(RocmSupport.IsModernArchitecture("gfx1300"));
        Assert.IsTrue(RocmSupport.SupportsFusedSdpa("gfx1300"));
        Assert.IsFalse(RocmSupport.UsesNightlyMultiArchPythonPackageIndex("gfx1300"));
        Assert.IsFalse(RocmSupport.IsPublishedOnAmdStableFeed("gfx1300"));
    }

    [DataTestMethod]
    [DataRow("gfx1100", true)]
    [DataRow("gfx1103", true)]
    [DataRow("gfx1150", true)]
    [DataRow("gfx1152", true)]
    [DataRow("gfx1153", true)]
    [DataRow("gfx1201", true)]
    [DataRow("gfx1250", true)]
    [DataRow("gfx1300", true)]
    [DataRow("gfx90a", true)]
    [DataRow("gfx942", true)]
    [DataRow("gfx950", true)]
    [DataRow("gfx900", false)]
    [DataRow("gfx906", false)]
    [DataRow("gfx908", false)]
    [DataRow("gfx909", false)]
    [DataRow("gfx90c", false)]
    [DataRow("gfx1010", false)]
    [DataRow("gfx1030", false)]
    [DataRow("gfx1036", false)]
    [DataRow(null, false)]
    public void RocmSupport_IsModernArchitecture_UsesLineageFloors(string? gfxArch, bool expected)
    {
        Assert.AreEqual(expected, RocmSupport.IsModernArchitecture(gfxArch));
    }

    [DataTestMethod]
    [DataRow("gfx1300", false)]
    [DataRow("gfx1250", false)]
    [DataRow("gfx1100", false)]
    [DataRow("gfx1152", false)]
    [DataRow("gfx90a", false)]
    [DataRow("gfx900", true)]
    [DataRow("gfx908", true)]
    [DataRow("gfx1010", true)]
    [DataRow("gfx1030", true)]
    [DataRow(null, false)]
    public void RocmSupport_IsLegacyArchitecture_FollowsModernLineage(string? gfxArch, bool expected)
    {
        Assert.AreEqual(expected, RocmSupport.IsLegacyArchitecture(gfxArch));
    }

    [DataTestMethod]
    [DataRow("gfx1152", true)]
    [DataRow("gfx1153", true)]
    [DataRow("gfx1300", true)]
    [DataRow("gfx1100", true)]
    [DataRow("gfx1201", true)]
    [DataRow("gfx1030", false)]
    [DataRow("gfx908", false)]
    [DataRow("gfx909", false)]
    public void RocmSupport_SupportsAotritonExperimental_MatchesModernTargets(string gfxArch, bool expected)
    {
        Assert.AreEqual(expected, RocmSupport.SupportsAotritonExperimental(gfxArch));
    }

    [DataTestMethod]
    [DataRow("gfx1100", true)]
    [DataRow("gfx1152", true)]
    [DataRow("gfx1153", true)]
    [DataRow("gfx942", true)]
    [DataRow("gfx1010", true)]
    [DataRow("gfx906", false)]
    [DataRow("gfx1300", false)]
    [DataRow("gfx1250", false)]
    [DataRow(null, false)]
    public void RocmSupport_IsPublishedOnAmdStableFeed_RequiresKnownArchitecture(
        string? gfxArch,
        bool expected
    )
    {
        Assert.AreEqual(expected, RocmSupport.IsPublishedOnAmdStableFeed(gfxArch));
    }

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
    public void RocmSupport_TryGetMultiArchDeviceExtra_ReturnsExpectedExtra_ForKrakenPoint()
    {
        var deviceExtra = RocmSupport.TryGetMultiArchDeviceExtra("gfx1152");

        Assert.AreEqual("device-gfx1152", deviceExtra);
    }

    [TestMethod]
    public void RocmSupport_IsSupportedGpu_ReturnsTrue_ForSupportedAmdGpu()
    {
        var gpu = new GpuInfo { Name = "AMD Radeon RX 9070 XT", MemoryBytes = 16UL * Size.GiB };

        Assert.IsTrue(RocmSupport.IsSupportedGpu(gpu));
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
    [DataRow("gfx908")]
    [DataRow("gfx90a")]
    [DataRow("gfx942")]
    [DataRow("gfx950")]
    public void RocmSupport_IsSupportedArchitecture_AcceptsCdnaTargets(string arch)
    {
        Assert.IsTrue(RocmSupport.IsSupportedArchitecture(arch));
    }

    [TestMethod]
    [DataRow("AMD Instinct MI100", "gfx908")]
    [DataRow("AMD Instinct MI210", "gfx90a")]
    public void GpuInfo_GetAmdGfxArch_ResolvesInstinctCdnaTargets(string name, string expected)
    {
        var gpu = new GpuInfo { Name = name };

        Assert.AreEqual(expected, gpu.GetAmdGfxArch());
    }

    [TestMethod]
    [DataRow("gfx908", true)]
    [DataRow("gfx90a", false)]
    [DataRow("gfx942", false)]
    [DataRow("gfx950", false)]
    [DataRow("gfx1030", true)]
    [DataRow("gfx1100", false)]
    [DataRow("gfx1152", false)]
    [DataRow("gfx1153", false)]
    [DataRow("gfx1201", false)]
    [DataRow("gfx1250", false)]
    [DataRow("gfx1300", false)]
    public void RocmSupport_PreferMathSdpaFallback_MatchesAotritonImageList(string arch, bool expectFallback)
    {
        // AOTriton ships images for CDNA2+ and modern RDNA targets. Everything else has no fused
        // SDPA kernels and must be forced onto the math backend.
        Assert.AreEqual(expectFallback, RocmSupport.PreferMathSdpaFallback(arch));
    }

    [TestMethod]
    [DataRow(110000, "gfx1100")]
    [DataRow(120001, "gfx1201")]
    [DataRow(100300, "gfx1030")]
    [DataRow(90402, "gfx942")]
    [DataRow(90010, "gfx90a")]
    [DataRow(110500, "gfx1150")]
    public void RocmArchDetector_FormatGfxTarget_DecodesKfdTargetVersion(int version, string expected)
    {
        Assert.AreEqual(expected, RocmArchDetector.FormatGfxTarget(version));
    }

    [TestMethod]
    public void RocmArchDetector_TryParseNode_SkipsCpuNodes()
    {
        const string cpuNode = "cpu_cores_count 16\nsimd_count 0\ngfx_target_version 0\n";

        Assert.IsNull(RocmArchDetector.TryParseNode(cpuNode, 0));
    }

    [TestMethod]
    public void RocmArchDetector_TryParseNode_ParsesGpuNodes()
    {
        const string gpuNode =
            "simd_count 192\ngfx_target_version 110000\nlocation_id 4608\ndomain 0\ndevice_id 29772\n";

        var device = RocmArchDetector.TryParseNode(gpuNode, 1);

        Assert.IsNotNull(device);
        Assert.AreEqual("gfx1100", device.GfxArch);
        Assert.AreEqual(1, device.DeviceIndex);
        Assert.AreEqual(192, device.ComputeUnits);
        Assert.AreEqual("0000:12:00.0", device.PciAddress);
    }

    [TestMethod]
    public void RocmArchDetector_TryParseNode_DefaultsTheDomainWhenAbsent()
    {
        const string gpuNode = "simd_count 32\ngfx_target_version 120001\nlocation_id 2560\n";

        var device = RocmArchDetector.TryParseNode(gpuNode, 0);

        Assert.IsNotNull(device);
        Assert.AreEqual("0000:0a:00.0", device.PciAddress);
    }

    [TestMethod]
    public void RocmArchDetector_TryParseNode_LeavesPciAddressNullWhenLocationIsMissing()
    {
        const string gpuNode = "simd_count 32\ngfx_target_version 120001\n";

        var device = RocmArchDetector.TryParseNode(gpuNode, 0);

        Assert.IsNotNull(device);
        Assert.IsNull(device.PciAddress);
    }

    [DataTestMethod]
    [DataRow(4608, 0, "0000:12:00.0")]
    [DataRow(4608, 1, "0001:12:00.0")]
    [DataRow(0x0a08, 0, "0000:0a:01.0")]
    [DataRow(0x000f, 0, "0000:00:01.7")]
    [DataRow(-1, 0, null)]
    [DataRow(4608, 0x10000, null)]
    public void RocmSupport_FormatPciAddress_DecodesKfdLocation(int locationId, int domain, string? expected)
    {
        Assert.AreEqual(expected, RocmSupport.FormatPciAddress(locationId, domain));
    }

    [DataTestMethod]
    [DataRow("12:00.0", "0000:12:00.0")]
    [DataRow("0000:12:00.0", "0000:12:00.0")]
    [DataRow("0001:AB:1F.7", "0001:ab:1f.7")]
    [DataRow("0b:00.0", "0000:0b:00.0")]
    [DataRow("0000:0b:00.8", null)]
    [DataRow("invalid", null)]
    [DataRow(null, null)]
    public void RocmSupport_TryGetCanonicalPciAddress_NormalisesTheSlot(string? address, string? expected)
    {
        Assert.AreEqual(expected, RocmSupport.TryGetCanonicalPciAddress(address));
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

    [TestMethod]
    public void ChooseDriverDevice_ReturnsNullWithoutDevices()
    {
        Assert.IsNull(
            RocmPackageHelper.ChooseDriverDevice([], [], new GpuInfo { Name = "AMD Test Adapter A" })
        );
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersTheDeviceNamedByThePreferredAdapter()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                BoardName = "AMD Test Board A",
                Source = "kfd",
            },
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                BoardName = "AMD Test Board B",
                Source = "kfd",
            },
        ];

        Assert.AreEqual(
            "gfx1201",
            RocmPackageHelper
                .ChooseDriverDevice(devices, [], new GpuInfo { Name = "AMD Test Board B" })
                ?.GfxArch
        );
        Assert.AreEqual(
            "gfx1100",
            RocmPackageHelper
                .ChooseDriverDevice(devices, [], new GpuInfo { Name = "AMD Test Board A" })
                ?.GfxArch
        );
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersThePciAddressWhenThereIsNoBoardName()
    {
        // Linux KFD nodes carry a PCI address but no board name. An explicit preference must win even
        // when another device reports more compute units and more memory.
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                PciAddress = "0000:0a:00.0",
                Source = "kfd",
            },
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                PciAddress = "0000:0b:00.0",
                Source = "kfd",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 16UL * Size.GiB,
                PciAddress = "0000:0a:00.0",
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 8UL * Size.GiB,
                PciAddress = "0000:0b:00.0",
            },
        ];

        Assert.AreEqual(
            "gfx1201",
            RocmPackageHelper
                .ChooseDriverDevice(
                    devices,
                    adapters,
                    new GpuInfo { Name = "AMD Test Adapter B", PciAddress = "0000:0b:00.0" }
                )
                ?.GfxArch
        );
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersTheMostMemoryWithoutAPreference()
    {
        // Video memory is the primary capability signal for diffusion workloads. The device with more
        // memory must win even when the other reports more compute units.
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                PciAddress = "0000:0a:00.0",
                Source = "kfd",
            },
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                PciAddress = "0000:0b:00.0",
                Source = "kfd",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 8UL * Size.GiB,
                PciAddress = "0000:0a:00.0",
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 16UL * Size.GiB,
                PciAddress = "0000:0b:00.0",
            },
        ];

        Assert.AreEqual("gfx1201", RocmPackageHelper.ChooseDriverDevice(devices, adapters, null)?.GfxArch);
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersTheMostMemoryWhenMatchedByBoardName()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                BoardName = "AMD Test Board A",
                Source = "opencl",
            },
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                BoardName = "AMD Test Board B",
                Source = "opencl",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Board A",
                MemoryBytes = 8UL * Size.GiB,
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Board B",
                MemoryBytes = 16UL * Size.GiB,
            },
        ];

        Assert.AreEqual("gfx1201", RocmPackageHelper.ChooseDriverDevice(devices, adapters, null)?.GfxArch);
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersTheMostComputeWhenMemoryTies()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1036",
                DeviceIndex = 0,
                ComputeUnits = 2,
                BoardName = "AMD Test Integrated",
                Source = "opencl",
            },
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 1,
                ComputeUnits = 96,
                BoardName = "AMD Test Discrete",
                Source = "opencl",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Integrated",
                MemoryBytes = 4UL * Size.GiB,
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Discrete",
                MemoryBytes = 4UL * Size.GiB,
            },
        ];

        Assert.AreEqual("gfx1100", RocmPackageHelper.ChooseDriverDevice(devices, adapters, null)?.GfxArch);
    }

    [TestMethod]
    public void ChooseDriverDevice_IsDeterministicWhenComputeTies()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                Source = "opencl",
            },
            new()
            {
                GfxArch = "gfx1200",
                DeviceIndex = 0,
                ComputeUnits = 32,
                Source = "opencl",
            },
        ];

        Assert.AreEqual("gfx1200", RocmPackageHelper.ChooseDriverDevice(devices, [], null)?.GfxArch);
        Assert.AreEqual(0, RocmPackageHelper.ChooseDriverDevice(devices, [], null)?.DeviceIndex);
    }

    [TestMethod]
    public void ChooseDriverDevice_FallsBackToComputeWhenTheNameDoesNotPair()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                BoardName = "AMD Test Board",
                Source = "kfd",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "OEM Description",
                MemoryBytes = 8UL * Size.GiB,
            },
        ];

        Assert.AreEqual(
            "gfx1100",
            RocmPackageHelper
                .ChooseDriverDevice(devices, adapters, new GpuInfo { Name = "OEM Description" })
                ?.GfxArch
        );
    }

    [TestMethod]
    public void ResolveAdapterForDevice_PairsTheAdapterByPciAddressBeforeName()
    {
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 8UL * Size.GiB,
                PciAddress = "0000:0a:00.0",
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 16UL * Size.GiB,
                PciAddress = "0000:0b:00.0",
            },
        ];
        RocmDetectedDevice device = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            PciAddress = "0000:0b:00.0",
            Source = "kfd",
        };

        Assert.AreEqual(
            "AMD Test Adapter B",
            RocmPackageHelper.ResolveAdapterForDevice(adapters, adapters, null, device)?.Name
        );
    }

    [TestMethod]
    public void ResolveAdapterForDevice_ReturnsThePciMatchOverTheUserPreference()
    {
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 16UL * Size.GiB,
                PciAddress = "0000:0a:00.0",
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 8UL * Size.GiB,
                PciAddress = "0000:0b:00.0",
            },
        ];
        RocmDetectedDevice device = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            PciAddress = "0000:0b:00.0",
            Source = "kfd",
        };

        Assert.AreEqual(
            "AMD Test Adapter B",
            RocmPackageHelper.ResolveAdapterForDevice(adapters, adapters, adapters[0], device)?.Name
        );
    }

    [TestMethod]
    public void ResolveAdapterForDevice_PairsTheAdapterByBoardName()
    {
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 8UL * Size.GiB,
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 16UL * Size.GiB,
            },
        ];
        RocmDetectedDevice device = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            BoardName = "AMD Test Adapter B",
            Source = "opencl",
        };

        Assert.AreEqual(
            "AMD Test Adapter B",
            RocmPackageHelper.ResolveAdapterForDevice(adapters, adapters, null, device)?.Name
        );
    }

    [TestMethod]
    public void ResolveAdapterForDevice_FallsBackToThePreferenceThenToPosition()
    {
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "NVIDIA Test Adapter",
                MemoryBytes = 16UL * Size.GiB,
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter A",
                MemoryBytes = 8UL * Size.GiB,
            },
            new()
            {
                Index = 2,
                Name = "AMD Test Adapter B",
                MemoryBytes = 16UL * Size.GiB,
            },
        ];
        GpuInfo[] amdAdapters = [adapters[1], adapters[2]];
        RocmDetectedDevice unnamed = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 0,
            ComputeUnits = 32,
            Source = "kfd",
        };

        // No board name, but a preference is set.
        Assert.AreEqual(
            "AMD Test Adapter B",
            RocmPackageHelper.ResolveAdapterForDevice(amdAdapters, amdAdapters, amdAdapters[1], unnamed)?.Name
        );

        // Neither, so the first supported adapter stands in. It is deliberately not chosen by device index:
        // that index belongs to the driver's list, not to the adapters.
        Assert.AreEqual(
            "AMD Test Adapter A",
            RocmPackageHelper.ResolveAdapterForDevice(amdAdapters, amdAdapters, null, unnamed)?.Name
        );
    }

    [DataTestMethod]
    [DataRow("gfx902", true)]
    [DataRow("gfx909", true)]
    [DataRow("gfx90c", true)]
    [DataRow("gfx1036", true)]
    [DataRow("gfx1037", true)]
    [DataRow(" gfx1036 ", true)]
    [DataRow("gfx1103", false)]
    [DataRow("gfx1201", false)]
    [DataRow("gfx1300", false)]
    [DataRow(null, false)]
    [DataRow("AMD Test Name", false)]
    public void RocmSupport_WeakIntegratedArchitectures_AreRefused(string? gfxArch, bool expected)
    {
        Assert.AreEqual(expected, RocmSupport.IsWeakIntegratedArchitecture(gfxArch));
    }

    [TestMethod]
    public void GetRocmCapableDevices_DropsTheWeakIntegratedPart_AndKeepsTheDiscreteCard()
    {
        RocmDetectedDevice weak = new()
        {
            GfxArch = "gfx1036",
            DeviceIndex = 0,
            ComputeUnits = 2,
            BoardName = "AMD Test Integrated",
            Source = "opencl",
        };
        RocmDetectedDevice discrete = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            BoardName = "AMD Test Discrete",
            Source = "opencl",
        };

        // Combined: the discrete card is the only candidate, so selection cannot land on the APU.
        var combined = RocmPackageHelper.GetRocmCapableDevices([weak, discrete]);
        Assert.AreEqual(1, combined.Count);
        Assert.AreEqual("gfx1201", combined[0].GfxArch);

        // Alone: nothing is left to install for, which is what forces the refusal.
        Assert.AreEqual(0, RocmPackageHelper.GetRocmCapableDevices([weak]).Count);
    }

    [TestMethod]
    public void ResolveAdapterForDevice_PrefersTheBoardName_WhenTwoAdaptersShareIt()
    {
        // The board is listed twice, with a different adapter between the entries. The device reports the
        // board name and a driver index that would otherwise point at the middle entry.
        GpuInfo[] amdAdapters =
        [
            new()
            {
                Index = 1,
                Name = "AMD Test Board",
                MemoryBytes = 16UL * Size.GiB,
            },
            new()
            {
                Index = 4,
                Name = "AMD Test Other",
                MemoryBytes = 8UL * Size.GiB,
            },
            new()
            {
                Index = 5,
                Name = "AMD Test Board",
                MemoryBytes = 16UL * Size.GiB,
            },
        ];
        RocmDetectedDevice device = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            BoardName = "AMD Test Board",
            Source = "opencl",
        };

        Assert.AreEqual(
            "AMD Test Board",
            RocmPackageHelper.ResolveAdapterForDevice(amdAdapters, amdAdapters, null, device)?.Name
        );

        // The preference still wins among the matching entries.
        Assert.AreEqual(
            5,
            RocmPackageHelper.ResolveAdapterForDevice(amdAdapters, amdAdapters, amdAdapters[2], device)?.Index
        );
    }

    [DataTestMethod]
    [DataRow("AMD Test Board", "AMD Test Board", true)]
    [DataRow("AMD Test Board", "amd test board", true)]
    [DataRow("AMD Test Board", "AMD Test Other", false)]
    [DataRow("AMD Test Board", "OEM [Test Board]", false)]
    [DataRow(null, "AMD Test Board", false)]
    [DataRow("AMD Test Board", null, false)]
    public void BoardNamesMatch_PairsOnlyTheSameBoard(string? boardName, string? adapterName, bool expected)
    {
        // One implementation, used by the ROCm helper and the hardware helpers alike.
        Assert.AreEqual(expected, RocmSupport.BoardNamesMatch(boardName, adapterName));
    }
}
