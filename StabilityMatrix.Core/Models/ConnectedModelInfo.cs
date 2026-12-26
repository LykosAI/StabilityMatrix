using System.Text.Json;
using System.Text.Json.Serialization;
using StabilityMatrix.Core.Models.Api;
using StabilityMatrix.Core.Models.Api.OpenModelsDb;

namespace StabilityMatrix.Core.Models;

public class ConnectedModelInfo : IEquatable<ConnectedModelInfo>
{
    [JsonIgnore]
    public const string FileExtension = ".cm-info.json";

    public int? ModelId { get; set; }
    public string ModelName { get; set; }
    public string ModelDescription { get; set; }
    public bool Nsfw { get; set; }
    public string[] Tags { get; set; }
    public CivitModelType ModelType { get; set; }
    public int? VersionId { get; set; }
    public string VersionName { get; set; }
    public string? VersionDescription { get; set; }
    public string? AuthorUsername { get; set; }
    public string? BaseModel { get; set; }
    public string? RemoteFileName { get; set; }
    public int? RemoteFileId { get; set; }
    public CivitFileMetadata? FileMetadata { get; set; }
    public DateTimeOffset ImportedAt { get; set; }
    public CivitFileHashes Hashes { get; set; }
    public string[]? TrainedWords { get; set; }
    public CivitModelStats? Stats { get; set; }

    // User settings
    public string? UserTitle { get; set; }
    public string? ThumbnailImageUrl { get; set; }
    public InferenceDefaults? InferenceDefaults { get; set; }

    public ConnectedModelSource? Source { get; set; } = ConnectedModelSource.Civitai;

    /// <summary>
    /// Source-specific relative URL used to navigate back to the model's details page in-app.
    /// Required for sources where ModelId/VersionId are not integer identifiers (e.g. CivArchive).
    /// </summary>
    public string? SourceUrl { get; set; }

    /// <summary>
    /// User-owned metadata (categories, scan opt-out). Null until the user sets something.
    /// </summary>
    public UserModelMetadata? User { get; set; }

    /// <summary>
    /// Whether this metadata links the model to a remote source. Each source has its own
    /// identity field: CivitAI an integer id, OpenModelDb and CivArchive only the source marker
    /// (CivArchive ids are not integers, so it navigates via <see cref="SourceUrl"/>), and
    /// HuggingFace a <see cref="SourceUrl"/>. Custom metadata written by the user, and models
    /// the user disconnected, have none of these. Note <see cref="Source"/> alone is not enough:
    /// it defaults to CivitAI, including on sidecars written before the field existed.
    /// </summary>
    [JsonIgnore]
    public bool IsConnected =>
        ModelId != null
        || SourceUrl != null
        || Source is ConnectedModelSource.OpenModelDb or ConnectedModelSource.CivArchive;

    /// <summary>
    /// Whether the user has authored display metadata (via Edit Metadata or Disconnect) that a
    /// remote match must not overwrite.
    /// </summary>
    [JsonIgnore]
    public bool HasCustomMetadata => !IsConnected && !string.IsNullOrWhiteSpace(ModelName);

    /// <summary>
    /// True when the sidecar carries nothing worth keeping and can be deleted.
    /// </summary>
    [JsonIgnore]
    public bool IsEmpty => !IsConnected && !HasCustomMetadata && (User?.IsEmpty ?? true);

    public ConnectedModelInfo() { }

    public ConnectedModelInfo(
        CivitModel civitModel,
        CivitModelVersion civitModelVersion,
        CivitFile civitFile,
        DateTimeOffset importedAt
    )
    {
        ApplyCivitMetadata(civitModel, civitModelVersion, civitFile, importedAt);
    }

    public ConnectedModelInfo(
        CivitModel civitModel,
        CivitModelVersion civitModelVersion,
        CivitFile civitFile,
        DateTimeOffset importedAt,
        InferenceDefaults? inferenceDefaults
    )
    {
        ApplyCivitMetadata(civitModel, civitModelVersion, civitFile, importedAt);
        InferenceDefaults = inferenceDefaults;
    }

    public ConnectedModelInfo(
        OpenModelDbKeyedModel model,
        OpenModelDbResource resource,
        DateTimeOffset importedAt
    )
    {
        ModelName = model.Id;
        ModelDescription = model.Description ?? string.Empty;
        VersionName = model.Name ?? string.Empty;
        Tags = model.Tags?.ToArray() ?? [];
        ImportedAt = importedAt;
        Hashes = new CivitFileHashes { SHA256 = resource.Sha256 };
        ThumbnailImageUrl = resource.Urls?.FirstOrDefault();
        ModelType = CivitModelType.Upscaler;
        Source = ConnectedModelSource.OpenModelDb;
    }

    /// <summary>
    /// Minimal metadata for a file imported from a HuggingFace repository. Carries the content
    /// SHA256 (so the model index can match it by hash) and a link back to the source repo. Unlike
    /// the Civit/OpenModelDb sources there is no remote model id, description, or preview.
    /// </summary>
    public static ConnectedModelInfo FromHuggingFace(
        string repositoryPath,
        string fileName,
        string sha256,
        DateTimeOffset importedAt
    ) =>
        new()
        {
            ModelName = repositoryPath,
            ModelDescription = string.Empty,
            VersionName = fileName,
            Tags = [],
            ModelType = CivitModelType.Unknown,
            RemoteFileName = fileName,
            Hashes = new CivitFileHashes { SHA256 = sha256 },
            ImportedAt = importedAt,
            Source = ConnectedModelSource.HuggingFace,
            SourceUrl = $"https://huggingface.co/{repositoryPath}",
        };

    private void ApplyCivitMetadata(
        CivitModel civitModel,
        CivitModelVersion civitModelVersion,
        CivitFile civitFile,
        DateTimeOffset importedAt
    )
    {
        ModelId = civitModel.Id;
        ModelName = civitModel.Name;
        ModelDescription = civitModel.Description ?? string.Empty;
        Nsfw = civitModel.Nsfw;
        Tags = civitModel.Tags;
        ModelType = civitModel.Type;
        VersionId = civitModelVersion.Id;
        VersionName = civitModelVersion.Name;
        VersionDescription = civitModelVersion.Description;
        AuthorUsername = civitModel.Creator?.Username;
        ImportedAt = importedAt;
        BaseModel = civitModelVersion.BaseModel;
        RemoteFileName = civitFile.Name;
        RemoteFileId = civitFile.Id;
        FileMetadata = civitFile.Metadata;
        Hashes = civitFile.Hashes;
        TrainedWords = civitModelVersion.TrainedWords;
        Stats = civitModel.Stats;
        Source = ConnectedModelSource.Civitai;
    }

    public static ConnectedModelInfo? FromJson(string json)
    {
        return JsonSerializer.Deserialize<ConnectedModelInfo>(
            json,
            new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }
        );
    }

    /// <summary>
    /// Saves the model info to a json file in the specified directory, overwriting an existing
    /// file. When this instance has no <see cref="User"/> block, the one already on disk is
    /// carried across, so remote metadata writers can never discard user data.
    /// </summary>
    /// <param name="directoryPath">Path of directory to save file</param>
    /// <param name="modelFileName">Model file name without extensions</param>
    public async Task SaveJsonToDirectory(string directoryPath, string modelFileName)
    {
        var path = Path.Combine(directoryPath, modelFileName + FileExtension);

        if (User is null && File.Exists(path))
        {
            try
            {
                User = FromJson(await File.ReadAllTextAsync(path).ConfigureAwait(false))?.User;
            }
            catch (JsonException)
            {
                // Unreadable existing sidecar: nothing to preserve
            }
        }

        // Write then move, so a crash or full disk mid-write can't leave a truncated sidecar
        var json = JsonSerializer.Serialize(this);
        var tempPath = path + ".tmp";
        await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);
        File.Move(tempPath, path, overwrite: true);
    }

    [JsonIgnore]
    public string TrainedWordsString => TrainedWords != null ? string.Join(", ", TrainedWords) : string.Empty;

    public bool Equals(ConnectedModelInfo? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;
        return Comparer.Equals(this, other);
    }

    public override bool Equals(object? obj)
    {
        if (obj is null)
            return false;
        if (ReferenceEquals(this, obj))
            return true;
        if (obj.GetType() != GetType())
            return false;
        return Equals((ConnectedModelInfo)obj);
    }

    public override int GetHashCode()
    {
        return Comparer.GetHashCode(this);
    }

    public static bool operator ==(ConnectedModelInfo? left, ConnectedModelInfo? right)
    {
        return Equals(left, right);
    }

    public static bool operator !=(ConnectedModelInfo? left, ConnectedModelInfo? right)
    {
        return !Equals(left, right);
    }

    private sealed class ConnectedModelInfoEqualityComparer : IEqualityComparer<ConnectedModelInfo>
    {
        public bool Equals(ConnectedModelInfo? x, ConnectedModelInfo? y)
        {
            if (ReferenceEquals(x, y))
                return true;
            if (x is null)
                return false;
            if (y is null)
                return false;
            if (x.GetType() != y.GetType())
                return false;

            return x.ModelId == y.ModelId
                && x.ModelName == y.ModelName
                && x.ModelDescription == y.ModelDescription
                && x.Nsfw == y.Nsfw
                && x.Tags?.SequenceEqual(y.Tags ?? []) is null or true
                && x.ModelType == y.ModelType
                && x.VersionId == y.VersionId
                && x.VersionName == y.VersionName
                && x.VersionDescription == y.VersionDescription
                && x.AuthorUsername == y.AuthorUsername
                && x.BaseModel == y.BaseModel
                && x.RemoteFileName == y.RemoteFileName
                && x.RemoteFileId == y.RemoteFileId
                && x.FileMetadata == y.FileMetadata
                && x.ImportedAt.Equals(y.ImportedAt)
                && x.Hashes == y.Hashes
                && x.TrainedWords?.SequenceEqual(y.TrainedWords ?? []) is null or true
                && x.Stats == y.Stats
                && x.UserTitle == y.UserTitle
                && x.ThumbnailImageUrl == y.ThumbnailImageUrl
                && x.InferenceDefaults == y.InferenceDefaults
                && x.Source == y.Source
                && x.SourceUrl == y.SourceUrl
                && Equals(x.User, y.User);
        }

        public int GetHashCode(ConnectedModelInfo obj)
        {
            var hashCode = new HashCode();
            hashCode.Add(obj.ModelId);
            hashCode.Add(obj.ModelName);
            hashCode.Add(obj.ModelDescription);
            hashCode.Add(obj.Nsfw);
            hashCode.Add(obj.Tags);
            hashCode.Add((int)obj.ModelType);
            hashCode.Add(obj.VersionId);
            hashCode.Add(obj.VersionName);
            hashCode.Add(obj.VersionDescription);
            hashCode.Add(obj.AuthorUsername);
            hashCode.Add(obj.BaseModel);
            hashCode.Add(obj.RemoteFileName);
            hashCode.Add(obj.RemoteFileId);
            hashCode.Add(obj.FileMetadata);
            hashCode.Add(obj.ImportedAt);
            hashCode.Add(obj.Hashes);
            hashCode.Add(obj.TrainedWords);
            hashCode.Add(obj.Stats);
            hashCode.Add(obj.UserTitle);
            hashCode.Add(obj.ThumbnailImageUrl);
            hashCode.Add(obj.InferenceDefaults);
            hashCode.Add(obj.Source);
            hashCode.Add(obj.SourceUrl);
            hashCode.Add(obj.User);
            return hashCode.ToHashCode();
        }
    }

    public static IEqualityComparer<ConnectedModelInfo> Comparer { get; } =
        new ConnectedModelInfoEqualityComparer();
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Default,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(ConnectedModelInfo))]
internal partial class ConnectedModelInfoSerializerContext : JsonSerializerContext;
