using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// Shared Windows ROCm profile for reForge.
/// </summary>
public class ReforgeWindowsRocmProfile : RocmPackageProfile
{
    // reForge currently pins accelerate 0.21.0, but 0.22.0 avoids the early distributed.torch import that breaks on Windows ROCm torch builds
    // caused by the marigold depth controlnet preprocessor
    public const string WindowsRocmAccelerateVersion = "0.22.0";
    private static readonly string[] DisabledCudaLaunchOptionNames = ["CUDA Malloc", "CUDA Stream"];

    public static ReforgeWindowsRocmProfile Default { get; } = new ReforgeWindowsRocmProfile();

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
                PostInstallPipArgs =
                [
                    "numpy==1.26.4",
                    dependencies.Setuptools,
                    $"accelerate=={WindowsRocmAccelerateVersion}",
                ],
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

    public override void ApplyWindowsRocmLaunchDefaults(
        List<LaunchOptionDefinition> launchOptions,
        IRocmPackageHelper rocmPackageHelper
    )
    {
        if (!(Compat.IsWindows && rocmPackageHelper.GetCompatibility().IsCompatible))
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

        return WindowsRocmSupport.PreferLegacyAttentionFallback(compatibility.ResolvedGfxArch)
            ? "--attention-quad"
            : "--attention-pytorch";
    }
}
