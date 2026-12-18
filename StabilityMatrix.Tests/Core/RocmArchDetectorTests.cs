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
}
