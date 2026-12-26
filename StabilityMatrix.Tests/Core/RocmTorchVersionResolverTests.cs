using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Core;

/// <summary>
/// Checks torch and torchvision candidate pairing, ROCm runtime label parsing, and stable/nightly channel
/// rules.
/// </summary>
[TestClass]
public class RocmTorchVersionResolverTests
{
    [DataTestMethod]
    [DataRow("0.29.0a0+rocm10.1.0", "0.29.0a0")]
    [DataRow("2.14.0+rocm10.1.0", "2.14.0")]
    [DataRow("2.11.0.3+rocm10.1.0", "2.11.0.3")]
    [DataRow("2.15.0a0+rocm10.2.0a20260917", "2.15.0a0")]
    [DataRow("2.14.0", "2.14.0")]
    public void StripLocalVersion_RemovesLocalLabel(string input, string expected)
    {
        Assert.AreEqual(expected, RocmTorchVersionResolver.StripLocalVersion(input));
    }

    [TestMethod]
    public void IsDevelopmentRelease_DetectsDevSegments()
    {
        Assert.IsTrue(RocmTorchVersionResolver.IsDevelopmentRelease("2.15.0.dev20261006"));
        Assert.IsTrue(RocmTorchVersionResolver.IsDevelopmentRelease("2.15.0.dev20261006+rocm10.2.0"));
        Assert.IsFalse(RocmTorchVersionResolver.IsDevelopmentRelease("0.29.0a0+rocm10.1.0"));
        Assert.IsFalse(RocmTorchVersionResolver.IsDevelopmentRelease("2.14.0+rocm10.1.0"));
    }

    [DataTestMethod]
    [DataRow("0.29.0a0+rocm10.1.0", true)]
    [DataRow("2.15.0a0+rocm10.2.0a20260917", true)]
    [DataRow("0.29.2+rocm10.2.0", false)]
    [DataRow("2.15.0.dev20261006+rocm10.2.0", false)]
    [DataRow("2.11.0.3+rocm10.0.0", false)]
    [DataRow("2.14.0", false)]
    public void IsAlphaVersion_DetectsAlphaSuffixes(string input, bool expected)
    {
        Assert.AreEqual(expected, RocmTorchVersionResolver.IsAlphaVersion(input));
    }

    [DataTestMethod]
    [DataRow("2.15.0+rocm10.2.0", "10.2.0")]
    [DataRow("0.29.2+rocm10.1.0", "10.1.0")]
    [DataRow("2.15.0.dev20261006+rocm10.2.0a20260917", "10.2.0")]
    [DataRow("0.29.0a0+rocm10.1.0", "10.1.0")]
    [DataRow("2.15.0", null)]
    [DataRow("2.15.0+cu130", null)]
    [DataRow(null, null)]
    public void TryGetRocmRuntimeLabel_ReducesTheLocalLabelToTheRuntime(string? version, string? expected)
    {
        Assert.AreEqual(expected, RocmTorchVersionResolver.TryGetRocmRuntimeLabel(version));
    }

    [TestMethod]
    public void SelectPairForTorch_NeverCrossesTheRocmRuntime()
    {
        // torch 2.15 on rocm10.2 against a torchvision that only exists on rocm10.1 satisfies the declared
        // requirement but is built against a different runtime.
        var vision = new[] { "0.29.2+rocm10.1.0" };

        Assert.IsNull(RocmTorchVersionResolver.SelectPairForTorch("2.15.0+rocm10.2.0", vision));
    }

    [TestMethod]
    public void SelectPairForTorch_PrefersTheSameRuntimeAndTheNewestRelease()
    {
        var vision = new[]
        {
            "0.29.2+rocm10.2.0",
            "0.29.0+rocm10.2.0",
            "0.28.0+rocm10.2.0",
            "0.30.0+rocm10.1.0",
        };

        var pair = RocmTorchVersionResolver.SelectPairForTorch("2.15.0+rocm10.2.0", vision);

        Assert.IsNotNull(pair);
        Assert.AreEqual("2.15.0+rocm10.2.0", pair.Value.Torch);
        Assert.AreEqual("0.29.2+rocm10.2.0", pair.Value.Torchvision);
    }

    [TestMethod]
    public void SelectPairForTorch_ReturnsNullWhenOnlyAnAlphaExistsOnStable()
    {
        Assert.IsNull(
            RocmTorchVersionResolver.SelectPairForTorch("2.15.0+rocm10.1.0", ["0.29.0a0+rocm10.1.0"])
        );
    }

    [TestMethod]
    public void SelectPairForTorch_TakesTheAlphaOnNightly()
    {
        var vision = new[] { "0.29.2+rocm10.4.0a20261212", "0.30.0a0+rocm10.4.0a20261212" };

        var pair = RocmTorchVersionResolver.SelectPairForTorch(
            "2.15.0+rocm10.4.0a20261212",
            vision,
            allowPrerelease: true
        );

        Assert.IsNotNull(pair);
        Assert.AreEqual("0.30.0a0+rocm10.4.0a20261212", pair.Value.Torchvision);
    }

    [DataTestMethod]
    [DataRow("0.29.0a0+rocm10.1.0", "0.28.0+rocm10.1.0")]
    [DataRow("0.29.0a0+rocm10.1.0", "0.29.2+rocm10.1.0")]
    public void SelectPairForTorch_IgnoresAlphas(string alpha, string final)
    {
        // Alphas are skipped whether they sort above or below the final on that runtime.
        var pair = RocmTorchVersionResolver.SelectPairForTorch("2.15.0+rocm10.1.0", [alpha, final]);

        Assert.IsNotNull(pair);
        Assert.AreEqual(final, pair.Value.Torchvision);
    }

    [TestMethod]
    public void SelectPairForTorch_PrefersTheExactNightlyStamp()
    {
        var vision = new[] { "0.29.2+rocm10.2.0a20260910", "0.29.2+rocm10.2.0a20260917" };

        var pair = RocmTorchVersionResolver.SelectPairForTorch(
            "2.15.0.dev20261006+rocm10.2.0a20260917",
            vision
        );

        Assert.IsNotNull(pair);
        Assert.AreEqual("0.29.2+rocm10.2.0a20260917", pair.Value.Torchvision);
    }
}
