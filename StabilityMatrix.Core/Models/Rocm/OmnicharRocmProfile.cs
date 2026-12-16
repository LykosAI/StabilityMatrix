using StabilityMatrix.Core.Models.Packages;

namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// ROCm profile for Omnichar. The helper installs the torch trio from the per-architecture feed;
/// the editable engine install then resolves the rest of its extras against that build.
/// </summary>
public class OmnicharRocmProfile : RocmPackageProfile
{
    private const string AllocatorConf = "max_split_size_mb:512,garbage_collection_threshold:0.8";

    public OmnicharRocmProfile()
    {
        InstallConfig = new PipInstallConfig
        {
            ExtraPipArgs = ["--no-sources", "-e", "./core[runtime,server,training]"],
        };

        ExtraEnvironmentFactory = BuildEnvironment;
    }

    public static RocmPackageProfile Default { get; } = new OmnicharRocmProfile();

    private static IReadOnlyDictionary<string, string> BuildEnvironment(RocmRuntimeContext runtimeContext)
    {
        // Upstream's server sets PYTORCH_CUDA_ALLOC_CONF=expandable_segments:True by default. Expandable
        // segments corrupt memory on consumer Radeon cards with current ROCm, so set the helper's
        // allocator string here to keep that default from taking effect.
        return new Dictionary<string, string> { ["PYTORCH_CUDA_ALLOC_CONF"] = AllocatorConf };
    }
}
