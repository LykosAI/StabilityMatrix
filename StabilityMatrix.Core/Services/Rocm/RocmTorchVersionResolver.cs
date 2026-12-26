using System.Globalization;

namespace StabilityMatrix.Core.Services.Rocm;

/// <summary>
/// Version helpers for the ROCm torch trio, including torch and torchvision pairing by ROCm runtime.
/// Torchvision became ABI stable with 0.29 and stopped tracking torch minors, and a declared requirement is
/// a floor that says nothing about the ROCm runtime. These helpers answer what the install flow needs to
/// know about a version list.
/// </summary>
internal static class RocmTorchVersionResolver
{
    /// <summary>Strips a PEP 440 local label (for example <c>+rocm10.1.0</c>).</summary>
    public static string StripLocalVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return string.Empty;

        var plusIndex = version.IndexOf('+');
        return plusIndex < 0 ? version : version[..plusIndex];
    }

    /// <summary>Returns <see langword="true"/> for development releases (for example <c>2.15.0.dev20261006</c>).</summary>
    public static bool IsDevelopmentRelease(string? version) =>
        StripLocalVersion(version).Contains("dev", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for alpha builds such as <c>0.29.0a0</c>. Stable installs skip them; nightly installs may use them.</summary>
    public static bool IsAlphaVersion(string? version)
    {
        var core = StripLocalVersion(version);
        if (string.IsNullOrWhiteSpace(core) || IsDevelopmentRelease(core))
            return false;

        // Cut at the end of the numeric release so only the suffix is left to inspect. An rc in the local
        // label (<c>+rocm10.4.0rc1</c>) is already gone at this point, and pip ignores local labels anyway.
        var end = 0;
        while (end < core.Length && (char.IsDigit(core[end]) || core[end] == '.'))
        {
            end++;
        }

        return core[end..].TrimStart('.').StartsWith('a');
    }

    /// <summary>
    /// Parses the numeric release of a version into a comparable triple, ignoring pre-release and local
    /// segments. Returns <see langword="null"/> when no release segment can be read.
    /// </summary>
    private static (int Major, int Minor, int Patch)? TryGetReleaseTriple(string? version)
    {
        var core = StripLocalVersion(version);
        if (string.IsNullOrWhiteSpace(core))
            return null;

        var parts = new List<int>(3);
        var index = 0;

        while (parts.Count < 3 && index < core.Length)
        {
            var end = index;
            while (end < core.Length && char.IsDigit(core[end]))
            {
                end++;
            }

            if (end == index)
                break;

            if (
                !int.TryParse(core[index..end], NumberStyles.None, CultureInfo.InvariantCulture, out var part)
            )
            {
                return null;
            }

            parts.Add(part);
            index = end;

            if (index < core.Length && core[index] == '.')
            {
                index++;
                continue;
            }

            break;
        }

        if (parts.Count == 0)
            return null;

        return (parts[0], parts.Count > 1 ? parts[1] : 0, parts.Count > 2 ? parts[2] : 0);
    }

    /// <summary>Local label including the plus, for example <c>+rocm10.2.0</c>, or empty when there is none.</summary>
    public static string GetLocalLabel(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return string.Empty;

        var plusIndex = version.IndexOf('+');
        return plusIndex < 0 ? string.Empty : version[plusIndex..];
    }

    /// <summary>
    /// Reduces the local label to the ROCm runtime, dropping a nightly stamp, so <c>+rocm10.2.0a20260917</c>
    /// and <c>+rocm10.2.0</c> both answer <c>10.2.0</c>. Null when the version carries no ROCm label. torch
    /// and torchvision must share it: a mixed pair installs and then fails at first use.
    /// </summary>
    public static string? TryGetRocmRuntimeLabel(string? version)
    {
        var label = GetLocalLabel(version);
        if (label.Length == 0)
            return null;

        var withoutPlus = label[1..];
        const string prefix = "rocm";

        if (!withoutPlus.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var rest = withoutPlus[prefix.Length..];

        // A nightly stamp starts at the first letter ("a20260917"), a release is numeric throughout.
        var cut = rest.IndexOfAny(['a', 'b', 'r']);
        return cut < 0 ? rest : rest[..cut];
    }

    /// <summary>
    /// Picks the torchvision build for <paramref name="torchVersion"/> on the same ROCm runtime, exact label
    /// first so a nightly pairs with its own date stamp, then the newest build. Both are returned with their
    /// labels: pinning a base version alone lets pip choose a build from another runtime.
    /// </summary>
    public static (string Torch, string Torchvision)? SelectPairForTorch(
        string? torchVersion,
        IReadOnlyList<string>? torchvisionVersions,
        bool allowPrerelease = false
    )
    {
        if (string.IsNullOrWhiteSpace(torchVersion) || torchvisionVersions is null)
            return null;

        var runtime = TryGetRocmRuntimeLabel(torchVersion);
        if (runtime is null)
            return null;

        var runtimeMatches = torchvisionVersions
            .Where(version =>
                !string.IsNullOrWhiteSpace(version)
                && string.Equals(TryGetRocmRuntimeLabel(version), runtime, StringComparison.OrdinalIgnoreCase)
            )
            .ToList();

        if (runtimeMatches.Count == 0)
            return null;

        var torchLabel = GetLocalLabel(torchVersion);
        var exactMatches = runtimeMatches
            .Where(version =>
                string.Equals(GetLocalLabel(version), torchLabel, StringComparison.OrdinalIgnoreCase)
            )
            .ToList();

        var pool = exactMatches.Count > 0 ? exactMatches : runtimeMatches;

        // Nightly pairs on its own date stamp and may need an alpha; stable takes the newest final.
        var newest = pool.Where(version => !IsDevelopmentRelease(version))
            .Where(version => allowPrerelease || !IsAlphaVersion(version))
            .OrderByDescending(version => TryGetReleaseTriple(version) ?? (0, 0, 0))
            .FirstOrDefault();

        return newest is null ? null : (torchVersion, newest);
    }
}
