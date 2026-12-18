using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Core;

[TestClass]
public class RocmDeviceSelectionTests
{
    [TestMethod]
    public void ChooseDriverDevice_ReturnsNullWithoutDevices()
    {
        Assert.IsNull(
            RocmPackageHelper.ChooseDriverDevice([], [], new GpuInfo { Name = "AMD Test Adapter A" })
        );
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersTheDeviceNamedByThePreferredAdapter()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                BoardName = "AMD Test Board A",
                Source = "kfd",
            },
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                BoardName = "AMD Test Board B",
                Source = "kfd",
            },
        ];

        Assert.AreEqual(
            "gfx1201",
            RocmPackageHelper
                .ChooseDriverDevice(devices, [], new GpuInfo { Name = "AMD Test Board B" })
                ?.GfxArch
        );
        Assert.AreEqual(
            "gfx1100",
            RocmPackageHelper
                .ChooseDriverDevice(devices, [], new GpuInfo { Name = "AMD Test Board A" })
                ?.GfxArch
        );
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersThePciAddressWhenThereIsNoBoardName()
    {
        // Linux KFD nodes carry a PCI address but no board name. An explicit preference must win even
        // when another device reports more compute units and more memory.
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                PciAddress = "0000:0a:00.0",
                Source = "kfd",
            },
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                PciAddress = "0000:0b:00.0",
                Source = "kfd",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 16UL * Size.GiB,
                PciAddress = "0000:0a:00.0",
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 8UL * Size.GiB,
                PciAddress = "0000:0b:00.0",
            },
        ];

        Assert.AreEqual(
            "gfx1201",
            RocmPackageHelper
                .ChooseDriverDevice(
                    devices,
                    adapters,
                    new GpuInfo { Name = "AMD Test Adapter B", PciAddress = "0000:0b:00.0" }
                )
                ?.GfxArch
        );
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersTheMostMemoryWithoutAPreference()
    {
        // Video memory is the primary capability signal for diffusion workloads. The device with more
        // memory must win even when the other reports more compute units.
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                PciAddress = "0000:0a:00.0",
                Source = "kfd",
            },
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                PciAddress = "0000:0b:00.0",
                Source = "kfd",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 8UL * Size.GiB,
                PciAddress = "0000:0a:00.0",
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 16UL * Size.GiB,
                PciAddress = "0000:0b:00.0",
            },
        ];

        Assert.AreEqual("gfx1201", RocmPackageHelper.ChooseDriverDevice(devices, adapters, null)?.GfxArch);
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersTheMostMemoryWhenMatchedByBoardName()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                BoardName = "AMD Test Board A",
                Source = "opencl",
            },
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                BoardName = "AMD Test Board B",
                Source = "opencl",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Board A",
                MemoryBytes = 8UL * Size.GiB,
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Board B",
                MemoryBytes = 16UL * Size.GiB,
            },
        ];

        Assert.AreEqual("gfx1201", RocmPackageHelper.ChooseDriverDevice(devices, adapters, null)?.GfxArch);
    }

    [TestMethod]
    public void ChooseDriverDevice_PrefersTheMostComputeWhenMemoryTies()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1036",
                DeviceIndex = 0,
                ComputeUnits = 2,
                BoardName = "AMD Test Integrated",
                Source = "opencl",
            },
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 1,
                ComputeUnits = 96,
                BoardName = "AMD Test Discrete",
                Source = "opencl",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Integrated",
                MemoryBytes = 4UL * Size.GiB,
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Discrete",
                MemoryBytes = 4UL * Size.GiB,
            },
        ];

        Assert.AreEqual("gfx1100", RocmPackageHelper.ChooseDriverDevice(devices, adapters, null)?.GfxArch);
    }

    [TestMethod]
    public void ChooseDriverDevice_IsDeterministicWhenComputeTies()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1201",
                DeviceIndex = 1,
                ComputeUnits = 32,
                Source = "opencl",
            },
            new()
            {
                GfxArch = "gfx1200",
                DeviceIndex = 0,
                ComputeUnits = 32,
                Source = "opencl",
            },
        ];

        Assert.AreEqual("gfx1200", RocmPackageHelper.ChooseDriverDevice(devices, [], null)?.GfxArch);
        Assert.AreEqual(0, RocmPackageHelper.ChooseDriverDevice(devices, [], null)?.DeviceIndex);
    }

    [TestMethod]
    public void ChooseDriverDevice_FallsBackToComputeWhenTheNameDoesNotPair()
    {
        IReadOnlyList<RocmDetectedDevice> devices =
        [
            new()
            {
                GfxArch = "gfx1100",
                DeviceIndex = 0,
                ComputeUnits = 96,
                BoardName = "AMD Test Board",
                Source = "kfd",
            },
        ];
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "OEM Description",
                MemoryBytes = 8UL * Size.GiB,
            },
        ];

        Assert.AreEqual(
            "gfx1100",
            RocmPackageHelper
                .ChooseDriverDevice(devices, adapters, new GpuInfo { Name = "OEM Description" })
                ?.GfxArch
        );
    }

    [TestMethod]
    public void ResolveAdapterForDevice_PairsTheAdapterByPciAddressBeforeName()
    {
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 8UL * Size.GiB,
                PciAddress = "0000:0a:00.0",
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 16UL * Size.GiB,
                PciAddress = "0000:0b:00.0",
            },
        ];
        RocmDetectedDevice device = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            PciAddress = "0000:0b:00.0",
            Source = "kfd",
        };

        Assert.AreEqual(
            "AMD Test Adapter B",
            RocmPackageHelper.ResolveAdapterForDevice(adapters, adapters, null, device)?.Name
        );
    }

    [TestMethod]
    public void ResolveAdapterForDevice_ReturnsThePciMatchOverTheUserPreference()
    {
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 16UL * Size.GiB,
                PciAddress = "0000:0a:00.0",
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 8UL * Size.GiB,
                PciAddress = "0000:0b:00.0",
            },
        ];
        RocmDetectedDevice device = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            PciAddress = "0000:0b:00.0",
            Source = "kfd",
        };

        Assert.AreEqual(
            "AMD Test Adapter B",
            RocmPackageHelper.ResolveAdapterForDevice(adapters, adapters, adapters[0], device)?.Name
        );
    }

    [TestMethod]
    public void ResolveAdapterForDevice_PairsTheAdapterByBoardName()
    {
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "AMD Test Adapter A",
                MemoryBytes = 8UL * Size.GiB,
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter B",
                MemoryBytes = 16UL * Size.GiB,
            },
        ];
        RocmDetectedDevice device = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            BoardName = "AMD Test Adapter B",
            Source = "opencl",
        };

        Assert.AreEqual(
            "AMD Test Adapter B",
            RocmPackageHelper.ResolveAdapterForDevice(adapters, adapters, null, device)?.Name
        );
    }

    [TestMethod]
    public void ResolveAdapterForDevice_FallsBackToThePreferenceThenToPosition()
    {
        GpuInfo[] adapters =
        [
            new()
            {
                Index = 0,
                Name = "NVIDIA Test Adapter",
                MemoryBytes = 16UL * Size.GiB,
            },
            new()
            {
                Index = 1,
                Name = "AMD Test Adapter A",
                MemoryBytes = 8UL * Size.GiB,
            },
            new()
            {
                Index = 2,
                Name = "AMD Test Adapter B",
                MemoryBytes = 16UL * Size.GiB,
            },
        ];
        GpuInfo[] amdAdapters = [adapters[1], adapters[2]];
        RocmDetectedDevice unnamed = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 0,
            ComputeUnits = 32,
            Source = "kfd",
        };

        // No board name, but a preference is set.
        Assert.AreEqual(
            "AMD Test Adapter B",
            RocmPackageHelper.ResolveAdapterForDevice(amdAdapters, amdAdapters, amdAdapters[1], unnamed)?.Name
        );

        // Neither, so the first supported adapter stands in. It is deliberately not chosen by device index:
        // that index belongs to the driver's list, not to the adapters.
        Assert.AreEqual(
            "AMD Test Adapter A",
            RocmPackageHelper.ResolveAdapterForDevice(amdAdapters, amdAdapters, null, unnamed)?.Name
        );
    }

    [TestMethod]
    public void GetRocmCapableDevices_DropsTheWeakIntegratedPart_AndKeepsTheDiscreteCard()
    {
        RocmDetectedDevice weak = new()
        {
            GfxArch = "gfx1036",
            DeviceIndex = 0,
            ComputeUnits = 2,
            BoardName = "AMD Test Integrated",
            Source = "opencl",
        };
        RocmDetectedDevice discrete = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            BoardName = "AMD Test Discrete",
            Source = "opencl",
        };

        // Combined: the discrete card is the only candidate, so selection cannot land on the APU.
        var combined = RocmPackageHelper.GetRocmCapableDevices([weak, discrete]);
        Assert.AreEqual(1, combined.Count);
        Assert.AreEqual("gfx1201", combined[0].GfxArch);

        // Alone: nothing is left to install for, which is what forces the refusal.
        Assert.AreEqual(0, RocmPackageHelper.GetRocmCapableDevices([weak]).Count);
    }

    [TestMethod]
    public void ResolveAdapterForDevice_PrefersTheBoardName_WhenTwoAdaptersShareIt()
    {
        // The board is listed twice, with a different adapter between the entries. The device reports the
        // board name and a driver index that would otherwise point at the middle entry.
        GpuInfo[] amdAdapters =
        [
            new()
            {
                Index = 1,
                Name = "AMD Test Board",
                MemoryBytes = 16UL * Size.GiB,
            },
            new()
            {
                Index = 4,
                Name = "AMD Test Other",
                MemoryBytes = 8UL * Size.GiB,
            },
            new()
            {
                Index = 5,
                Name = "AMD Test Board",
                MemoryBytes = 16UL * Size.GiB,
            },
        ];
        RocmDetectedDevice device = new()
        {
            GfxArch = "gfx1201",
            DeviceIndex = 1,
            ComputeUnits = 32,
            BoardName = "AMD Test Board",
            Source = "opencl",
        };

        Assert.AreEqual(
            "AMD Test Board",
            RocmPackageHelper.ResolveAdapterForDevice(amdAdapters, amdAdapters, null, device)?.Name
        );

        // The preference still wins among the matching entries.
        Assert.AreEqual(
            5,
            RocmPackageHelper.ResolveAdapterForDevice(amdAdapters, amdAdapters, amdAdapters[2], device)?.Index
        );
    }
}
