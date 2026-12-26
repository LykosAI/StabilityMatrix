using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Python;

namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// Shared ROCm profile for Comfy backends launched either directly by Stability Matrix or indirectly via SwarmUI.
/// </summary>
public class ComfyRocmProfile : RocmPackageProfile
{
    public ComfyRocmProfile(PyVersion pythonVersion)
    {
        InstallConfig = new PipInstallConfig
        {
            RequirementsFilePaths = ["requirements.txt"],
            ExtraPipArgs = pythonVersion < new PyVersion(3, 13, 0) ? ["numpy<2"] : [],
            PostInstallPipArgs = ["typing-extensions>=4.15.0"],
            UpgradePackages = true,
        };

        ExtraEnvironmentFactory = BuildEnvironment;
    }

    private IReadOnlyDictionary<string, string> BuildEnvironment(RocmRuntimeContext runtimeContext)
    {
        return RocmSupport.IsModernArchitecture(runtimeContext.RuntimeGfxArch)
            ? new Dictionary<string, string> { ["COMFYUI_ENABLE_MIOPEN"] = "1" }
            : new Dictionary<string, string>();
    }

    public static ComfyRocmProfile Create(PyVersion pythonVersion) => new(pythonVersion);

    public static ComfyRocmProfile Default { get; } = Create(PyInstallationManager.Python_3_12_10);
}
