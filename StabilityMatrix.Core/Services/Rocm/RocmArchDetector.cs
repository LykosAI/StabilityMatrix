using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using NLog;

namespace StabilityMatrix.Core.Services.Rocm;

/// <summary>
/// One AMD GPU as the driver reports it, independent of the platform it was found on.
/// </summary>
internal sealed record RocmDetectedDevice
{
    public required string GfxArch { get; init; }

    /// <summary>
    /// ROCm device index: the position among AMD devices in the order the runtime enumerates them. KFD
    /// node order on Linux, OpenCL device order on Windows.
    /// </summary>
    public required int DeviceIndex { get; init; }

    /// <summary>
    /// Ordering hint used to tell a discrete card from an APU. Raw <c>simd_count</c> on Linux and raw
    /// <c>CL_DEVICE_MAX_COMPUTE_UNITS</c> on Windows, so it is only ever compared within one platform.
    /// </summary>
    public required int ComputeUnits { get; init; }

    /// <summary>Board name the driver reports, when it reports one.</summary>
    public string? BoardName { get; init; }

    /// <summary>Where the answer came from: <c>kfd</c> or <c>opencl</c>.</summary>
    public required string Source { get; init; }
}

/// <summary>
/// Reads the GPUs the driver reports, so no ROCm userspace and no marketing-name table is involved.
/// Linux asks the amdgpu kernel module through the KFD topology; Windows asks the Adrenalin driver
/// through OpenCL, whose device name is the ISA target itself. Both paths are read-only and return an
/// empty list rather than throwing, which leaves the adapter-name table as the fallback either way.
/// </summary>
internal static partial class RocmArchDetector
{
    private const string KfdNodesPath = "/sys/class/kfd/kfd/topology/nodes";

    private const uint ClDeviceTypeAll = 0xFFFFFFFF;
    private const uint ClDeviceMaxComputeUnits = 0x1002;
    private const uint ClDeviceName = 0x102B;
    private const uint ClDeviceBoardNameAmd = 0x4038;

    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private static readonly object Gate = new();
    private static IReadOnlyList<RocmDetectedDevice>? cached;

    /// <summary>GPUs the driver reports, in enumeration order. Empty when no driver answers.</summary>
    internal static IReadOnlyList<RocmDetectedDevice> Devices
    {
        get
        {
            if (cached is { } existing)
            {
                return existing;
            }

            lock (Gate)
            {
                return cached ??= Detect();
            }
        }
    }

    /// <summary>Forces the next access to ask the driver again.</summary>
    internal static void ResetCache()
    {
        lock (Gate)
        {
            cached = null;
        }
    }

    private static IReadOnlyList<RocmDetectedDevice> Detect()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return DetectFromKfd();
            }

            if (OperatingSystem.IsWindows())
            {
                return DetectFromOpenCl();
            }

            return [];
        }
        catch (Exception exception)
        {
            Logger.Warn(
                exception,
                "Failed to read the GPU architecture from the driver; falling back to adapter names."
            );
            return [];
        }
    }

    /// <summary>
    /// GPUs the amdgpu kernel module exports. Node ids ascend with PCI topology, so they are sorted
    /// numerically rather than by directory name. The device index counts GPU nodes only, because that is
    /// what the runtime exposes.
    /// </summary>
    private static IReadOnlyList<RocmDetectedDevice> DetectFromKfd()
    {
        if (!Directory.Exists(KfdNodesPath))
        {
            return [];
        }

        List<RocmDetectedDevice> devices = [];

        var nodePaths = Directory
            .EnumerateDirectories(KfdNodesPath)
            .OrderBy(path => int.TryParse(Path.GetFileName(path), out var node) ? node : int.MaxValue);

        foreach (var nodePath in nodePaths)
        {
            var propertiesPath = Path.Combine(nodePath, "properties");
            if (!File.Exists(propertiesPath))
            {
                continue;
            }

            var device = TryParseNode(File.ReadAllText(propertiesPath), devices.Count);
            if (device is not null)
            {
                devices.Add(device);
            }
        }

        return devices;
    }

    /// <summary>
    /// GPUs the display driver exposes through OpenCL, filtered to AMD. The name is the ISA target, so no
    /// table is consulted. A driver installed without its OpenCL component answers
    /// <c>CL_PLATFORM_NOT_FOUND_KHR</c> and this returns nothing.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<RocmDetectedDevice> DetectFromOpenCl()
    {
        var platforms = TryGetPlatformIds();
        if (platforms is null)
        {
            return [];
        }

        List<RocmDetectedDevice> devices = [];

        foreach (var platform in platforms)
        {
            try
            {
                foreach (var device in TryGetDeviceIds(platform))
                {
                    try
                    {
                        // The ISA name is the only reliable filter: AMD's Windows OpenCL reports
                        // CL_DEVICE_VENDOR_ID as 0 on some driver builds, so requiring 0x1002 would
                        // discard the card it is meant to find.
                        var gfxArch = NormalizeGfxName(TryGetDeviceInfoString(device, ClDeviceName));
                        if (gfxArch is null)
                        {
                            continue;
                        }

                        devices.Add(
                            new RocmDetectedDevice
                            {
                                GfxArch = gfxArch,
                                DeviceIndex = devices.Count,
                                ComputeUnits = (int)TryGetDeviceInfoUInt(device, ClDeviceMaxComputeUnits),
                                BoardName = TryGetDeviceInfoString(device, ClDeviceBoardNameAmd),
                                Source = "opencl",
                            }
                        );
                    }
                    catch (Exception exception)
                    {
                        Logger.Debug(exception, "Skipping an OpenCL device that could not be queried.");
                    }
                    finally
                    {
                        ReleaseDevice(device);
                    }
                }
            }
            catch (Exception exception)
            {
                Logger.Debug(exception, "Skipping an OpenCL platform that could not be enumerated.");
            }
        }

        Logger.Info(
            "OpenCL reported {Count} AMD device(s) from {Platforms} platform(s): {Devices}",
            devices.Count,
            platforms.Length,
            string.Join(
                ", ",
                devices.Select(device =>
                    $"{device.GfxArch} ({device.ComputeUnits} units, {device.BoardName ?? "no board name"})"
                )
            )
        );

        return devices;
    }

    /// <summary>
    /// Accepts only a bare ISA target reported by the driver, so a device name carrying marketing text or
    /// a driver that reports something unexpected cannot inject an architecture.
    /// </summary>
    internal static string? NormalizeGfxName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return null;
        }

        var name = deviceName.Trim().ToLowerInvariant();
        return GfxNamePattern().IsMatch(name) ? name : null;
    }

    [GeneratedRegex(@"^gfx[0-9a-f]{3,4}$")]
    private static partial Regex GfxNamePattern();

    [SupportedOSPlatform("windows")]
    private static IntPtr[]? TryGetPlatformIds()
    {
        // -1001 is CL_PLATFORM_NOT_FOUND_KHR: the ICD loader is present but no driver registered one.
        if (OpenCl.clGetPlatformIDs(0, null, out var count) != 0 || count == 0)
        {
            return null;
        }

        var platforms = new IntPtr[count];
        return OpenCl.clGetPlatformIDs(count, platforms, out _) == 0 ? platforms : null;
    }

    [SupportedOSPlatform("windows")]
    private static IntPtr[] TryGetDeviceIds(IntPtr platform)
    {
        if (OpenCl.clGetDeviceIDs(platform, ClDeviceTypeAll, 0, null, out var count) != 0 || count == 0)
        {
            return [];
        }

        var devices = new IntPtr[count];
        return OpenCl.clGetDeviceIDs(platform, ClDeviceTypeAll, count, devices, out var fetched) == 0
            ? devices[..(int)fetched]
            : [];
    }

    [SupportedOSPlatform("windows")]
    private static string? TryGetDeviceInfoString(IntPtr device, uint paramName)
    {
        if (OpenCl.clGetDeviceInfo(device, paramName, IntPtr.Zero, null, out var size) != 0 || size <= 1)
        {
            return null;
        }

        var buffer = new byte[(int)size];
        if (OpenCl.clGetDeviceInfo(device, paramName, size, buffer, out _) != 0)
        {
            return null;
        }

        var length = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, length < 0 ? buffer.Length : length).Trim();
    }

    [SupportedOSPlatform("windows")]
    private static uint TryGetDeviceInfoUInt(IntPtr device, uint paramName)
    {
        var buffer = new byte[sizeof(uint)];
        return OpenCl.clGetDeviceInfo(device, paramName, buffer.Length, buffer, out _) == 0
            ? BitConverter.ToUInt32(buffer, 0)
            : 0;
    }

    /// <summary>
    /// Decodes one KFD node's properties text, or returns null for CPU nodes and unparsable nodes.
    /// </summary>
    internal static RocmDetectedDevice? TryParseNode(string properties, int deviceIndex)
    {
        Dictionary<string, int> values = new(StringComparer.Ordinal);

        foreach (var line in properties.Split('\n'))
        {
            var parts = line.Split(
                ' ',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            );
            if (parts.Length == 2 && int.TryParse(parts[1], out var value))
            {
                values[parts[0]] = value;
            }
        }

        // CPU nodes carry simd_count 0 and no target version.
        if (!values.TryGetValue("simd_count", out var simdCount) || simdCount == 0)
        {
            return null;
        }

        if (!values.TryGetValue("gfx_target_version", out var targetVersion) || targetVersion == 0)
        {
            return null;
        }

        return new RocmDetectedDevice
        {
            GfxArch = FormatGfxTarget(targetVersion),
            DeviceIndex = deviceIndex,
            ComputeUnits = simdCount,
            Source = "kfd",
        };
    }

    /// <summary>
    /// Picks the device an install should target when the user has no preference: the one with the most
    /// compute. An APU reports a handful of units, a discrete card reports tens to hundreds, and driver
    /// enumeration order is not a reliable indicator of which is which.
    /// </summary>
    internal static RocmDetectedDevice? SelectPreferred(IReadOnlyList<RocmDetectedDevice> devices) =>
        devices
            .OrderByDescending(device => device.ComputeUnits)
            .ThenBy(device => device.DeviceIndex)
            .FirstOrDefault();

    /// <summary>
    /// Decodes the KFD <c>gfx_target_version</c> integer into its ISA name: 110000 to gfx1100,
    /// 120001 to gfx1201, 100300 to gfx1030, 110500 to gfx1150, 90010 to gfx90a. The name is always
    /// major, then minor, then the stepping as a single hex digit, including when the stepping is zero.
    /// </summary>
    internal static string FormatGfxTarget(int gfxTargetVersion)
    {
        var major = gfxTargetVersion / 10000;
        var minor = gfxTargetVersion / 100 % 100;
        var stepping = gfxTargetVersion % 100;

        return $"gfx{major}{minor}{stepping:x}";
    }

    /// <summary>
    /// The Khronos ICD loader the display driver installs. Only touched on Windows: a machine with no AMD
    /// driver still has a loader, it simply has no platform to report.
    /// </summary>
    private static class OpenCl
    {
        private const string Library = "OpenCL.dll";

        [DllImport(Library, ExactSpelling = true)]
        internal static extern int clGetPlatformIDs(
            uint numEntries,
            [Out] IntPtr[]? platforms,
            out uint numPlatforms
        );

        [DllImport(Library, ExactSpelling = true)]
        internal static extern int clGetDeviceIDs(
            IntPtr platform,
            ulong deviceType,
            uint numEntries,
            [Out] IntPtr[]? devices,
            out uint numDevices
        );

        [DllImport(Library, ExactSpelling = true)]
        internal static extern int clGetDeviceInfo(
            IntPtr device,
            uint paramName,
            IntPtr paramValueSize,
            byte[]? paramValue,
            out IntPtr paramValueSizeRet
        );

        [DllImport(Library, ExactSpelling = true)]
        internal static extern int clReleaseDevice(IntPtr device);
    }

    /// <summary>
    /// Best-effort device release. Platforms are not reference counted and have no release call at all,
    /// and a loader older than OpenCL 1.2 has no clReleaseDevice, which must not fail the enumeration.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void ReleaseDevice(IntPtr device)
    {
        try
        {
            OpenCl.clReleaseDevice(device);
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            Logger.Debug(exception, "OpenCL device release is unavailable on this driver.");
        }
    }
}
