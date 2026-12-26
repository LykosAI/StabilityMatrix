using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.HardwareInfo;

namespace StabilityMatrix.Tests.Core;

[TestClass]
public class HardwareHelperLinuxGpuMemoryTests
{
    // A dump where the prefetchable window is larger than the card's memory, and one where the window
    // is small enough to be mistaken for the memory size.
    private const string LargeWindowDump = """
        03:00.0 VGA compatible controller: Example Vendor Example Device (rev c0)
                Memory at 8000000000 (64-bit, prefetchable) [size=32G]
                Memory at 8800000000 (64-bit, prefetchable) [size=256M]
                Memory at e0000000 (64-bit, prefetchable) [size=2M]
        """;

    private const string SmallWindowDump = """
        03:00.0 VGA compatible controller: Example Vendor Example Device (rev c0)
                Memory at d0000000 (64-bit, prefetchable) [size=256M]
        """;

    [DataTestMethod]
    [DataRow("25753026560", 25753026560UL)]
    [DataRow(" 34208743424\n", 34208743424UL)]
    [DataRow("not a number", 0UL)]
    public void TryParseVramTotal_ReadsTheDriverFigure(string text, ulong expected)
    {
        Assert.AreEqual(expected, HardwareHelper.TryParseVramTotal(text));
    }

    [TestMethod]
    public void TryParseBarApertureBytes_TakesTheLargestWindow()
    {
        Assert.AreEqual(32UL * Size.GiB, HardwareHelper.TryParseBarApertureBytes(LargeWindowDump));
        Assert.AreEqual(256UL * Size.MiB, HardwareHelper.TryParseBarApertureBytes(SmallWindowDump));
    }

    [TestMethod]
    public void TryMatchCardDirectory_MatchesShortAndFullPciSlots()
    {
        (string Path, string? Address)[] cards = [("/sys/class/drm/card0", "0000:0b:00.0")];

        // lspci prints the short form, sysfs carries the domain.
        Assert.AreEqual("/sys/class/drm/card0", HardwareHelper.TryMatchCardDirectory(cards, "0b:00.0"));
        Assert.AreEqual("/sys/class/drm/card0", HardwareHelper.TryMatchCardDirectory(cards, "0000:0b:00.0"));
        Assert.IsNull(HardwareHelper.TryMatchCardDirectory(cards, "03:00.0"));
    }

    [TestMethod]
    public void TryGetVramBytes_PrefersTheDriverFigureOverTheWindow()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("sysfs layout check is Linux only.");
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"sm-drm-{Guid.NewGuid():N}");

        try
        {
            var deviceDirectory = Path.Combine(root, "devices", "0000:03:00.0");
            Directory.CreateDirectory(deviceDirectory);
            File.WriteAllText(Path.Combine(deviceDirectory, "mem_info_vram_total"), "25753026560\n");

            var cardDirectory = Path.Combine(root, "card1");
            Directory.CreateDirectory(cardDirectory);
            Directory.CreateSymbolicLink(
                Path.Combine(cardDirectory, "device"),
                Path.Combine("..", "devices", "0000:03:00.0")
            );

            // A display connector link also lives here and must not be mistaken for a card.
            Directory.CreateDirectory(Path.Combine(root, "card1-DP-1"));

            Assert.AreEqual(25753026560UL, HardwareHelper.TryGetVramBytes("03:00.0", LargeWindowDump, root));
        }
        catch (UnauthorizedAccessException)
        {
            Assert.Inconclusive("Symlinks are not permitted for this user.");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public void TryGetVramBytes_FallsBackToTheWindowWithoutSysfs()
    {
        var missingRoot = Path.Combine(Path.GetTempPath(), $"sm-drm-missing-{Guid.NewGuid():N}");

        Assert.AreEqual(
            32UL * Size.GiB,
            HardwareHelper.TryGetVramBytes("03:00.0", LargeWindowDump, missingRoot)
        );
    }
}
