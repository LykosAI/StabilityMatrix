using NSubstitute;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Cache;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Models.Packages;

[TestClass]
public class ReforgeSharedFolderTests
{
    private readonly Reforge reforge = new(
        Substitute.For<IGithubApiCache>(),
        Substitute.For<ISettingsManager>(),
        Substitute.For<IDownloadService>(),
        Substitute.For<IPrerequisiteHelper>(),
        Substitute.For<IPyInstallationManager>(),
        Substitute.For<IPipWheelService>(),
        Substitute.For<IRocmPackageHelper>()
    );

    [TestMethod]
    public void SharedFolders_UseCurrentBackendPaths()
    {
        var folders = reforge.SharedFolders!;

        Assert.AreEqual("models/Stable-diffusion/sd", SinglePath(folders, SharedFolderType.StableDiffusion));
        Assert.AreEqual("models/Lora", SinglePath(folders, SharedFolderType.Lora));
        Assert.AreEqual("models/VAE", SinglePath(folders, SharedFolderType.VAE));
        Assert.AreEqual("embeddings", SinglePath(folders, SharedFolderType.Embeddings));
        Assert.AreEqual("models/text_encoders", SinglePath(folders, SharedFolderType.TextEncoders));
        Assert.AreEqual("models/diffusion_models", SinglePath(folders, SharedFolderType.DiffusionModels));
        Assert.AreEqual("models/ControlNet/ControlNet", SinglePath(folders, SharedFolderType.ControlNet));
        Assert.AreEqual("models/ControlNet/T2IAdapter", SinglePath(folders, SharedFolderType.T2IAdapter));
        Assert.AreEqual("models/ipadapter/IpAdapter", SinglePath(folders, SharedFolderType.IpAdapter));
        Assert.AreEqual("models/ipadapter/IpAdapters15", SinglePath(folders, SharedFolderType.IpAdapters15));
        Assert.AreEqual("models/ipadapter/IpAdaptersXl", SinglePath(folders, SharedFolderType.IpAdaptersXl));
        Assert.AreEqual("models/clip_vision", SinglePath(folders, SharedFolderType.ClipVision));
        Assert.AreEqual("models/model_patches", SinglePath(folders, SharedFolderType.ModelPatches));
        Assert.AreEqual(
            "models/latent_upscale_models",
            SinglePath(folders, SharedFolderType.LatentUpscaleModels)
        );
        Assert.AreEqual("models/audio_encoders", SinglePath(folders, SharedFolderType.AudioEncoders));
        Assert.AreEqual(
            "models/geometry_estimation",
            SinglePath(folders, SharedFolderType.GeometryEstimation)
        );
        Assert.AreEqual("models/background_removal", SinglePath(folders, SharedFolderType.BackgroundRemoval));
    }

    [TestMethod]
    public void SharedFolders_HaveUniqueDestinations()
    {
        var paths = reforge.SharedFolders!.Values.SelectMany(paths => paths).ToList();

        CollectionAssert.AllItemsAreUnique(paths);
    }

    private static string SinglePath(
        Dictionary<SharedFolderType, IReadOnlyList<string>> folders,
        SharedFolderType type
    )
    {
        Assert.IsTrue(folders.TryGetValue(type, out var paths), $"Missing shared folder mapping for {type}.");
        return paths!.Single();
    }
}
