using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Packages;

namespace StabilityMatrix.Tests.Models.Packages;

[TestClass]
public class NyxDiffusionTests
{
    [TestMethod]
    [DataRow(TorchIndex.Cuda, false, "app/python/python.lock")]
    [DataRow(TorchIndex.Cuda, true, "app/python/python-linux.lock")]
    [DataRow(TorchIndex.Cpu, false, "app/python/python-cpu.lock")]
    [DataRow(TorchIndex.Cpu, true, "app/python/python-cpu-linux.lock")]
    public void RequirementsLock_IsUpstreamsForThePlatform(
        TorchIndex torchIndex,
        bool isLinux,
        string expected
    )
    {
        Assert.AreEqual(expected, NyxDiffusion.RequirementsLock(torchIndex, isLinux));
    }

    [TestMethod]
    [DataRow("NyxDiffusion is ready: http://127.0.0.1:8290/", "http://127.0.0.1:8290")]
    [DataRow("NyxDiffusion is ready: http://127.0.0.1:9000/\r\n", "http://127.0.0.1:9000")]
    [DataRow("NyxDiffusion: http://127.0.0.1:64249/ (Ctrl+C here stops it)", null)]
    [DataRow("nyxd-serve: http://127.0.0.1:8290/ in front of the engine on 64249", null)]
    public void ReadyUrl_IsTakenOnlyFromTheReadyLine(string line, string? expected)
    {
        Assert.AreEqual(expected, NyxDiffusion.ReadyUrl(line));
    }
}
