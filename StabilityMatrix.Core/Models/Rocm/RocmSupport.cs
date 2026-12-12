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

    // Used to exclude modern gfxarches from AOTriton activation EnVar as AOTriton does not currently support them.
    // This is a temporary measure until AOTriton adds support for these architectures.
    private static readonly HashSet<string> AotritonExperimentalExcludedArchitectures =
    [
        "gfx1152",
        "gfx1153",
    ];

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
        return TryGetCanonicalArchitecture(gfxArch) is not null;
    }

    public static bool IsModernArchitecture(string? gfxArch)
    {
        return gfxArch?.StartsWith("gfx110", StringComparison.OrdinalIgnoreCase) == true
            || gfxArch?.StartsWith("gfx115", StringComparison.OrdinalIgnoreCase) == true
            || gfxArch?.StartsWith("gfx120", StringComparison.OrdinalIgnoreCase) == true;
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
    /// True for targets that ship fused SDPA kernels, which on ROCm means the target has an AOTriton
    /// image: RDNA3, RDNA3.5, RDNA4 and CDNA2 or newer. gfx908 and the GCN/RDNA1/RDNA2 targets have
    /// no fused kernels and fall back to the math backend.
    /// </summary>
    public static bool SupportsFusedSdpa(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);
        return canonicalArch is not null
            && (IsModernArchitecture(canonicalArch) || canonicalArch is "gfx90a" or "gfx942" or "gfx950");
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
    /// True for targets AMD publishes device code for on its stable feed. The stable feed carries
    /// gfx908 and newer, so Vega resolves through the nightly feed instead, and an architecture the
    /// helper could not resolve is not claimed to be published.
    /// </summary>
    public static bool IsPublishedOnAmdStableFeed(string? gfxArch)
    {
        var canonicalArch = TryGetCanonicalArchitecture(gfxArch);

        return canonicalArch is not null && !UsesNightlyMultiArchPythonPackageIndex(canonicalArch);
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

    /// <summary>
    /// Integrated GPUs AMD never shipped a usable ROCm path for: the Vega iGPUs and the two-compute-unit
    /// RDNA2 parts (Radeon Graphics 2 CU, Radeon 610M). They are detected and named like any other device,
    /// but there is no point installing device code for them, so they are refused rather than attempted.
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
    /// Compares a driver board name with an adapter name: normalised containment in either direction, so a
    /// board pairs with itself and nothing else. Vendor words alone never pair two boards, and lspci's extra
    /// tokens simply fail to pair, which leaves the caller to fall back to position.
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
    /// True for an architecture this build carries feature knowledge about, which is what decides the
    /// environment defaults, the AOTriton list and the index choice. An unknown architecture is not
    /// rejected, it simply takes the conservative path and is reported as unverified.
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
