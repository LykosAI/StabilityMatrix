using System.Globalization;
using System.Text.RegularExpressions;
using StabilityMatrix.Core.Helper.HardwareInfo;

namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// Centralizes ROCm support and architecture policy so hardware detection, package selection,
/// installation, and shared launch decisions use the same support map.
/// </summary>
public static partial class RocmSupport
{
    public const string StableMultiArchPythonPackageIndexUrl = "https://stable.repo.amd.com/rocm/whl-next/";
    public const string NightlyMultiArchPythonPackageIndexUrl = "https://nightly.repo.amd.com/rocm/whl-next/";

    // Targets confirmed to have no usable AOTriton image. Add a target here until its kernels ship.
    private static readonly HashSet<string> AotritonExperimentalExcludedArchitectures = [];

    /// <summary>
    /// System-level ROCm/HIP SDK variables that conflict with the self-contained pip ROCm SDK the
    /// helper manages. They are removed from helper-managed child environments so a stale system
    /// ROCm or HIP SDK install cannot shadow the venv toolchain or its compiled extensions.
    /// </summary>
    public static readonly string[] ConflictingRocmEnvironmentVariables =
    [
        "ROCM_PATH",
        "ROCM_HOME",
        "HIP_PATH",
        "ROCM_DIR",
        "HIP_DIR",
    ];

    public static bool IsSupportedGpu(GpuInfo? gpu)
    {
        if (gpu is null || !gpu.IsAmd || string.IsNullOrWhiteSpace(gpu.Name))
            return false;

        return IsSupportedArchitecture(gpu.GetAmdGfxArch());
    }

    public static bool IsSupportedArchitecture(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);
        return canonicalArch is not null && !IsPreVegaArchitecture(canonicalArch);
    }

    public static bool IsModernArchitecture(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);
        if (canonicalArch is null || IsWeakIntegratedArchitecture(canonicalArch))
            return false;

        if (canonicalArch is "gfx90a" or "gfx942" or "gfx950")
            return true;

        return TryParseGfxValue(canonicalArch) is >= 0x1100;
    }

    public static bool SupportsAotritonExperimental(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);
        return canonicalArch is not null
            && IsModernArchitecture(canonicalArch)
            && !AotritonExperimentalExcludedArchitectures.Contains(canonicalArch);
    }

    public static bool IsLegacyArchitecture(string? gfxArch)
    {
        return IsSupportedArchitecture(gfxArch) && !IsModernArchitecture(gfxArch);
    }

    public static bool PreferLegacyAttentionFallback(string? gfxArch)
    {
        return IsLegacyArchitecture(gfxArch);
    }

    /// <summary>
    /// True for targets that ship fused SDPA kernels: modern architectures with an AOTriton image.
    /// </summary>
    public static bool SupportsFusedSdpa(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);
        return canonicalArch is not null
            && IsModernArchitecture(canonicalArch)
            && !AotritonExperimentalExcludedArchitectures.Contains(canonicalArch);
    }

    /// <summary>
    /// True when the target has no fused SDPA kernels and the math backend has to be forced.
    /// </summary>
    public static bool PreferMathSdpaFallback(string? gfxArch) =>
        IsSupportedArchitecture(gfxArch) && !SupportsFusedSdpa(gfxArch);

    public static bool UsesNightlyMultiArchPythonPackageIndex(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);
        // TheRock currently publishes Vega multi-arch device packages on the nightly feed but not the stable one.
        return canonicalArch is "gfx900" or "gfx906";
    }

    /// <summary>
    /// True for known targets AMD publishes device code for on its stable feed. The stable feed
    /// carries gfx908 and newer, so Vega resolves through the nightly feed instead, and an
    /// architecture this build does not know is not claimed to be published.
    /// </summary>
    public static bool IsPublishedOnAmdStableFeed(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);

        return canonicalArch is not null
            && IsKnownArchitecture(canonicalArch)
            && !UsesNightlyMultiArchPythonPackageIndex(canonicalArch);
    }

    /// <summary>
    /// Normalised ISA target for any well-formed gfx name. A card from a family this build has no
    /// knowledge of is still identified, because the driver is the authority on which architecture is
    /// present; whether AMD publishes device code for it is decided when the install resolves its packages.
    /// </summary>
    public static string? TryGetCanonicalArchitecture(string? gfxArch)
    {
        if (string.IsNullOrWhiteSpace(gfxArch))
            return null;

        var normalizedArch = gfxArch.Trim().ToLowerInvariant();
        return GfxArchPattern().IsMatch(normalizedArch) ? normalizedArch : null;
    }

    [GeneratedRegex(@"^gfx[0-9a-f]{3,4}$")]
    private static partial Regex GfxArchPattern();

    [GeneratedRegex(
        @"^(?:([0-9a-fA-F]{4}):)?([0-9a-fA-F]{2}):([0-9a-fA-F]{2})\.([0-7])$",
        RegexOptions.Compiled
    )]
    private static partial Regex PciAddressPattern();

    /// <summary>Normalises a PCI slot to the canonical <c>dddd:bb:dd.f</c> form.</summary>
    public static string? TryGetCanonicalPciAddress(string? pciAddress)
    {
        if (string.IsNullOrWhiteSpace(pciAddress))
        {
            return null;
        }

        var match = PciAddressPattern().Match(pciAddress.Trim());
        if (!match.Success)
        {
            return null;
        }

        var domain = match.Groups[1].Success ? match.Groups[1].Value : "0000";
        return $"{domain.ToLowerInvariant()}:{match.Groups[2].Value.ToLowerInvariant()}:{match.Groups[3].Value.ToLowerInvariant()}.{match.Groups[4].Value}";
    }

    /// <summary>Formats a KFD <c>location_id</c> and PCI domain as a canonical PCI address.</summary>
    internal static string? FormatPciAddress(int locationId, int domain)
    {
        if (locationId < 0 || domain is < 0 or > 0xffff)
        {
            return null;
        }

        var bus = (locationId >> 8) & 0xff;
        var device = (locationId >> 3) & 0x1f;
        var function = locationId & 0x7;
        return $"{domain:x4}:{bus:x2}:{device:x2}.{function:x}";
    }

    public static bool PciAddressesMatch(string? left, string? right)
    {
        var normalizedLeft = TryGetCanonicalPciAddress(left);
        return normalizedLeft is not null
            && string.Equals(
                normalizedLeft,
                TryGetCanonicalPciAddress(right),
                StringComparison.OrdinalIgnoreCase
            );
    }

    private static int? TryParseGfxValue(string canonicalArch)
    {
        return int.TryParse(
            canonicalArch.AsSpan(3),
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out var value
        )
            ? value
            : null;
    }

    /// <summary>
    /// Weak integrated GPUs refused by Stability Matrix policy: the Vega iGPUs and the two-compute-unit
    /// RDNA2 parts (Radeon Graphics 2 CU, Radeon 610M). ROCm publishes builds for some of these targets,
    /// but their compute and memory are too limited to be practical, so they are refused rather than attempted.
    /// A machine that also has a discrete card defers to that card instead.
    /// </summary>
    public static bool IsWeakIntegratedArchitecture(string? gfxArch)
    {
        return TryGetCanonicalArchitecture(gfxArch) switch
        {
            "gfx902" or "gfx909" or "gfx90c" or "gfx1036" or "gfx1037" => true,
            _ => false,
        };
    }

    /// <summary>
    /// Pre-Vega parts (gfx8xx and older) are not supported by ROCm.
    /// </summary>
    public static bool IsPreVegaArchitecture(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);
        return canonicalArch is not null && TryParseGfxValue(canonicalArch) is < 0x900;
    }

    /// <summary>
    /// Compares a driver board name with an adapter name by normalised alphanumeric containment in either
    /// direction. This is a loose pairing: a vendor word or a partial name can match more than one adapter,
    /// so callers treat multiple matches as ambiguous rather than assuming a unique board.
    /// </summary>
    public static bool BoardNamesMatch(string? boardName, string? adapterName)
    {
        static string Normalize(string value) =>
            new(value.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

        if (string.IsNullOrWhiteSpace(boardName) || string.IsNullOrWhiteSpace(adapterName))
        {
            return false;
        }

        var board = Normalize(boardName);
        var adapter = Normalize(adapterName);
        if (board.Length == 0 || adapter.Length == 0)
        {
            return false;
        }

        return board.Contains(adapter, StringComparison.Ordinal)
            || adapter.Contains(board, StringComparison.Ordinal);
    }

    /// <summary>
    /// True for an architecture this build carries explicit knowledge about, used for stable-feed and
    /// targeted feature decisions. Unknown architectures are still accepted from the driver and use the
    /// modern or legacy lineage defaults instead.
    /// </summary>
    public static bool IsKnownArchitecture(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);

        return canonicalArch
                is "gfx900"
                    or "gfx906"
                    or "gfx908"
                    or "gfx90a"
                    or "gfx942"
                    or "gfx950"
                    or "gfx1150"
                    or "gfx1151"
                    or "gfx1152"
                    or "gfx1153"
            || canonicalArch?.StartsWith("gfx101", StringComparison.Ordinal) is true
            || canonicalArch?.StartsWith("gfx103", StringComparison.Ordinal) is true
            || canonicalArch?.StartsWith("gfx110", StringComparison.Ordinal) is true
            || canonicalArch?.StartsWith("gfx120", StringComparison.Ordinal) is true;
    }

    public static string? TryGetMultiArchDeviceExtra(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);
        return canonicalArch is null ? null : $"device-{canonicalArch}";
    }

    /// <summary>URL of the index a target resolves torch from.</summary>
    public static string GetIndexUrl(RocmIndexKind kind) =>
        kind switch
        {
            RocmIndexKind.AmdStable => StableMultiArchPythonPackageIndexUrl,
            RocmIndexKind.AmdNightly => NightlyMultiArchPythonPackageIndexUrl,
            RocmIndexKind.PyTorchRocm72 => "https://download.pytorch.org/whl/rocm7.2",
            RocmIndexKind.PyTorchRocm714 => "https://download.pytorch.org/whl/rocm7.14",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown ROCm index kind."),
        };

    /// <summary>
    /// Resolves everything an install needs: the index to use, whether per-architecture
    /// device packages apply, and whether torch has to be paired with torchvision by the helper.
    /// </summary>
    public static RocmInstallTarget ResolveTarget(string? gfxArch, RocmIndexKind? indexOverride = null)
    {
        // Vega is only published on AMD's nightly feed. Every other target uses stable unless the package
        // profile pins a specific index.
        var indexKind = indexOverride
            ?? (
                UsesNightlyMultiArchPythonPackageIndex(gfxArch)
                    ? RocmIndexKind.AmdNightly
                    : RocmIndexKind.AmdStable
            );
        var usesAmdIndex = indexKind is RocmIndexKind.AmdStable or RocmIndexKind.AmdNightly;

        return new RocmInstallTarget
        {
            IndexKind = indexKind,
            IndexUrl = GetIndexUrl(indexKind),
            // AMD's feeds publish per-architecture device packages for both win_amd64 and linux_x86_64.
            // The upstream PyTorch includes GPU libraries for all supported device architectures.
            DeviceExtra = usesAmdIndex ? TryGetMultiArchDeviceExtra(gfxArch) : null,
            SupportsDeviceExtras = usesAmdIndex,
            SupportsSdkDevel = usesAmdIndex,
        };
    }
}
