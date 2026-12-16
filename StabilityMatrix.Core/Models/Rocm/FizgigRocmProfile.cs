using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// ROCm profile for Fizgig. The helper installs torch from the per-architecture feed, so the CUDA-only
/// lines in requirements.txt are filtered out and bitsandbytes comes from its ROCm build instead.
/// </summary>
public class FizgigRocmProfile : RocmPackageProfile
{
    // The exclude pattern is anchored against the whole requirement line, version specifiers included.
    internal const string RequirementsExcludePattern =
        "--extra-index-url.*|torch==.*|torchvision==.*|torchaudio==.*|xformers.*|bitsandbytes.*|nvidia-ml-py.*|comfy-kitchen.*";

    private const string LinuxBitsAndBytes = "bitsandbytes>=0.50.0";
    private const string LinuxAppWindowPackage = "pywebview[qt]>=5,<7";

    // Community Windows ROCm wheel for bitsandbytes, the same one upstream's Windows installer uses.
    // Its kernels cover Vega 10 and the CDNA3 targets that PyPI's Windows DLLs leave out.
    private const string WindowsBitsAndBytesWheelUrl =
        "https://github.com/0xDELUXA/bitsandbytes_win_rocm/releases/download/"
        + "0.50.2.dev0-py3.12-rocm7.16-win_amd64_all/bitsandbytes-0.50.2.dev0-cp312-cp312-win_amd64.whl";

    public FizgigRocmProfile()
    {
        InstallConfig = new PipInstallConfig
        {
            RequirementsFilePaths = ["requirements.txt"],
            RequirementsExcludePattern = RequirementsExcludePattern,
            PostTorchInstallPipArgs = Compat.IsWindows ? [WindowsBitsAndBytesWheelUrl] : [LinuxBitsAndBytes],
            PostInstallPipArgs = Compat.IsLinux ? [LinuxAppWindowPackage] : [],
        };

        ExtraEnvironmentFactory = BuildEnvironment;
    }

    public static RocmPackageProfile Default { get; } = new FizgigRocmProfile();

    private static IReadOnlyDictionary<string, string> BuildEnvironment(RocmRuntimeContext runtimeContext)
    {
        var environment = new Dictionary<string, string>
        {
            // Keeps Fizgig's startup from enabling expandable segments on consumer Radeon cards.
            ["FIZGIG_GPU_BACKEND"] = "rocm",
            // The bitsandbytes library to load: upstream's Linux default (714, from PyPI) and the community
            // wheel's newest ROCm library on Windows (716).
            ["BNB_ROCM_VERSION"] = Compat.IsWindows ? "716" : "714",
        };

        if (!string.IsNullOrWhiteSpace(runtimeContext.RuntimeGfxArch))
        {
            environment["FIZGIG_AMD_GFX"] = runtimeContext.RuntimeGfxArch;
        }

        return environment;
    }
}
