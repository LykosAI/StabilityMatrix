using System.Globalization;
using StabilityMatrix.Avalonia.Helpers;
using StabilityMatrix.Avalonia.Models;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models;

namespace StabilityMatrix.Tests.Avalonia;

[TestClass]
public class PngDataHelperTests
{
    // 1x1 transparent PNG
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="
    );

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("de-DE")]
    public void ParametersText_RoundTripsCfgScale(string cultureName)
    {
        var parsed = RunWithCulture(CultureInfo.GetCultureInfo(cultureName), () =>
        {
            var png = PngDataHelper.AddMetadata(
                TinyPng,
                new GenerationParameters
                {
                    PositivePrompt = "a wolf",
                    NegativePrompt = "",
                    Steps = 20,
                    Sampler = "euler",
                    CfgScale = 4.5,
                    Seed = 42,
                },
                new InferenceProjectDocument()
            );

            using var reader = new BinaryReader(new MemoryStream(png));
            var text = ImageMetadata.ReadTextChunk(reader, "parameters");
            return GenerationParameters.Parse(text);
        });

        Assert.AreEqual(4.5, parsed.CfgScale);
        Assert.AreEqual(42ul, parsed.Seed);
    }

    private static T RunWithCulture<T>(CultureInfo culture, Func<T> func)
    {
        T? result = default;
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                result = func();
            }
            catch (Exception e)
            {
                error = e;
            }
        })
        {
            CurrentCulture = culture,
        };
        thread.Start();
        thread.Join();

        if (error is not null)
            throw error;
        return result!;
    }
}
