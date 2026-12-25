using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net.WebSockets;
using System.Text.Json;
using NLog;
using Polly.Contrib.WaitAndRetry;
using Refit;
using StabilityMatrix.Core.Api;
using StabilityMatrix.Core.Converters.Json;
using StabilityMatrix.Core.Exceptions;
using StabilityMatrix.Core.Extensions;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.Api.Comfy;
using StabilityMatrix.Core.Models.Api.Comfy.Nodes;
using StabilityMatrix.Core.Models.Api.Comfy.NodeTypes;
using StabilityMatrix.Core.Models.Api.Comfy.WebSocketData;
using StabilityMatrix.Core.Models.FileInterfaces;
using Websocket.Client;
using Websocket.Client.Exceptions;
using Yoh.Text.Json.NamingPolicies;

namespace StabilityMatrix.Core.Inference;

public class ComfyClient : InferenceClientBase
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly WebsocketClient webSocketClient;
    private readonly IComfyApi comfyApi;
    private bool isDisposed;

    /// <summary>Options prompts and websocket messages are (de)serialized with.</summary>
    internal static JsonSerializerOptions SerializerOptions { get; } =
        new()
        {
            PropertyNamingPolicy = JsonNamingPolicies.SnakeCaseLower,
            Converters =
            {
                new NodeConnectionBaseJsonConverter(),
                new OneOfJsonConverter<string, StringNodeConnection>(),
            },
        };

    // ReSharper disable once MemberCanBePrivate.Global
    public string ClientId { get; } = Guid.NewGuid().ToString();

    public Uri BaseAddress { get; }

    /// <summary>
    /// If available, the local path to the server root directory.
    /// </summary>
    public DirectoryPath? LocalServerPath { get; set; }

    /// <summary>
    /// If available, the local server package pair
    /// </summary>
    public PackagePair? LocalServerPackage { get; set; }

    /// <summary>
    /// Path to the "output" folder from LocalServerPath
    /// </summary>
    public DirectoryPath? OutputImagesDir => LocalServerPath?.JoinDir("output");

    /// <summary>
    /// Path to the "input" folder from LocalServerPath
    /// </summary>
    public DirectoryPath? InputImagesDir => LocalServerPath?.JoinDir("input");

    /// <summary>
    /// Dictionary of ongoing prompt execution tasks
    /// </summary>
    public ConcurrentDictionary<string, ComfyTask> PromptTasks { get; } = new();

    /// <summary>
    /// Current running prompt task
    /// </summary>
    private ComfyTask? currentPromptTask;

    /// <summary>
    /// Event raised when a progress update is received from the server
    /// </summary>
    public event EventHandler<ComfyWebSocketProgressData>? ProgressUpdateReceived;

    /// <summary>
    /// Event raised when a status update is received from the server
    /// </summary>
    public event EventHandler<ComfyWebSocketStatusData>? StatusUpdateReceived;

    /// <summary>
    /// Event raised when a executing update is received from the server
    /// </summary>
    public event EventHandler<ComfyWebSocketExecutingData>? ExecutingUpdateReceived;

    /// <summary>
    /// Event raised when a preview image is received from the server
    /// </summary>
    public event EventHandler<ComfyWebSocketImageData>? PreviewImageReceived;

    public ComfyClient(IApiFactory apiFactory, Uri baseAddress)
    {
        comfyApi = apiFactory.CreateRefitClient<IComfyApi>(
            baseAddress,
            new RefitSettings { ContentSerializer = new SystemTextJsonContentSerializer(SerializerOptions) }
        );
        BaseAddress = baseAddress;

        // Setup websocket client
        var wsUri = new UriBuilder(baseAddress)
        {
            Scheme = "ws",
            Path = "/ws",
            Query = $"clientId={ClientId}",
        }.Uri;

        webSocketClient = new WebsocketClient(wsUri)
        {
            Name = nameof(ComfyClient),
            ReconnectTimeout = TimeSpan.FromSeconds(30),
        };

        webSocketClient.DisconnectionHappened.Subscribe(info =>
            Logger.Info(info.Exception, "Websocket Disconnected, ({Type})", info.Type)
        );
        webSocketClient.ReconnectionHappened.Subscribe(info =>
            Logger.Info("Websocket Reconnected, ({Type})", info.Type)
        );

        webSocketClient.MessageReceived.Subscribe(OnMessageReceived);
    }

    private void OnMessageReceived(ResponseMessage message)
    {
        // An exception escaping this handler ends the MessageReceived subscription for good,
        // so one unexpected message would stop all further progress and results from arriving.
        try
        {
            switch (message.MessageType)
            {
                case WebSocketMessageType.Text:
                    HandleTextMessage(message.Text);
                    break;
                case WebSocketMessageType.Binary:
                    HandleBinaryMessage(message.Binary);
                    break;
                case WebSocketMessageType.Close:
                    Logger.Trace("Received ws close message: {Text}", message.Text);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(message));
            }
        }
        catch (Exception e)
        {
            Logger.Error(
                e,
                "Failed to handle websocket message ({Type}): {Text}",
                message.MessageType,
                message.Text
            );
        }
    }

    internal void HandleTextMessage(string text)
    {
        ComfyWebSocketResponse? json;
        try
        {
            json = JsonSerializer.Deserialize<ComfyWebSocketResponse>(text, SerializerOptions);
        }
        catch (JsonException e)
        {
            Logger.Warn($"Failed to parse json {text} ({e}), skipping");
            return;
        }

        if (json is null)
        {
            Logger.Warn($"Could not parse json {text}, skipping");
            return;
        }

        Logger.Trace("Received json message: (Type = {Type}, Data = {Data})", json.Type, json.Data);

        if (json.Type == ComfyWebSocketResponseType.Executing)
        {
            var executingData = json.GetDataAsType<ComfyWebSocketExecutingData>(SerializerOptions);
            if (executingData?.PromptId is null)
            {
                Logger.Warn($"Could not parse executing data {json.Data}, skipping");
                return;
            }

            // When Node property is null, it means the prompt has finished executing
            // remove the task from the dictionary and set the result
            if (executingData.Node is null)
            {
                if (PromptTasks.TryRemove(executingData.PromptId, out var task))
                {
                    task.RunningNode = null;
                    task.SetResult();
                    currentPromptTask = null;
                }
                else
                {
                    Logger.Warn($"Could not find task for prompt {executingData.PromptId}, skipping");
                }
            }
            // Otherwise set the task's active node to the one received
            else
            {
                if (PromptTasks.TryGetValue(executingData.PromptId, out var task))
                {
                    task.RunningNode = executingData.Node;
                }
            }

            ExecutingUpdateReceived?.Invoke(this, executingData);
        }
        else if (json.Type == ComfyWebSocketResponseType.Status)
        {
            var statusData = json.GetDataAsType<ComfyWebSocketStatusData>(SerializerOptions);
            if (statusData is null)
            {
                Logger.Warn($"Could not parse status data {json.Data}, skipping");
                return;
            }

            StatusUpdateReceived?.Invoke(this, statusData);
        }
        else if (json.Type == ComfyWebSocketResponseType.Progress)
        {
            var progressData = json.GetDataAsType<ComfyWebSocketProgressData>(SerializerOptions);
            if (progressData is null)
            {
                Logger.Warn($"Could not parse progress data {json.Data}, skipping");
                return;
            }

            // Set for the current prompt task
            currentPromptTask?.OnProgressUpdate(progressData);

            ProgressUpdateReceived?.Invoke(this, progressData);
        }
        else if (json.Type == ComfyWebSocketResponseType.ExecutionError)
        {
            if (json.GetDataAsType<ComfyWebSocketExecutionErrorData>(SerializerOptions) is not { } errorData)
            {
                Logger.Warn($"Could not parse ExecutionError data {json.Data}, skipping");
                return;
            }

            // Set error status
            if (PromptTasks.TryRemove(errorData.PromptId, out var task))
            {
                task.RunningNode = null;
                task.SetException(
                    new ComfyNodeException { ErrorData = errorData, JsonData = json.Data.ToString() }
                );
                currentPromptTask = null;
            }
            else
            {
                Logger.Warn($"Could not find task for prompt {errorData.PromptId}, skipping");
            }
        }
        else if (
            json.Type
            is ComfyWebSocketResponseType.ExecutionStart
                or ComfyWebSocketResponseType.ExecutionCached
                or ComfyWebSocketResponseType.Executed
                or ComfyWebSocketResponseType.ExecutionSuccess
                or ComfyWebSocketResponseType.ProgressState
        )
        {
            // Standard ComfyUI messages this client doesn't use
        }
        else if (json.Type == ComfyWebSocketResponseType.ExecutionInterrupted)
        {
            // Kept at Debug to help diagnose reports of generations that stopped
            Logger.Debug(
                "Execution interrupted (PromptId = {PromptId}, NodeId = {NodeId})",
                json.Data["prompt_id"]?.ToString(),
                json.Data["node_id"]?.ToString()
            );
        }
        else if (Logger.IsTraceEnabled)
        {
            // Includes custom node broadcasts (e.g. resource monitors) which can arrive every second,
            // full message content is already logged at Trace above
            Logger.Trace(
                "Skipping unhandled message type {Type}",
                GetRawMessageType(text) ?? json.Type.ToString()
            );
        }
    }

    /// <summary>
    /// Returns the "type" string of a websocket message as sent, since types this client
    /// doesn't know (such as custom node broadcasts) all deserialize to
    /// <see cref="ComfyWebSocketResponseType.Unknown"/>.
    /// </summary>
    private static string? GetRawMessageType(string text)
    {
        using var document = JsonDocument.Parse(text);
        return
            document.RootElement.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;
    }

    /// <summary>
    /// Parses binary data (previews) into image streams
    /// https://github.com/comfyanonymous/ComfyUI/blob/master/server.py#L518
    /// </summary>
    private void HandleBinaryMessage(byte[] data)
    {
        if (data is not { Length: > 4 })
        {
            Logger.Warn("The input data is null or not long enough.");
            return;
        }

        // The first 4 bytes is int32 of the message type
        // Subsequent 4 bytes following is int32 of the image format
        // The rest is the image data

        // Read the image type from the first 4 bytes of the data.
        // Python's struct.pack(">I", type_num) will pack the data as a big-endian unsigned int
        /*var typeBytes = new byte[4];
        stream.Read(typeBytes, 0, 4);
        var imageType = BitConverter.ToInt32(typeBytes, 0);*/

        /*if (!BitConverter.IsLittleEndian)
        {
            Array.Reverse(typeBytes);
        }*/

        PreviewImageReceived?.Invoke(this, new ComfyWebSocketImageData { ImageBytes = data[8..] });
    }

    public override async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        var delays = Backoff
            .DecorrelatedJitterBackoffV2(TimeSpan.FromMilliseconds(500), retryCount: 5)
            .ToImmutableArray();

        foreach (var (i, retryDelay) in delays.Enumerate())
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await webSocketClient.StartOrFail().ConfigureAwait(false);
                return;
            }
            catch (WebsocketException e)
            {
                Logger.Info(
                    "Failed to connect to websocket, retrying in {RetryDelay} ({Message})",
                    retryDelay,
                    e.Message
                );

                if (i == delays.Length - 1)
                {
                    throw;
                }
            }
        }
    }

    public override async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await webSocketClient.Stop(WebSocketCloseStatus.NormalClosure, string.Empty).ConfigureAwait(false);
    }

    /// <summary>
    /// Queues a prompt. If cancelled while the request is in flight, interrupts ComfyUI before throwing.
    /// </summary>
    public async Task<ComfyTask> QueuePromptAsync(
        Dictionary<string, ComfyNode> nodes,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Registered before posting, since ComfyUI can send this prompt's websocket messages
        // before the /prompt response arrives, such as when every node is cached.
        var request = new ComfyPromptRequest
        {
            ClientId = ClientId,
            PromptId = Guid.NewGuid().ToString(),
            Prompt = nodes,
        };
        var task = RegisterPromptTask(request.PromptId);

        ComfyPromptResponse result;
        try
        {
            result = await comfyApi.PostPrompt(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            UnregisterPromptTask(task);

            // ComfyUI may have accepted the prompt before the request was aborted
            if (e is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                await InterruptCancelledPromptAsync(task).ConfigureAwait(false);
            }
            throw;
        }

        if (result.PromptId == task.Id)
        {
            return task;
        }

        // The server assigned its own id
        UnregisterPromptTask(task);
        return RegisterPromptTask(result.PromptId);
    }

    /// <summary>
    /// Waits for a queued prompt to finish. If cancelled, interrupts ComfyUI before throwing.
    /// </summary>
    /// <exception cref="ComfyNodeException">A node failed while executing the prompt</exception>
    public async Task WaitForPromptAsync(ComfyTask task, CancellationToken cancellationToken = default)
    {
        try
        {
            await task.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await InterruptCancelledPromptAsync(task).ConfigureAwait(false);
            throw;
        }
    }

    private async Task InterruptCancelledPromptAsync(ComfyTask task)
    {
        Logger.Info("Prompt {PromptId} cancelled, interrupting ComfyUI", task.Id);

        // The caller's token is already cancelled
        using var interruptCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await InterruptPromptAsync(interruptCts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Logger.Warn(e, "Failed to interrupt prompt {PromptId}", task.Id);
        }
    }

    private ComfyTask RegisterPromptTask(string promptId)
    {
        var task = new ComfyTask(promptId);
        PromptTasks[promptId] = task;
        currentPromptTask = task;
        return task;
    }

    private void UnregisterPromptTask(ComfyTask task)
    {
        PromptTasks.TryRemove(task.Id, out _);
        if (currentPromptTask == task)
        {
            currentPromptTask = null;
        }
        task.Dispose();
    }

    public async Task InterruptPromptAsync(CancellationToken cancellationToken = default)
    {
        await comfyApi.PostInterrupt(cancellationToken).ConfigureAwait(false);

        // Set the current task to null, and remove it from the dictionary
        if (currentPromptTask is { } task)
        {
            PromptTasks.TryRemove(task.Id, out _);
            task.TrySetCanceled(cancellationToken);
            task.Dispose();
            currentPromptTask = null;
        }
    }

    // Upload images
    public Task<ComfyUploadImageResponse> UploadImageAsync(
        Stream image,
        string fileName,
        CancellationToken cancellationToken = default
    )
    {
        var streamPart = new StreamPart(image, fileName);
        return comfyApi.PostUploadImage(streamPart, "true", "input", "Inference", cancellationToken);
    }

    /// <summary>
    /// Upload a file to the server at the given relative path from server's root
    /// </summary>
    public async Task UploadFileAsync(
        string sourcePath,
        string destinationRelativePath,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Currently there is no api, so we do a local file copy
        if (LocalServerPath is null)
        {
            throw new InvalidOperationException("LocalServerPath is not set");
        }

        var sourceFile = new FilePath(sourcePath);
        var destFile = LocalServerPath.JoinFile(destinationRelativePath);

        Logger.Info("Copying file from {Source} to {Dest}", sourcePath, destFile);

        if (!sourceFile.Exists)
        {
            throw new FileNotFoundException("Source file does not exist", sourcePath);
        }

        destFile.Directory?.Create();

        await sourceFile.CopyToAsync(destFile, true).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, List<ComfyImage>?>> GetImagesForExecutedPromptAsync(
        string promptId,
        CancellationToken cancellationToken = default
    )
    {
        // Get history for images
        var history = await comfyApi.GetHistory(promptId, cancellationToken).ConfigureAwait(false);

        // Get the current prompt history
        var current = history[promptId];

        var dict = new Dictionary<string, List<ComfyImage>?>();
        foreach (var (nodeKey, output) in current.Outputs)
        {
            dict[nodeKey] = output.Images;
        }
        return dict;
    }

    public async Task<Stream> GetImageStreamAsync(
        ComfyImage comfyImage,
        CancellationToken cancellationToken = default
    )
    {
        var response = await comfyApi
            .GetImage(comfyImage.FileName, comfyImage.SubFolder, comfyImage.Type, cancellationToken)
            .ConfigureAwait(false);
        return response;
    }

    /// <summary>
    /// Get a list of strings representing available model names
    /// </summary>
    public Task<List<string>?> GetModelNamesAsync(CancellationToken cancellationToken = default)
    {
        return GetNodeOptionNamesAsync("CheckpointLoaderSimple", "ckpt_name", cancellationToken);
    }

    /// <summary>
    /// Get a list of strings representing available sampler names
    /// </summary>
    public Task<List<string>?> GetSamplerNamesAsync(CancellationToken cancellationToken = default)
    {
        return GetNodeOptionNamesAsync("KSampler", "sampler_name", cancellationToken);
    }

    /// <summary>
    /// Get a list of strings representing available options of a given node
    /// </summary>
    public async Task<List<string>?> GetNodeOptionNamesAsync(
        string nodeName,
        string optionName,
        CancellationToken cancellationToken = default
    )
    {
        var response = await comfyApi.GetObjectInfo(nodeName, cancellationToken).ConfigureAwait(false);

        var info = response[nodeName];
        return info.Input.GetRequiredValueAsNestedList(optionName);
    }

    /// <summary>
    /// Get a list of strings representing available optional options of a given node
    /// </summary>
    public async Task<List<string>?> GetOptionalNodeOptionNamesAsync(
        string nodeName,
        string optionName,
        CancellationToken cancellationToken = default
    )
    {
        var response = await comfyApi.GetObjectInfo(nodeName, cancellationToken).ConfigureAwait(false);

        var info = response.GetValueOrDefault(nodeName);

        return info?.Input.GetOptionalValueAsNestedList(optionName);
    }

    public async Task<List<string>?> GetRequiredNodeOptionNamesFromOptionalNodeAsync(
        string nodeName,
        string optionName,
        CancellationToken cancellationToken = default
    )
    {
        var response = await comfyApi.GetObjectInfo(nodeName, cancellationToken).ConfigureAwait(false);

        var info = response.GetValueOrDefault(nodeName);

        return info?.Input.GetRequiredValueAsNestedList(optionName);
    }

    protected override void Dispose(bool disposing)
    {
        if (isDisposed)
            return;
        webSocketClient.Dispose();
        isDisposed = true;
    }
}
