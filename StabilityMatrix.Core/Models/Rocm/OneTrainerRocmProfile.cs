using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models.Packages;

namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// ROCm profile for OneTrainer.
/// The helper installs the per-architecture torch trio from AMD's feed, so upstream's rocm extra is skipped:
/// it would pull every device package. These are the parts of that extra which are not torch.
/// </summary>
public class OneTrainerRocmProfile : RocmPackageProfile
{
    private const string BitsAndBytesPin = "bitsandbytes==0.50.2";
    private const string TritonWindowsPin = "triton-windows>=3.9.0.post30,<3.10";

    public OneTrainerRocmProfile()
    {
        InstallConfig = new PipInstallConfig
        {
            PostTorchInstallPipArgs = Compat.IsWindows
                ? [BitsAndBytesPin, TritonWindowsPin]
                : [BitsAndBytesPin],
        };

        ExtraEnvironmentFactory = BuildEnvironment;
    }

    private static IReadOnlyDictionary<string, string> BuildEnvironment(RocmRuntimeContext runtimeContext)
    {
        if (Compat.IsWindows)
        {
            return new Dictionary<string, string>();
        }

        // The ROCm SDK ships a bundled zlib that exports the standard symbol names, so Qt's PNG loading can
        // resolve inflate into it and corrupt the heap. Preloading the system copy by soname binds those
        // symbols back to the library the caller was built against, on any distribution.
        // See ROCm/rocm-systems#13655.
        var existing = Environment.GetEnvironmentVariable("LD_PRELOAD");

        return new Dictionary<string, string>
        {
            ["LD_PRELOAD"] = string.IsNullOrWhiteSpace(existing) ? "libz.so.1" : $"libz.so.1:{existing}",
        };
    }

    public static OneTrainerRocmProfile Default { get; } = new();
}
