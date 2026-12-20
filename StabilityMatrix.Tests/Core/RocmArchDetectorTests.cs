using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Core;

/// <summary>
/// Checks driver-based ROCm architecture detection, including KFD node parsing, gfx target decoding, and
/// normalization.
/// </summary>
[TestClass]
public class RocmArchDetectorTests
{
    [TestMethod]
    public void NormalizeGfxName_DelegatesToCanonicalArchitecture()
    {
        Assert.AreEqual("gfx1201", RocmArchDetector.NormalizeGfxName("  GFX1201 "));
        Assert.IsNull(RocmArchDetector.NormalizeGfxName("AMD Test Adapter A"));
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
}
