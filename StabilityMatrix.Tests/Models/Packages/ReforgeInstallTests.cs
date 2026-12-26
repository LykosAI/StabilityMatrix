using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Models.Rocm;
using StabilityMatrix.Core.Python;

namespace StabilityMatrix.Tests.Models.Packages;

[TestClass]
public sealed class ReforgeInstallTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private static readonly PyVersion Python = PyVersion.Parse("3.12.10");

    [TestCleanup]
    public void Cleanup() => root.Delete(recursive: true);

    private ForgeDependencies Prepare(string gradio = "4.40.0")
    {
        File.WriteAllText(
            Path.Combine(root.FullName, "requirements_versions.txt"),
            $"setuptools>=77.0.3,<81  # torch\ngradio=={gradio}\ngradio_client==1.2.0\n"
        );
        return ForgeDependencies.PrepareReforge(root.FullName, Python);
    }

    private void CreateVenv(string version)
    {
        root.CreateSubdirectory(
            Path.Combine(
                "venv",
                UvVenvRunner.GetRelativeSitePackagesPath(Python),
                $"gradio-{version}.dist-info"
            )
        );
        File.WriteAllText(Path.Combine(root.FullName, "venv", "custom"), version);
    }

    [DataTestMethod]
    [DataRow("4.40.0")]
    [DataRow("6.33.0")]
    public void FreshInstallKeepsSetuptoolsConstraintAcrossRocmTorchInstall(string gradio)
    {
        var dependencies = Prepare(gradio);
        var config = ReforgeRocmProfile.CreateProfile([], dependencies).InstallConfig;
        Assert.AreNotEqual(ForgeDependencies.Legacy.Clip, dependencies.Clip);
        Assert.IsTrue(config.PostInstallPipArgs.Contains("setuptools>=77.0.3,<81"));
        Assert.IsTrue(config.PostTorchInstallPipArgs.Contains("setuptools>=77.0.3,<81"));
        Assert.IsFalse(
            config.PostInstallPipArgs.Any(arg => arg.StartsWith("accelerate", StringComparison.Ordinal))
        );
        Assert.IsFalse(Directory.Exists(Path.Combine(root.FullName, "venv-gradio3")));
    }

    [DataTestMethod]
    [DataRow("4.40.0")]
    [DataRow("6.33.0")]
    public void OnlyBackendTransitionMovesVenv(string gradio)
    {
        CreateVenv("3.41.2");
        Assert.AreEqual(ForgeDependencies.Legacy, Prepare("3.41.2"));
        Assert.IsTrue(Directory.Exists(Path.Combine(root.FullName, "venv")));
        Prepare(gradio);
        Assert.IsFalse(Directory.Exists(Path.Combine(root.FullName, "venv")));
        CreateVenv("4.40.0");
        Prepare(gradio);
        Assert.AreEqual("3.41.2", File.ReadAllText(Path.Combine(root.FullName, "venv-gradio3", "custom")));
        Assert.AreEqual("4.40.0", File.ReadAllText(Path.Combine(root.FullName, "venv", "custom")));
    }

    [TestMethod]
    public void ExistingBackupIsNotOverwritten()
    {
        CreateVenv("3.41.2");
        root.CreateSubdirectory("venv-gradio3");
        Assert.ThrowsException<IOException>(() => Prepare());
        Assert.IsTrue(File.Exists(Path.Combine(root.FullName, "venv", "custom")));
    }
}
