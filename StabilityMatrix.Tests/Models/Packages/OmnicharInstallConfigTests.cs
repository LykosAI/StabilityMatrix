using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Python;

namespace StabilityMatrix.Tests.Models.Packages;

[TestClass]
public class OmnicharInstallConfigTests
{
    [TestMethod]
    [DataRow(null, null, "cu126")]
    [DataRow("6.1", "550.0", "cu126")]
    [DataRow("8.6", "550.0", "cu126")]
    [DataRow("9.0", "580.0", "cu126")]
    [DataRow("10.0", "580.65", "cu130")]
    [DataRow("12.0", "590.1", "cu130")]
    [DataRow("12.0", null, "cu130")]
    [DataRow("12.0", "570.86", "cu128")]
    public void PickCudaTorch_FollowsUpstreamWebuiRule(
        string? computeCapability,
        string? driverVersion,
        string expectedIndex
    )
    {
        var (index, _, _, _) = Omnichar.PickCudaTorch(
            computeCapability is null ? null : decimal.Parse(computeCapability),
            driverVersion is null ? null : Version.Parse(driverVersion)
        );

        Assert.AreEqual(expectedIndex, index);
    }

    [TestMethod]
    [DataRow("8.9", "595.71")]
    [DataRow("12.0", "590.1")]
    public void PickCudaTorch_RequestsTorchaudioUnpinnedOffCu128(
        string computeCapability,
        string driverVersion
    )
    {
        var (_, torch, torchvision, torchaudio) = Omnichar.PickCudaTorch(
            decimal.Parse(computeCapability),
            Version.Parse(driverVersion)
        );

        Assert.AreEqual("", torch);
        Assert.AreEqual("", torchvision);
        Assert.AreEqual("torchaudio", new PipInstallArgs().WithTorchAudio(torchaudio).ToString());
    }

    [TestMethod]
    public void PickCudaTorch_PinsTheLastTorchCu128Has()
    {
        var (_, torch, torchvision, torchaudio) = Omnichar.PickCudaTorch(12.0m, new Version(570, 86));

        Assert.AreEqual("==2.11.0", torch);
        Assert.AreEqual("==0.26.0", torchvision);
        Assert.AreEqual("==2.11.0", torchaudio);
    }

    [TestMethod]
    [DataRow("v1.3.39", "omnichar-frontend==1.3.39")]
    [DataRow("1.3.39", "omnichar-frontend==1.3.39")]
    public void FrontendRequirement_PinsAReleaseToItsOwnUi(string versionTag, string expected)
    {
        CollectionAssert.AreEqual(new[] { expected }, Omnichar.FrontendRequirement(versionTag));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("nightly")]
    [DataRow("v1.3.39 --index-url http://example.invalid")]
    public void FrontendRequirement_UpgradesToTheLatestUiOtherwise(string? versionTag)
    {
        CollectionAssert.AreEqual(
            new[] { "--upgrade", "omnichar-frontend" },
            Omnichar.FrontendRequirement(versionTag)
        );
    }

    [TestMethod]
    [DataRow(
        "INFO:     Uvicorn running on http://127.0.0.1:8848 (Press CTRL+C to quit)",
        "http://127.0.0.1:8848"
    )]
    [DataRow(
        "INFO:     Uvicorn running on http://0.0.0.0:9000 (Press CTRL+C to quit)",
        "http://127.0.0.1:9000"
    )]
    [DataRow("INFO:     Uvicorn running on http://[::]:8848 (Press CTRL+C to quit)", "http://127.0.0.1:8848")]
    [DataRow("INFO:     Uvicorn running on http://[::1]:8848 (Press CTRL+C to quit)", "http://[::1]:8848")]
    [DataRow(
        "INFO:     Uvicorn running on http://192.168.1.20:8848 (Press CTRL+C to quit)",
        "http://192.168.1.20:8848"
    )]
    [DataRow("INFO:     Uvicorn running on unix socket /tmp/x.sock", null)]
    public void BrowserUrl_OpensWhatUvicornBoundOnAHostTheBrowserCanReach(string line, string? expected)
    {
        Assert.AreEqual(expected, Omnichar.BrowserUrl(line));
    }

    [TestMethod]
    public void SharedFolders_LinkEachTypeStraightOntoAnOmnicharCategory()
    {
        var omnichar = new Omnichar(null!, null!, null!, null!, null!, null!, null!);

        foreach (var (type, paths) in omnichar.SharedFolders!)
        {
            Assert.AreEqual(1, paths.Count, type.ToString());
            StringAssert.Matches(paths[0], new System.Text.RegularExpressions.Regex("^core/models/[a-z_]+$"));
        }
        CollectionAssert.AreEqual(
            new[] { "core/models/loras" },
            omnichar.SharedFolders[SharedFolderType.Lora].ToArray()
        );
    }
}
