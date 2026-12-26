using NSubstitute;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Cache;
using StabilityMatrix.Core.Helper.HardwareInfo;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Models.Settings;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Models.Packages;

[TestClass]
public class RocmRecommendationTests
{
    [TestMethod]
    public void LinuxAmdRecommendation_RequiresACompatibleRocmHelper()
    {
        if (!Compat.IsLinux)
        {
            Assert.Inconclusive("Linux ROCm recommendation guard");
        }

        foreach (var (name, package) in CreatePackages(compatible: false))
        {
            Assert.AreEqual(
                TorchIndex.Cpu,
                package.GetRecommendedTorchVersion(),
                $"{name} must not recommend ROCm when the helper is incompatible"
            );
        }

        foreach (var (name, package) in CreatePackages(compatible: true))
        {
            Assert.AreEqual(
                TorchIndex.Rocm,
                package.GetRecommendedTorchVersion(),
                $"{name} should recommend ROCm when the helper is compatible"
            );
        }
    }

    private static List<(string Name, BasePackage Package)> CreatePackages(bool compatible)
    {
        var settings = Substitute.For<ISettingsManager>();
        settings.Settings.Returns(
            new Settings { PreferredGpu = new GpuInfo { Name = "AMD Radeon RX 9070 XT" } }
        );

        var github = Substitute.For<IGithubApiCache>();
        var download = Substitute.For<IDownloadService>();
        var prerequisite = Substitute.For<IPrerequisiteHelper>();
        var python = Substitute.For<IPyInstallationManager>();
        var wheels = Substitute.For<IPipWheelService>();

        IRocmPackageHelper Helper()
        {
            var helper = Substitute.For<IRocmPackageHelper>();
            helper.GetCompatibility().Returns(new RocmCompatibilityResult { IsCompatible = compatible });
            return helper;
        }

        return
        [
            ("ComfyUI", new ComfyUI(github, settings, download, prerequisite, python, wheels, Helper())),
            ("Fizgig", new Fizgig(github, settings, download, prerequisite, python, wheels, Helper())),
            ("Reforge", new Reforge(github, settings, download, prerequisite, python, wheels, Helper())),
            (
                "StableSwarm",
                new StableSwarm(github, settings, download, prerequisite, python, wheels, Helper())
            ),
        ];
    }
}
