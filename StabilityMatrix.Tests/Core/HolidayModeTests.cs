using StabilityMatrix.Core.Models.Settings;

namespace StabilityMatrix.Tests.Core;

[TestClass]
public class HolidayModeTests
{
    [DataTestMethod]
    [DataRow("2026-11-30", false)]
    [DataRow("2026-12-01", true)]
    [DataRow("2026-12-31", true)]
    [DataRow("2027-01-15", true)]
    [DataRow("2027-01-16", false)]
    [DataRow("2027-12-15", true)]
    public void Automatic_RunsFromDecemberToMidJanuary(string date, bool expected)
    {
        Assert.AreEqual(expected, HolidayMode.Automatic.IsActiveOn(DateTimeOffset.Parse(date)));
    }
}
