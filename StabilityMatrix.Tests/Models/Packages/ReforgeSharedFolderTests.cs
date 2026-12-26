using NSubstitute;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Helper.Cache;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Packages;
using StabilityMatrix.Core.Python;
using StabilityMatrix.Core.Services;
using StabilityMatrix.Core.Services.Rocm;

namespace StabilityMatrix.Tests.Models.Packages;

[TestClass]
public class ReforgeSharedFolderTests
{
    private string tempDir = null!;
    private string modelsDir = null!;
    private DirectoryPath installDir = null!;
    private Reforge reforge = null!;

    [TestInitialize]
    public void Initialize()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"sm-reforge-shared-{Guid.NewGuid():N}");
        modelsDir = Path.Combine(tempDir, "Models");
        Directory.CreateDirectory(modelsDir);
        installDir = new DirectoryPath(tempDir, "Packages", "reForge");
        installDir.Create();

        var settings = Substitute.For<ISettingsManager>();
        settings.ModelsDirectory.Returns(modelsDir);
        reforge = new Reforge(
            Substitute.For<IGithubApiCache>(),
            settings,
            Substitute.For<IDownloadService>(),
            Substitute.For<IPrerequisiteHelper>(),
            Substitute.For<IPyInstallationManager>(),
            Substitute.For<IPipWheelService>(),
            Substitute.For<IRocmPackageHelper>()
        );
    }

    [TestCleanup]
    public void Cleanup() => TempFiles.DeleteDirectory(tempDir);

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

    [TestMethod]
    public async Task SetupModelFolders_RemovesObsoleteLinksAndCreatesCurrentLinks()
    {
        Directory.CreateDirectory(Path.Combine(modelsDir, "DiffusionModels"));
        Directory.CreateDirectory(Path.Combine(modelsDir, "TextEncoders"));
        Directory.CreateDirectory(Path.Combine(modelsDir, "ControlNet"));
        Directory.CreateDirectory(Path.Combine(modelsDir, "IpAdapter"));

        CreateLink("models/Stable-diffusion/unet", "DiffusionModels");
        CreateLink("models/text_encoder", "TextEncoders");
        CreateLink("models/controlnet/ControlNet", "ControlNet");
        CreateLink("models/controlnet/IpAdapter", "IpAdapter");

        await reforge.SetupModelFolders(installDir, SharedFolderMethod.Symlink);

        Assert.IsFalse(IsLink("models/Stable-diffusion/unet"));
        Assert.IsFalse(IsLink("models/text_encoder"));
        Assert.IsFalse(IsLink("models/controlnet/IpAdapter"));
        Assert.IsTrue(IsLink("models/diffusion_models"));
        Assert.IsTrue(IsLink("models/text_encoders"));
        Assert.IsTrue(IsLink("models/ControlNet/ControlNet"));
        Assert.IsTrue(IsLink("models/ipadapter/IpAdapter"));

        CreateLink("models/text_encoder", "TextEncoders");
        await reforge.RemoveModelFolderLinks(installDir, SharedFolderMethod.Symlink);

        Assert.IsFalse(IsLink("models/text_encoder"));
        Assert.IsFalse(IsLink("models/text_encoders"));
    }

    [TestMethod]
    public async Task SetupModelFolders_LeavesObsoleteRealDirectoryAlone()
    {
        Directory.CreateDirectory(Path.Combine(modelsDir, "DiffusionModels"));
        var realDirectory = Path.Combine(installDir.FullPath, "models", "Stable-diffusion", "unet");
        Directory.CreateDirectory(realDirectory);
        var marker = Path.Combine(realDirectory, "marker.txt");
        await File.WriteAllTextAsync(marker, "keep me");

        await reforge.SetupModelFolders(installDir, SharedFolderMethod.Symlink);

        Assert.IsTrue(Directory.Exists(realDirectory));
        Assert.IsFalse(IsLink("models/Stable-diffusion/unet"));
        Assert.AreEqual("keep me", await File.ReadAllTextAsync(marker));
        Assert.IsTrue(IsLink("models/diffusion_models"));
    }

    private string ComposePath(string relativePath) =>
        Path.Combine(installDir.FullPath, relativePath.Replace('/', Path.DirectorySeparatorChar));

    private bool IsLink(string relativePath) => new DirectoryPath(ComposePath(relativePath)).IsSymbolicLink;

    private void CreateLink(string relativePath, string targetName)
    {
        var link = ComposePath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        TempFiles.CreateDirectoryLink(link, Path.Combine(modelsDir, targetName));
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
