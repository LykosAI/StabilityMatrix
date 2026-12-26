using System.Text.Json.Serialization;

namespace StabilityMatrix.Core.Models.Api.Comfy.WebSocketData;

public record ComfyWebSocketProgressData
{
    // ComfyUI forwards whatever a node passes to its ProgressBar, which can be a float
    [JsonPropertyName("value")]
    public required double Value { get; set; }

    [JsonPropertyName("max")]
    public required double Max { get; set; }
}
