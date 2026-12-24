using System.Text.Json.Serialization;

namespace StabilityMatrix.Core.Models.Settings;

[JsonConverter(typeof(JsonStringEnumConverter<HolidayMode>))]
public enum HolidayMode
{
    Automatic,
    Enabled,
    Disabled,
}

public static class HolidayModeExtensions
{
    /// <summary>
    /// Whether holiday decorations are shown on <paramref name="date"/>. <see cref="HolidayMode.Automatic"/>
    /// shows them from December 1 through January 15.
    /// </summary>
    public static bool IsActiveOn(this HolidayMode mode, DateTimeOffset date) =>
        mode switch
        {
            HolidayMode.Enabled => true,
            HolidayMode.Disabled => false,
            _ => date is { Month: 12 } or { Month: 1, Day: <= 15 },
        };
}
