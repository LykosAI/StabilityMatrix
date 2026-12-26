using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// Shared ROCm profile for reForge.
/// </summary>
public class ReforgeRocmProfile : RocmPackageProfile
{
    private static readonly string[] DisabledCudaLaunchOptionNames = ["CUDA Malloc", "CUDA Stream"];

    public ReforgeRocmProfile()
    {
        ExtraEnvironmentFactory = BuildEnvironment;
    }

    public static ReforgeRocmProfile Default { get; } = new ReforgeRocmProfile();

    internal static RocmPackageProfile CreateProfile(
        IEnumerable<string> requirementsFilePaths,
        ForgeDependencies dependencies
    )
    {
        return new RocmPackageProfile
        {
            InstallConfig = new PipInstallConfig
            {
                PrePipInstallArgs = ["joblib"],
                RequirementsFilePaths = [.. requirementsFilePaths],
                ExtraPipArgs = [dependencies.Clip],
                PostInstallPipArgs = [dependencies.Setuptools],
                PostTorchInstallPipArgs =
                [
                    "--index-url",
                    "https://pypi.org/simple",
                    "--force-reinstall",
                    dependencies.Setuptools,
                ],
                UpgradePackages = true,
            },
        };
    }

    private static IReadOnlyDictionary<string, string> BuildEnvironment(RocmRuntimeContext runtimeContext)
    {
        var environment = new Dictionary<string, string>();

        if (RocmSupport.IsModernArchitecture(runtimeContext.RuntimeGfxArch))
        {
            environment["COMFYUI_ENABLE_MIOPEN"] = "1";
        }

        var target = RocmSupport.ResolveTarget(runtimeContext.RuntimeGfxArch);

        environment["TORCH_INDEX_URL"] = target.IndexUrl;

        if (string.IsNullOrWhiteSpace(target.DeviceExtra))
        {
            return environment;
        }

        // Keep reForge's own torch step on the ROCm feed if its launch checks ever decide to run it.
        environment["TORCH_COMMAND"] =
            $"pip install --index-url {target.IndexUrl} "
            + $"\"torch[{target.DeviceExtra}]\" \"torchvision[{target.DeviceExtra}]\" torchaudio";

        return environment;
    }

    public override void ApplyRocmLaunchDefaults(
        List<LaunchOptionDefinition> launchOptions,
        IRocmPackageHelper rocmPackageHelper
    )
    {
        if (!rocmPackageHelper.GetCompatibility().IsCompatible)
        {
            return;
        }

        foreach (var optionName in DisabledCudaLaunchOptionNames)
        {
            var optionIndex = launchOptions.FindIndex(x => x.Name == optionName);
            if (optionIndex < 0)
            {
                continue;
            }

            launchOptions[optionIndex] = launchOptions[optionIndex] with { InitialValue = null };
        }
    }

    public override string? GetPreferredCrossAttentionArgument(IRocmPackageHelper rocmPackageHelper)
    {
        var compatibility = rocmPackageHelper.GetCompatibility();
        if (!compatibility.IsCompatible)
        {
            return null;
        }

        return RocmSupport.PreferLegacyAttentionFallback(compatibility.ResolvedGfxArch)
            ? "--attention-quad"
            : "--attention-pytorch";
    }
}
