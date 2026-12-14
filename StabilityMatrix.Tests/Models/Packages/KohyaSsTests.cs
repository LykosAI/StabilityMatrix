using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Processes;

namespace StabilityMatrix.Tests.Models.Packages;

[TestClass]
public class KohyaSsTests
{
    [TestMethod]
    public void DetectsCheckoutChangesEvenWhenBothReleasesHaveUvLocks()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            void Touch(string name) => File.WriteAllText(Path.Combine(root.FullName, name), "");

            root.CreateSubdirectory("setup");
            Touch("pyproject.toml");
            Touch("uv.lock");
            Touch("setup/setup_linux.py");
            Touch("requirements_windows.txt");
            Assert.IsFalse(KohyaSs.UsesUvProject(root.FullName));

            File.Delete(Path.Combine(root.FullName, "setup/setup_linux.py"));
            File.Delete(Path.Combine(root.FullName, "requirements_windows.txt"));
            Assert.IsTrue(KohyaSs.UsesUvProject(root.FullName));

            root.CreateSubdirectory(".venv");
            Touch("setup/setup_linux.py");
            Assert.IsFalse(KohyaSs.UsesUvProject(root.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void SavedOptionsKeepQuotedValuesAndOnlySkipVerificationOnLegacy()
    {
        var saved = ProcessArgs.FromQuoted([
            "--port 7860",
            "--noverify",
            "--password \"two words\"",
            "--share",
        ]);
        ProcessArgs project = [.. KohyaSs.GuiArguments(saved, uvProject: true)];
        ProcessArgs legacy = [.. KohyaSs.GuiArguments(saved, uvProject: false)];

        Assert.AreEqual("--server_port 7860 --password \"two words\" --share", project.ToString());
        Assert.AreEqual("--server_port 7860 --noverify --password \"two words\" --share", legacy.ToString());
        Assert.IsTrue(saved.Contains("--noverify"));
    }

    [TestMethod]
    public void SplitAndEqualsPortArgumentsDoNotRewriteOtherFlags()
    {
        ProcessArgs args = ["--port", "7860", "--port=7777", "--portal", "--server_port", "7890"];
        ProcessArgs normalized = [.. KohyaSs.GuiArguments(args, uvProject: true)];
        Assert.AreEqual(
            "--server_port 7860 --server_port=7777 --portal --server_port 7890",
            normalized.ToString()
        );
    }
}
