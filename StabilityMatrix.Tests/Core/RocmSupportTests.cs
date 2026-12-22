using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models.Rocm;

namespace StabilityMatrix.Tests.Core;

/// <summary>
/// Checks ROCm support helpers for architecture classification, feed capabilities, device extras, PCI addresses,
/// and adapter name matching.
/// </summary>
[TestClass]
public class RocmSupportTests
{
    [DataTestMethod]
    [DataRow("gfx1201", "device-gfx1201")]
    [DataRow("gfx1152", "device-gfx1152")]
    [DataRow("not-a-gpu", null)]
    public void RocmSupport_TryGetMultiArchDeviceExtra_UsesCanonicalTarget(string gfxArch, string? expected)
    {
        Assert.AreEqual(expected, RocmSupport.TryGetMultiArchDeviceExtra(gfxArch));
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

    [DataTestMethod]
    [DataRow("gfx1100", true)]
    [DataRow("gfx1152", true)]
    [DataRow("gfx1201", true)]
    [DataRow("gfx1250", true)]
    [DataRow("gfx1300", true)]
    [DataRow("gfx90a", true)]
    [DataRow("gfx942", true)]
    [DataRow("gfx950", true)]
    [DataRow("gfx900", false)]
    [DataRow("gfx1030", false)]
    [DataRow("gfx1036", false)]
    [DataRow(null, false)]
    public void RocmSupport_IsModernArchitecture_UsesLineageFloors(string? gfxArch, bool expected)
    {
        Assert.AreEqual(expected, RocmSupport.IsModernArchitecture(gfxArch));
    }

    [DataTestMethod]
    [DataRow("gfx1300", false)]
    [DataRow("gfx1100", false)]
    [DataRow("gfx900", true)]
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
    [DataRow("gfx1030", false)]
    [DataRow("gfx909", false)]
    public void RocmSupport_SupportsAotritonExperimental_MatchesModernTargets(string gfxArch, bool expected)
    {
        Assert.AreEqual(expected, RocmSupport.SupportsAotritonExperimental(gfxArch));
    }

    [DataTestMethod]
    [DataRow("gfx1100", true)]
    [DataRow("gfx942", true)]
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
    public void RocmSupport_IsSupportedGpu_ReturnsTrue_ForSupportedAmdGpu()
    {
        var gpu = new GpuInfo { Name = "AMD Radeon RX 9070 XT", MemoryBytes = 16UL * Size.GiB };

        Assert.IsTrue(RocmSupport.IsSupportedGpu(gpu));
    }

    [TestMethod]
    [DataRow("AMD Instinct MI100", "gfx908")]
    [DataRow("AMD Instinct MI210", "gfx90a")]
    public void GpuInfo_GetAmdGfxArch_ResolvesInstinctCdnaTargets(string name, string expected)
    {
        var gpu = new GpuInfo { Name = name };

        Assert.AreEqual(expected, gpu.GetAmdGfxArch());
    }

    [DataTestMethod]
    [DataRow("gfx908", true)]
    [DataRow("gfx90a", false)]
    [DataRow("gfx1030", true)]
    [DataRow("gfx1100", false)]
    [DataRow("gfx1152", false)]
    [DataRow("gfx1300", false)]
    public void RocmSupport_PreferMathSdpaFallback_MatchesAotritonImageList(string arch, bool expectFallback)
    {
        // AOTriton ships images for CDNA2+ and modern RDNA targets. Everything else has no fused
        // SDPA kernels and must be forced onto the math backend.
        Assert.AreEqual(expectFallback, RocmSupport.PreferMathSdpaFallback(arch));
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
    [DataRow("0000:0b:00.8", null)]
    [DataRow("invalid", null)]
    [DataRow(null, null)]
    public void RocmSupport_TryGetCanonicalPciAddress_NormalisesTheSlot(string? address, string? expected)
    {
        Assert.AreEqual(expected, RocmSupport.TryGetCanonicalPciAddress(address));
    }

    [DataTestMethod]
    [DataRow("gfx902", true)]
    [DataRow("gfx909", true)]
    [DataRow("gfx90c", true)]
    [DataRow("gfx1036", true)]
    [DataRow("gfx1037", true)]
    [DataRow("gfx1103", false)]
    [DataRow("gfx1300", false)]
    [DataRow(null, false)]
    public void RocmSupport_WeakIntegratedArchitectures_AreRefused(string? gfxArch, bool expected)
    {
        Assert.AreEqual(expected, RocmSupport.IsWeakIntegratedArchitecture(gfxArch));
    }

    [DataTestMethod]
    [DataRow("gfx803", true)]
    [DataRow("gfx802", true)]
    [DataRow("gfx700", true)]
    [DataRow("gfx900", false)]
    [DataRow("gfx906", false)]
    [DataRow("gfx1030", false)]
    [DataRow("gfx1300", false)]
    [DataRow(null, false)]
    [DataRow("not-a-gpu", false)]
    public void RocmSupport_PreVegaArchitectures_AreRejected(string? gfxArch, bool expected)
    {
        Assert.AreEqual(expected, RocmSupport.IsPreVegaArchitecture(gfxArch));
    }

    [DataTestMethod]
    [DataRow("gfx803", false)]
    [DataRow("gfx802", false)]
    [DataRow("gfx700", false)]
    [DataRow("gfx900", true)]
    [DataRow("gfx906", true)]
    [DataRow("gfx1030", true)]
    [DataRow("gfx1300", true)]
    [DataRow(null, false)]
    [DataRow("not-a-gpu", false)]
    public void RocmSupport_IsSupportedArchitecture_ExcludesPreVegaArchitectures(
        string? gfxArch,
        bool expected
    )
    {
        Assert.AreEqual(expected, RocmSupport.IsSupportedArchitecture(gfxArch));
    }

    [DataTestMethod]
    [DataRow("AMD Test Board", "AMD Test Board", true)]
    [DataRow("AMD Test Board", "amd test board", true)]
    [DataRow("AMD Test Board", "AMD Test Other", false)]
    [DataRow("AMD Test Board", "OEM [Test Board]", false)]
    [DataRow(null, "AMD Test Board", false)]
    [DataRow("AMD Test Board", null, false)]
    public void BoardNamesMatch_RequiresNormalizedContainment(
        string? boardName,
        string? adapterName,
        bool expected
    )
    {
        // One implementation, used by the ROCm helper and the hardware helpers alike.
        Assert.AreEqual(expected, RocmSupport.BoardNamesMatch(boardName, adapterName));
    }
}
