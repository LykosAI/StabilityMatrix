using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Core;

[TestClass]
public class RocmArchDetectorTests
{
    [DataTestMethod]
    [DataRow("gfx1201", "gfx1201")]
    [DataRow("  gfx1100 ", "gfx1100")]
    [DataRow("GFX1036", "gfx1036")]
    [DataRow("gfx90a", "gfx90a")]
    public void NormalizeGfxName_AcceptsABareIsaTarget(string deviceName, string expected)
    {
        Assert.AreEqual(expected, RocmArchDetector.NormalizeGfxName(deviceName));
    }

    [DataTestMethod]
    [DataRow("AMD Test Adapter A")]
    [DataRow("OEM Test Board [AMD Test Adapter A]")]
    [DataRow("gfx")]
    [DataRow("gfx12zz")]
    [DataRow("gfx12011")]
    [DataRow("")]
    [DataRow(null)]
    public void NormalizeGfxName_RejectsAnythingElse(string? deviceName)
    {
        Assert.IsNull(RocmArchDetector.NormalizeGfxName(deviceName));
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
