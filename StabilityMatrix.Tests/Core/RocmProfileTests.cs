using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Core;

/// <summary>
/// Shared ROCm profile checks for all packages, kept together so package-specific and cross-profile
/// profile behavior can be verified in one place.
/// </summary>
[TestClass]
public class RocmProfileTests
{
    [TestMethod]
    public void Reforge_ProfileLeavesUpstreamManagedPinsAlone()
    {
        var profile = ReforgeRocmProfile.CreateProfile(["requirements_versions.txt"]);

        Assert.AreEqual(0, profile.InstallConfig.PostInstallPipArgs.Count());
        Assert.AreEqual(0, profile.InstallConfig.PostTorchInstallPipArgs.Count());
        Assert.IsTrue(profile.InstallConfig.UpgradePackages);
    }

    [TestMethod]
    public void Reforge_LaunchEnvironmentKeepsRebuildsOnTheRocmFeed()
    {
        var environment = ReforgeRocmProfile.Default.ExtraEnvironmentFactory!(
            new RocmRuntimeContext { IsSupported = true, RuntimeGfxArch = "gfx1100" }
        );

        Assert.AreEqual(RocmSupport.StableMultiArchPythonPackageIndexUrl, environment["TORCH_INDEX_URL"]);
        Assert.AreEqual("1", environment["COMFYUI_ENABLE_MIOPEN"]);
        StringAssert.Contains(
            environment["TORCH_COMMAND"],
            "--index-url https://stable.repo.amd.com/rocm/whl-next/"
        );
        StringAssert.Contains(environment["TORCH_COMMAND"], "torch[device-gfx1100]");
        StringAssert.Contains(environment["TORCH_COMMAND"], "torchvision[device-gfx1100]");
        StringAssert.Contains(environment["TORCH_COMMAND"], "torchaudio");
    }
}
