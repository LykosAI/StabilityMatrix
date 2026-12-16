using StabilityMatrix.Core.Models.Packages;

namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// Shared ROCm profile for Wan2GP.
/// </summary>
public class Wan2GpRocmProfile : RocmPackageProfile
{
    public Wan2GpRocmProfile()
    {
        InstallConfig = new PipInstallConfig
        {
            RequirementsFilePaths = ["requirements.txt"],
            UpgradePackages = true,
        };
    }

    public static RocmPackageProfile Default { get; } = new Wan2GpRocmProfile();
}
