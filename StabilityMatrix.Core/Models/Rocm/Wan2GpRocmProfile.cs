using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// ROCm profile for Wan2GP, matching the pinned upstream AMD stack where the stable feed supports it.
/// </summary>
public class Wan2GpRocmProfile : RocmPackageProfile
{
    private const string SparseGpUrl =
        "https://github.com/deepbeepmeep/SparseGP/releases/download/v1.2.2/sparsegp-1.2.2-py3-none-any.whl";

    private const string AiterCommit = "f0966b0aed0b38198e2e1ca1cff8cca343bbcb7e";
    private const string FlashAttentionCommit = "0fe4615ffa4f027f0682c6d7272aa660652ded73";

    private const string WindowsAiterUrl =
        "https://github.com/0xDELUXA/flash-attention/releases/download/v2.8.4_win-rocm/amd_aiter-0.0.0-py3-none-win_amd64.whl";

    private const string WindowsFlashAttentionUrl =
        "https://github.com/0xDELUXA/flash-attention/releases/download/v2.8.4_win-rocm/flash_attn-2.8.4-py3-none-win_amd64.whl";

    private const string WindowsWgpKernelsUrl =
        "https://github.com/deepbeepmeep/WGPKernels/releases/download/v1.8.0/wgpkernels-1.8.0%2Brocm100-py3-none-win_amd64.whl";

    private const string LinuxWgpKernelsUrl =
        "https://github.com/deepbeepmeep/WGPKernels/releases/download/v1.8.0/wgpkernels-1.8.0%2Brocm100-py3-none-linux_x86_64.whl";

    private const string WindowsGgufKernelsUrl =
        "https://github.com/deepbeepmeep/kernels/releases/download/gguf-v1.0.34/llamacpp_gguf_cuda-1.0.34%2Btorch213rocm100py312-cp312-cp312-win_amd64.whl";

    private const string LinuxGgufKernelsUrl =
        "https://github.com/deepbeepmeep/kernels/releases/download/gguf-v1.0.34/llamacpp_gguf_cuda-1.0.34%2Btorch213rocm100py312-cp312-cp312-linux_x86_64.whl";

    private static readonly RocmTorchPin UpstreamTorchPin = new(
        "2.13.0+rocm10.0.0",
        "0.28.0+rocm10.0.0",
        "2.11.0.2+rocm10.0.0"
    );

    private static readonly HashSet<string> Rdna3Or4Targets =
    [
        "gfx1100",
        "gfx1101",
        "gfx1102",
        "gfx1103",
        "gfx1200",
        "gfx1201",
    ];

    private static readonly HashSet<string> Rdna4Targets = ["gfx1200", "gfx1201"];

    // The architectures listed by AITER's Triton FlashAttention backend.
    private static readonly HashSet<string> FlashAttentionTargets =
    [
        "gfx908",
        "gfx90a",
        "gfx940",
        "gfx941",
        "gfx942",
        "gfx950",
        "gfx1030",
        "gfx1100",
        "gfx1101",
        "gfx1102",
        "gfx1150",
        "gfx1151",
        "gfx1200",
        "gfx1201",
    ];

    public static RocmPackageProfile CreateProfile(PyVersion pythonVersion, string? gfxArch)
    {
        var arch = RocmSupport.TryGetCanonicalArchitecture(gfxArch);
        var useUpstreamStack = arch is not null && RocmSupport.IsPublishedOnAmdStableFeed(arch);

        return new RocmPackageProfile
        {
            TorchPin = useUpstreamStack ? UpstreamTorchPin : null,
            InstallConfig = new PipInstallConfig
            {
                RequirementsFilePaths = ["requirements.txt"],
                UpgradePackages = true,
                PostInstallSteps = useUpstreamStack ? BuildPostInstallSteps(pythonVersion, arch) : [],
            },
            ExtraEnvironmentFactory = _ => new Dictionary<string, string>
            {
                // AITER is installed Triton-only, so its C++/HIP ops must stay disabled at runtime.
                ["AITER_TRITON_ONLY"] = "1",
            },
        };
    }

    private static IReadOnlyList<PipInstallStep> GetFlashAttentionSteps()
    {
        if (Compat.IsWindows)
        {
            return
            [
                new PipInstallStep { Name = "AITER", Arguments = [WindowsAiterUrl] },
                new PipInstallStep { Name = "FlashAttention 2", Arguments = [WindowsFlashAttentionUrl] },
            ];
        }

        return
        [
            new PipInstallStep
            {
                Name = "AITER",
                Arguments = ["--no-build-isolation", $"git+https://github.com/ROCm/aiter.git@{AiterCommit}"],
                Environment = new Dictionary<string, string>
                {
                    ["AITER_USE_SYSTEM_TRITON"] = "1",
                    ["AITER_TRITON_ONLY"] = "1",
                },
            },
            new PipInstallStep
            {
                Name = "FlashAttention 2",
                Arguments =
                [
                    "--no-build-isolation",
                    "--no-deps",
                    $"git+https://github.com/Dao-AILab/flash-attention.git@{FlashAttentionCommit}",
                ],
                Environment = new Dictionary<string, string>
                {
                    ["FLASH_ATTENTION_TRITON_AMD_ENABLE"] = "TRUE",
                    ["FLASH_ATTENTION_USE_SYSTEM_AITER"] = "TRUE",
                },
            },
        ];
    }

    private static List<PipInstallStep> BuildPostInstallSteps(PyVersion pythonVersion, string? gfxArch)
    {
        List<PipInstallStep> steps =
        [
            new()
            {
                Name = "Triton",
                Arguments = Compat.IsWindows
                    ? ["-U", "triton-windows>=3.7.0.post26,<=3.7.1.post27"]
                    :
                    [
                        "triton==3.8.0+git4cff872c.rocm10.0.0",
                        "--index-url",
                        RocmSupport.StableMultiArchPythonPackageIndexUrl,
                    ],
            },
            new() { Name = "SageAttention", Arguments = ["sageattention==1.0.6"] },
            new() { Name = "SparseGP", Arguments = [SparseGpUrl] },
        ];

        var arch = RocmSupport.TryGetCanonicalArchitecture(gfxArch);

        if (arch is not null && FlashAttentionTargets.Contains(arch))
        {
            steps.AddRange(GetFlashAttentionSteps());
        }

        if (arch is not null && Rdna4Targets.Contains(arch))
        {
            steps.Add(
                new PipInstallStep
                {
                    Name = "WGPKernels",
                    Arguments = ["--no-deps", Compat.IsWindows ? WindowsWgpKernelsUrl : LinuxWgpKernelsUrl],
                }
            );
        }

        if (
            pythonVersion.Major == 3
            && pythonVersion.Minor == 12
            && arch is not null
            && Rdna3Or4Targets.Contains(arch)
        )
        {
            steps.Add(
                new PipInstallStep
                {
                    Name = "GGUF kernels",
                    Arguments = ["--no-deps", Compat.IsWindows ? WindowsGgufKernelsUrl : LinuxGgufKernelsUrl],
                }
            );
        }

        return steps;
    }
}
