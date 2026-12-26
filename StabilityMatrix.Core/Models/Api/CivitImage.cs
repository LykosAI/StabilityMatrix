using System.Text.Json;
using System.Text.Json.Serialization;
using LiteDB;

namespace StabilityMatrix.Core.Models.Api;

public class CivitImage
{
    [JsonPropertyName("url")]
    public string Url { get; set; }

    [JsonPropertyName("nsfwLevel")]
    public int? NsfwLevel { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("hash")]
    public string Hash { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; }

    [JsonPropertyName("hasMeta")]
    public bool? HasMeta { get; set; }

    /// <summary>
    /// Generation parameters as uploaded, in the shape of <see cref="CivitTRPC.CivitImageMetadata"/>.
    /// Only <c>/api/v1/model-versions</c> responses include it; <c>/api/v1/models</c> returns null.
    /// Kept as raw JSON because it is user-supplied (e.g. seeds past <see cref="long.MaxValue"/>),
    /// and not stored in LiteDB, which can't round-trip a <see cref="JsonElement"/>.
    /// </summary>
    [JsonPropertyName("meta")]
    [BsonIgnore]
    public JsonElement? Meta { get; set; }
}
