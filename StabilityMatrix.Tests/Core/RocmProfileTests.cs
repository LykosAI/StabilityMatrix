using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Core;

/// <summary>
/// ROCm profile checks kept together in one place, covering package-specific and cross-profile behavior.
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

    [TestMethod]
    public void Comfy_ProfileGatesNumpyConstraintByPythonVersion()
    {
        var python312 = ComfyRocmProfile.Create(new PyVersion(3, 12, 0));
        var python313 = ComfyRocmProfile.Create(new PyVersion(3, 13, 0));

        Assert.IsTrue(python312.InstallConfig.ExtraPipArgs.Contains("numpy<2"));
        Assert.IsFalse(python313.InstallConfig.ExtraPipArgs.Contains("numpy<2"));
    }

    [TestMethod]
    public void Wan2Gp_ProfilePinsUpstreamStackOnlyForStableFeedTargets()
    {
        var stable = Wan2GpRocmProfile.CreateProfile(new PyVersion(3, 12, 0), "gfx1100");
        var nightly = Wan2GpRocmProfile.CreateProfile(new PyVersion(3, 12, 0), "gfx906");

        Assert.IsNotNull(stable.TorchPin);
        Assert.IsTrue(stable.InstallConfig.PostInstallSteps.Any());
        Assert.IsNull(nightly.TorchPin);
        Assert.AreEqual(0, nightly.InstallConfig.PostInstallSteps.Count());
    }

    [TestMethod]
    public void ForgeNeo_LaunchEnvironmentAddsMIOpenAndTorchIndexForModernArchitecture()
    {
        var environment = ForgeNeoRocmProfile.Default.ExtraEnvironmentFactory!(
            new RocmRuntimeContext { IsSupported = true, RuntimeGfxArch = "gfx1100" }
        );

        Assert.AreEqual("1", environment["ENABLE_MIOPEN"]);
        Assert.AreEqual(RocmSupport.StableMultiArchPythonPackageIndexUrl, environment["TORCH_INDEX_URL"]);
        StringAssert.Contains(environment["TORCH_COMMAND"], "torch[device-gfx1100]");
    }
}
