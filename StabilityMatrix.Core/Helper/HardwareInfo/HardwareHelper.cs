using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Hardware.Info;
using Microsoft.Win32;
using NLog;
using StabilityMatrix.Core.Extensions;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Core.Helper.HardwareInfo;

public static partial class HardwareHelper
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private static IReadOnlyList<GpuInfo>? cachedGpuInfos;
    private static readonly object cachedGpuInfosLock = new();

    private static readonly Lazy<IHardwareInfo> HardwareInfoLazy = new(() =>
        new Hardware.Info.HardwareInfo()
    );

    public static IHardwareInfo HardwareInfo => HardwareInfoLazy.Value;

    private static string RunBashCommand(string command)
    {
        var processInfo = new ProcessStartInfo("bash", "-c \"" + command + "\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };

        var process = Process.Start(processInfo);

        process.WaitForExit();

        var output = process.StandardOutput.ReadToEnd();

        return output;
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<GpuInfo> IterGpuInfoWindows()
    {
        const string gpuRegistryKeyPath =
            @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

        using var baseKey = Registry.LocalMachine.OpenSubKey(gpuRegistryKeyPath);

        if (baseKey == null)
            yield break;

        var gpuIndex = 0;

        foreach (var subKeyName in baseKey.GetSubKeyNames().Where(k => k.StartsWith("0")))
        {
            using var subKey = baseKey.OpenSubKey(subKeyName);
            if (subKey != null)
            {
                yield return new GpuInfo
                {
                    Index = gpuIndex++,
                    Name = subKey.GetValue("DriverDesc")?.ToString(),
                    MemoryBytes = Convert.ToUInt64(subKey.GetValue("HardwareInformation.qwMemorySize")),
                };
            }
        }
    }

    [SupportedOSPlatform("linux")]
    private static IEnumerable<GpuInfo> IterGpuInfoLinux()
    {
        var output = RunBashCommand("lspci | grep -E '(VGA|3D|Display controller)'");
        var gpuLines = output.Split("\n");

        var gpuIndex = 0;

        foreach (var line in gpuLines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var gpuId = line.Split(' ')[0]; // The GPU ID is the first part of the line
            var gpuOutput = RunBashCommand($"lspci -v -s {gpuId}");

            ulong memoryBytes = 0;
            string? name = null;

            // Parse output with regex
            var match = Regex.Match(
                gpuOutput,
                @"(VGA compatible controller|3D controller|Display controller): ([^\n]*)"
            );
            if (match.Success)
            {
                name = match.Groups[2].Value.Trim();
            }

            memoryBytes = TryGetVramBytes(gpuId, gpuOutput);

            yield return new GpuInfo
            {
                Index = gpuIndex++,
                Name = name,
                MemoryBytes = memoryBytes,
                PciAddress = RocmSupport.TryGetCanonicalPciAddress(gpuId),
            };
        }
    }

    private const string DrmClassPath = "/sys/class/drm";

    /// <summary>
    /// VRAM of the card at the given PCI slot, preferring the driver's own figure from sysfs. The PCIe
    /// BAR shown by lspci is an address window rather than VRAM, and cards with a small aperture, such as
    /// 256 MB on a 24 GB card, used to be tiered as Low memory because of it.
    /// </summary>
    internal static ulong TryGetVramBytes(string pciSlot, string? lspciVerbose, string drmRoot = DrmClassPath)
    {
        var fromSysfs = TryReadVramFromSysfs(pciSlot, drmRoot);
        return fromSysfs > 0 ? fromSysfs : TryParseBarApertureBytes(lspciVerbose);
    }

    /// <summary>
    /// Property files a driver may publish in a card's device directory to report its own memory total.
    /// Only amdgpu has one today, and the lookup stays silent for every other driver so the caller falls
    /// back to the aperture rather than treating the card as having no memory.
    /// </summary>
    private static readonly string[] DriverVramPropertyFiles = ["mem_info_vram_total"];

    /// <summary>
    /// Reads a driver-published VRAM total for the card whose device symlink resolves to the given slot.
    /// Returns 0 when the card is bound to no driver that publishes one, the figure is unreadable, or the
    /// slot matches nothing, so callers can fall back instead of treating it as a card with no memory.
    /// </summary>
    internal static ulong TryReadVramFromSysfs(string pciSlot, string drmRoot = DrmClassPath)
    {
        try
        {
            if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(pciSlot))
            {
                return 0;
            }

            if (!Directory.Exists(drmRoot))
            {
                return 0;
            }

            var cards = Directory
                .EnumerateDirectories(drmRoot, "card*")
                .Where(path => Regex.IsMatch(Path.GetFileName(path), @"^card\d+$"))
                .Select(path => (Path: path, Address: TryGetDeviceAddress(path)));

            if (TryMatchCardDirectory(cards, pciSlot) is not { } cardPath)
            {
                return 0;
            }

            foreach (var propertyFile in DriverVramPropertyFiles)
            {
                var vramPath = Path.Combine(cardPath, "device", propertyFile);
                if (!File.Exists(vramPath))
                {
                    continue;
                }

                var bytes = TryParseVramTotal(File.ReadAllText(vramPath));
                if (bytes > 0)
                {
                    return bytes;
                }
            }

            return 0;
        }
        catch (Exception exception)
        {
            Logger.Debug(exception, "Failed to read a driver VRAM figure for PCI slot {Slot}.", pciSlot);
            return 0;
        }
    }

    /// <summary>
    /// Finds the drm card belonging to <paramref name="pciSlot"/>. lspci prints the short form
    /// (<c>03:00.0</c>) while sysfs names the device with its PCI domain (<c>0000:03:00.0</c>), so an
    /// exact match is tried first and a domain-less short form is matched on its suffix after that.
    /// </summary>
    internal static string? TryMatchCardDirectory(
        IEnumerable<(string Path, string? Address)> cards,
        string? pciSlot
    )
    {
        if (string.IsNullOrWhiteSpace(pciSlot))
        {
            return null;
        }

        var slot = pciSlot.Trim();
        var candidates = cards.ToList();

        foreach (var card in candidates)
        {
            if (string.Equals(card.Address, slot, StringComparison.OrdinalIgnoreCase))
            {
                return card.Path;
            }
        }

        foreach (var card in candidates)
        {
            if (
                card.Address is { } address
                && address.EndsWith($":{slot}", StringComparison.OrdinalIgnoreCase)
            )
            {
                return card.Path;
            }
        }

        return null;
    }

    internal static ulong TryParseVramTotal(string? text) =>
        ulong.TryParse(text?.Trim(), out var bytes) ? bytes : 0;

    /// <summary>
    /// Largest prefetchable aperture in the lspci dump, used only when sysfs has no VRAM figure. This is
    /// an address window rather than a memory size, so it is a rough stand-in for older drivers.
    /// </summary>
    internal static ulong TryParseBarApertureBytes(string? lspciVerbose)
    {
        if (string.IsNullOrWhiteSpace(lspciVerbose))
        {
            return 0;
        }

        ulong largest = 0;

        foreach (Match match in Regex.Matches(lspciVerbose, @"prefetchable\) \[size=(\d+)([MG])\]"))
        {
            if (!ulong.TryParse(match.Groups[1].Value, out var size))
            {
                continue;
            }

            var bytes = match.Groups[2].Value == "G" ? size * Size.GiB : size * Size.MiB;
            largest = Math.Max(largest, bytes);
        }

        return largest;
    }

    private static string? TryGetDeviceAddress(string cardPath)
    {
        try
        {
            var target = new DirectoryInfo(Path.Combine(cardPath, "device")).LinkTarget;
            return string.IsNullOrWhiteSpace(target) ? null : Path.GetFileName(target.TrimEnd('/'));
        }
        catch (Exception)
        {
            return null;
        }
    }

    [SupportedOSPlatform("macos")]
    private static IEnumerable<GpuInfo> IterGpuInfoMacos()
    {
        HardwareInfo.RefreshVideoControllerList();

        foreach (var (i, videoController) in HardwareInfo.VideoControllerList.Enumerate())
        {
            var gpuMemoryBytes = 0ul;

            // For arm macs, use the shared system memory
            if (Compat.IsArm)
            {
                gpuMemoryBytes = GetMemoryInfoImplGeneric().TotalPhysicalBytes;
            }

            yield return new GpuInfo
            {
                Index = i,
                Name = videoController.Name,
                MemoryBytes = gpuMemoryBytes,
            };
        }
    }

    /// <summary>
    /// Yields GpuInfo for each GPU in the system.
    /// </summary>
    /// <param name="forceRefresh">If true, refreshes cached GPU info.</param>
    public static IEnumerable<GpuInfo> IterGpuInfo(bool forceRefresh = false)
    {
        // Use cached if available
        if (!forceRefresh && cachedGpuInfos is not null)
        {
            return cachedGpuInfos;
        }

        using var _ = CodeTimer.StartDebug();

        lock (cachedGpuInfosLock)
        {
            if (!forceRefresh && cachedGpuInfos is not null)
            {
                return cachedGpuInfos;
            }

            if (Compat.IsMacOS)
            {
                return cachedGpuInfos = IterGpuInfoMacos().ToList();
            }

            if (Compat.IsLinux || Compat.IsWindows)
            {
                try
                {
                    var smi = IterGpuInfoNvidiaSmi()?.ToList();
                    var fallback = Compat.IsLinux
                        ? IterGpuInfoLinux().ToList()
                        : IterGpuInfoWindows().ToList();

                    if (smi is null)
                    {
                        return cachedGpuInfos = fallback;
                    }

                    var newList = smi.Concat(fallback.Where(gpu => !gpu.IsNvidia))
                        .Select(
                            (gpu, index) =>
                                new GpuInfo
                                {
                                    Name = gpu.Name,
                                    Index = index,
                                    MemoryBytes = gpu.MemoryBytes,
                                    ComputeCapability = gpu.ComputeCapability,
                                    PciAddress = gpu.PciAddress,
                                }
                        );

                    return cachedGpuInfos = newList.ToList();
                }
                catch (Exception e)
                {
                    Logger.Warn(e, "Failed to get GPU info using nvidia-smi, falling back to registry");

                    var fallback = Compat.IsLinux
                        ? IterGpuInfoLinux().ToList()
                        : IterGpuInfoWindows().ToList();
                    return cachedGpuInfos = fallback;
                }
            }

            Logger.Error("Unknown OS, returning empty GPU info list");
            return cachedGpuInfos = [];
        }
    }

    public static IEnumerable<GpuInfo>? IterGpuInfoNvidiaSmi()
    {
        using var _ = CodeTimer.StartDebug();

        var psi = new ProcessStartInfo
        {
            FileName = "nvidia-smi",
            UseShellExecute = false,
            Arguments = "--query-gpu name,memory.total,compute_cap --format=csv",
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };

        var process = Process.Start(psi);
        process?.WaitForExit();
        var stdout = process?.StandardOutput.ReadToEnd();
        var split = stdout?.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var results = split?[1..];

        if (results is null)
            return null;

        var gpuInfos = new List<GpuInfo>();
        for (var index = 0; index < results?.Length; index++)
        {
            var gpu = results[index];
            var datas = gpu.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (datas is not { Length: 3 })
                continue;

            var memory = Regex.Replace(datas[1], @"([A-Z])\w+", "").Trim();

            gpuInfos.Add(
                new GpuInfo
                {
                    Name = datas[0],
                    Index = index,
                    MemoryBytes = Convert.ToUInt64(memory) * Size.MiB,
                    ComputeCapability = datas[2].Trim(),
                }
            );
        }

        return gpuInfos;
    }

    /// <summary>
    /// Gets the NVIDIA driver version using nvidia-smi.
    /// Returns null if nvidia-smi is not available or fails.
    /// </summary>
    public static Version? GetNvidiaDriverVersion()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                UseShellExecute = false,
                Arguments = "--query-gpu=driver_version --format=csv,noheader",
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };

            var process = Process.Start(psi);
            process?.WaitForExit();
            var stdout = process?.StandardOutput.ReadToEnd()?.Trim();

            if (string.IsNullOrEmpty(stdout))
                return null;

            // Driver version is typically in the format "xxx.xx" (e.g., "591.59")
            // We'll parse it as a Version object
            return Version.TryParse(stdout, out var version) ? version : null;
        }
        catch (Exception e)
        {
            Logger.Warn(e, "Failed to get NVIDIA driver version from nvidia-smi");
            return null;
        }
    }

    /// <summary>
    /// Return true if the system has at least one Nvidia GPU.
    /// </summary>
    public static bool HasNvidiaGpu()
    {
        return IterGpuInfo().Any(gpu => gpu.IsNvidia);
    }

    public static bool HasBlackwellGpu()
    {
        return IterGpuInfo()
            .Any(gpu => gpu is { IsNvidia: true, Name: not null, ComputeCapabilityValue: >= 12.0m });
    }

    public static bool HasLegacyNvidiaGpu()
    {
        return IterGpuInfo()
            .Any(gpu => gpu is { IsNvidia: true, Name: not null, ComputeCapabilityValue: < 7.5m });
    }

    public static bool HasAmpereOrNewerGpu()
    {
        return IterGpuInfo()
            .Any(gpu => gpu is { IsNvidia: true, Name: not null, ComputeCapabilityValue: >= 8.6m });
    }

    /// <summary>
    /// Return true if the system has at least one AMD GPU.
    /// </summary>
    public static bool HasAmdGpu()
    {
        return IterGpuInfo().Any(gpu => gpu.IsAmd);
    }

    public static bool HasRocmSupportedGpu() => GetRocmSupportedGpu() is not null;

    /// <summary>
    /// Adapter the ROCm helper would install for: one the adapter-name table recognises, or, when the table
    /// does not know a card the driver can name, the adapter that driver device belongs to. Without the
    /// second half a newly released GPU would be offered DirectML or ZLUDA while the helper would happily
    /// have installed ROCm for it.
    /// </summary>
    public static GpuInfo? GetRocmSupportedGpu()
    {
        var gpus = IterGpuInfo().ToList();

        if (gpus.FirstOrDefault(RocmSupport.IsSupportedGpu) is { } byNameTable)
        {
            return byNameTable;
        }

        var detected = RocmArchDetector
            .Devices.Where(device => RocmSupport.IsSupportedArchitecture(device.GfxArch))
            .Where(device => !RocmSupport.IsWeakIntegratedArchitecture(device.GfxArch))
            .ToList();

        if (detected.Count == 0)
        {
            return null;
        }

        return gpus.FirstOrDefault(gpu =>
            gpu.IsAmd && detected.Any(device => RocmSupport.BoardNamesMatch(device.BoardName, gpu.Name))
        );
    }

    public static bool HasIntelGpu() => IterGpuInfo().Any(gpu => gpu.IsIntel);

    // Set ROCm for default if AMD and Linux
    public static bool PreferRocm() => !HasNvidiaGpu() && HasAmdGpu() && Compat.IsLinux;

    // Set DirectML for default if AMD and Windows
    public static bool PreferDirectMLOrZluda() =>
        !HasNvidiaGpu() && HasAmdGpu() && Compat.IsWindows && !HasRocmSupportedGpu();

    private static readonly Lazy<bool> IsMemoryInfoAvailableLazy = new(() => TryGetMemoryInfo(out _));
    public static bool IsMemoryInfoAvailable => IsMemoryInfoAvailableLazy.Value;
    public static bool IsLiveMemoryUsageInfoAvailable => Compat.IsWindows && IsMemoryInfoAvailable;

    public static bool TryGetMemoryInfo(out MemoryInfo memoryInfo)
    {
        try
        {
            memoryInfo = GetMemoryInfo();
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to get memory info");

            memoryInfo = default;
            return false;
        }
    }

    /// <summary>
    /// Gets the total and available physical memory in bytes.
    /// </summary>
    public static MemoryInfo GetMemoryInfo() =>
        Compat.IsWindows ? GetMemoryInfoImplWindows() : GetMemoryInfoImplGeneric();

    [SupportedOSPlatform("windows")]
    private static MemoryInfo GetMemoryInfoImplWindows()
    {
        var memoryStatus = new Win32MemoryStatusEx();

        if (!GlobalMemoryStatusEx(ref memoryStatus))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        if (!GetPhysicallyInstalledSystemMemory(out var installedMemoryKb))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return new MemoryInfo
        {
            TotalInstalledBytes = (ulong)installedMemoryKb * 1024,
            TotalPhysicalBytes = memoryStatus.UllTotalPhys,
            AvailablePhysicalBytes = memoryStatus.UllAvailPhys,
        };
    }

    private static MemoryInfo GetMemoryInfoImplGeneric()
    {
        HardwareInfo.RefreshMemoryStatus();

        // On macos only TotalPhysical is reported
        if (Compat.IsMacOS)
        {
            return new MemoryInfo
            {
                TotalPhysicalBytes = HardwareInfo.MemoryStatus.TotalPhysical,
                TotalInstalledBytes = HardwareInfo.MemoryStatus.TotalPhysical,
            };
        }

        return new MemoryInfo
        {
            TotalPhysicalBytes = HardwareInfo.MemoryStatus.TotalPhysical,
            TotalInstalledBytes = HardwareInfo.MemoryStatus.TotalPhysical,
            AvailablePhysicalBytes = HardwareInfo.MemoryStatus.AvailablePhysical,
        };
    }

    /// <summary>
    /// Gets cpu info
    /// </summary>
    public static Task<CpuInfo> GetCpuInfoAsync() =>
        Compat.IsWindows ? Task.FromResult(GetCpuInfoImplWindows()) : GetCpuInfoImplGenericAsync();

    [SupportedOSPlatform("windows")]
    private static CpuInfo GetCpuInfoImplWindows()
    {
        var info = new CpuInfo();

        using var processorKey = Registry.LocalMachine.OpenSubKey(
            @"Hardware\Description\System\CentralProcessor\0",
            RegistryKeyPermissionCheck.ReadSubTree
        );

        if (processorKey?.GetValue("ProcessorNameString") is string processorName)
        {
            info = info with { ProcessorCaption = processorName.Trim() };
        }

        return info;
    }

    private static Task<CpuInfo> GetCpuInfoImplGenericAsync()
    {
        return Task.Run(() =>
        {
            HardwareInfo.RefreshCPUList();

            if (HardwareInfo.CpuList.FirstOrDefault() is not { } cpu)
            {
                return default;
            }

            var processorCaption = cpu.Caption.Trim();

            // Try name if caption is empty (like on macos)
            if (string.IsNullOrWhiteSpace(processorCaption))
            {
                processorCaption = cpu.Name.Trim();
            }

            return new CpuInfo { ProcessorCaption = processorCaption };
        });
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPhysicallyInstalledSystemMemory(out long totalMemoryInKilobytes);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref Win32MemoryStatusEx lpBuffer);
}
