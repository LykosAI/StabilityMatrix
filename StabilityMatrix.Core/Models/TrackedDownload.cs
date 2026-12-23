using System.Diagnostics.CodeAnalysis;
using System.Security.Authentication;
using System.Text.Json.Serialization;
using AsyncAwaitBestPractices;
using NLog;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Progress;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Core.Models;

public class TrackedDownload
{
    internal object StateGate { get; } = new();
    internal Task? CurrentTask => downloadTask;
    internal bool IsPauseCompleting => downloadPauseTokenSource?.IsCancellationRequested == true;
    internal bool HasPendingRetry => retryDelayCancellationTokenSource is not null;

    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    [JsonIgnore]
    private IDownloadService? downloadService;

    [JsonIgnore]
    private Task? downloadTask;

    [JsonIgnore]
    private CancellationTokenSource? downloadCancellationTokenSource;

    [JsonIgnore]
    private CancellationTokenSource? downloadPauseTokenSource;

    [JsonIgnore]
    private CancellationTokenSource AggregateCancellationTokenSource =>
        CancellationTokenSource.CreateLinkedTokenSource(
            downloadCancellationTokenSource?.Token ?? CancellationToken.None,
            downloadPauseTokenSource?.Token ?? CancellationToken.None
        );

    public required Guid Id { get; init; }

    public required Uri SourceUrl { get; init; }

    public Uri? RedirectedUrl { get; init; }

    public required DirectoryPath DownloadDirectory { get; init; }

    public required string FileName { get; init; }

    public required string TempFileName { get; init; }

    public string? ExpectedHashSha256 { get; set; }

    /// <summary>
    /// Whether to auto-extract the archive after download
    /// </summary>
    public bool AutoExtractArchive { get; set; }

    /// <summary>
    /// Optional relative path to extract the archive to, if AutoExtractArchive is true
    /// </summary>
    public string? ExtractRelativePath { get; set; }

    [JsonIgnore]
    [MemberNotNullWhen(true, nameof(ExpectedHashSha256))]
    public bool ValidateHash => ExpectedHashSha256 is not null;

    [JsonConverter(typeof(JsonStringEnumConverter<ProgressState>))]
    public ProgressState ProgressState { get; set; } = ProgressState.Inactive;

    public List<string> ExtraCleanupFileNames { get; init; } = new();

    // Used for restoring progress on load
    public long DownloadedBytes { get; set; }
    public long TotalBytes { get; set; }

    /// <summary>
    /// Optional context action to be invoked on completion
    /// </summary>
    public IContextAction? ContextAction { get; set; }

    [JsonIgnore]
    public Exception? Exception { get; private set; }

    private const int MaxRetryAttempts = 3;
    private int attempts;
    private CancellationTokenSource? retryDelayCancellationTokenSource;

    #region Events
    public event EventHandler<ProgressReport>? ProgressUpdate;

    private void OnProgressUpdate(ProgressReport e)
    {
        // Update downloaded and total bytes
        DownloadedBytes = Convert.ToInt64(e.Current);
        TotalBytes = Convert.ToInt64(e.Total);

        ProgressUpdate?.Invoke(this, e);
    }

    public event EventHandler<ProgressState>? ProgressStateChanging;

    private void OnProgressStateChanging(ProgressState e)
    {
        Logger.Debug("Download {Download}: State changing to {State}", FileName, e);

        ProgressStateChanging?.Invoke(this, e);
    }

    public event EventHandler<ProgressState>? ProgressStateChanged;

    private void OnProgressStateChanged(ProgressState e)
    {
        Logger.Debug("Download {Download}: State changed to {State}", FileName, e);

        ProgressStateChanged?.Invoke(this, e);
    }
    #endregion

    [MemberNotNull(nameof(downloadService))]
    private void EnsureDownloadService()
    {
        if (downloadService == null)
        {
            throw new InvalidOperationException("Download service is not set.");
        }
    }

    private void CancelRetryDelay()
    {
        retryDelayCancellationTokenSource?.Cancel();
        retryDelayCancellationTokenSource?.Dispose();
        retryDelayCancellationTokenSource = null;
    }

    private async Task StartDownloadTask(long resumeFromByte, CancellationToken cancellationToken)
    {
        var progress = new Progress<ProgressReport>(OnProgressUpdate);

        DownloadDirectory.Create();

        await downloadService!
            .ResumeDownloadToFileAsync(
                SourceUrl.ToString(),
                DownloadDirectory.JoinFile(TempFileName),
                resumeFromByte,
                progress,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);

        // If hash validation is enabled, validate the hash
        if (ValidateHash)
        {
            OnProgressUpdate(new ProgressReport(0, isIndeterminate: true, type: ProgressType.Hashing));
            var hash = await FileHash
                .GetSha256Async(DownloadDirectory.JoinFile(TempFileName), progress)
                .ConfigureAwait(false);
            if (hash != ExpectedHashSha256?.ToLowerInvariant())
            {
                throw new Exception(
                    $"Hash validation for {FileName} failed, expected {ExpectedHashSha256} but got {hash}"
                );
            }
        }

        // Rename the temp file to the final file
        var tempFile = DownloadDirectory.JoinFile(TempFileName);
        var finalFile = tempFile.Rename(FileName);

        // If auto-extract is enabled, extract the archive
        if (AutoExtractArchive)
        {
            OnProgressUpdate(new ProgressReport(0, isIndeterminate: true, type: ProgressType.Extract));

            var extractDirectory = string.IsNullOrWhiteSpace(ExtractRelativePath)
                ? DownloadDirectory
                : DownloadDirectory.JoinDir(ExtractRelativePath);

            extractDirectory.Create();

            await ArchiveHelper
                .Extract7Z(finalFile, extractDirectory, new Progress<ProgressReport>(OnProgressUpdate))
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// This is only intended for use by the download service.
    /// Please use <see cref="TrackedDownloadService"/>.TryStartDownload instead.
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    internal void Start()
    {
        lock (StateGate)
        {
            if (ProgressState != ProgressState.Inactive && ProgressState != ProgressState.Pending)
            {
                throw new InvalidOperationException(
                    $"Download state must be inactive or pending to start, not {ProgressState}"
                );
            }
            // Cancel any pending auto-retry delay (defensive: Start() accepts Inactive state).
            CancelRetryDelay();

            Logger.Debug("Starting download {Download}", FileName);

            EnsureDownloadService();

            downloadCancellationTokenSource = new CancellationTokenSource();
            downloadPauseTokenSource = new CancellationTokenSource();

            downloadTask = StartDownloadTask(0, AggregateCancellationTokenSource.Token)
                .ContinueWith(OnDownloadTaskCompleted);

            OnProgressStateChanging(ProgressState.Working);
            ProgressState = ProgressState.Working;
            OnProgressStateChanged(ProgressState);
        }
    }

    internal void Resume()
    {
        lock (StateGate)
        {
            // Cancel any pending auto-retry delay since we're resuming now.
            CancelRetryDelay();

            if (
                ProgressState != ProgressState.Inactive
                && ProgressState != ProgressState.Paused
                && ProgressState != ProgressState.Pending
            )
            {
                Logger.Warn(
                    "Attempted to resume download {Download} but it is not paused ({State})",
                    FileName,
                    ProgressState
                );
                return;
            }
            Logger.Debug("Resuming download {Download}", FileName);

            // Read the temp file to get the current size
            var tempSize = 0L;

            var tempFile = DownloadDirectory.JoinFile(TempFileName);
            if (tempFile.Exists)
            {
                tempSize = tempFile.Info.Length;
            }

            EnsureDownloadService();

            downloadCancellationTokenSource = new CancellationTokenSource();
            downloadPauseTokenSource = new CancellationTokenSource();

            downloadTask = StartDownloadTask(tempSize, AggregateCancellationTokenSource.Token)
                .ContinueWith(OnDownloadTaskCompleted);

            OnProgressStateChanging(ProgressState.Working);
            ProgressState = ProgressState.Working;
            OnProgressStateChanged(ProgressState);
        }
    }

    public void Pause()
    {
        lock (StateGate)
        {
            // Cancel any pending auto-retry delay.
            CancelRetryDelay();

            if (ProgressState != ProgressState.Working)
            {
                Logger.Warn(
                    "Attempted to pause download {Download} but it is not in progress ({State})",
                    FileName,
                    ProgressState
                );
                return;
            }

            Logger.Debug("Pausing download {Download}", FileName);
            downloadPauseTokenSource?.Cancel();
            OnProgressStateChanging(ProgressState.Paused);
            ProgressState = ProgressState.Paused;
            OnProgressStateChanged(ProgressState);
        }
    }

    /// <summary>
    /// Cleans up temp file and all sidecar files (e.g. .cm-info.json, preview image)
    /// for a download that has already failed and will not be retried.
    /// This transitions the state to <see cref="ProgressState.Cancelled"/> so the
    /// service removes the tracking entry.
    /// </summary>
    public void Dismiss()
    {
        lock (StateGate)
        {
            if (ProgressState != ProgressState.Failed)
            {
                Logger.Warn(
                    "Attempted to dismiss download {Download} but it is not in a failed state ({State})",
                    FileName,
                    ProgressState
                );
                return;
            }

            Logger.Debug("Dismissing failed download {Download}", FileName);

            DoCleanup();

            OnProgressStateChanging(ProgressState.Cancelled);
            ProgressState = ProgressState.Cancelled;
            OnProgressStateChanged(ProgressState);
        }
    }

    /// <summary>
    /// Cancels a non-active download whose target file is being taken over by a newer
    /// download for the same directory and file name. Deletes the temp file but keeps
    /// sidecar files (.cm-info.json, preview image), which now belong to the new download —
    /// unlike <see cref="Cancel"/>, which would delete them out from under it.
    /// </summary>
    public void Supersede()
    {
        lock (StateGate)
        {
            if (
                ProgressState is not (ProgressState.Inactive or ProgressState.Paused or ProgressState.Pending)
            )
            {
                Logger.Warn(
                    "Attempted to supersede download {Download} but it is active ({State})",
                    FileName,
                    ProgressState
                );
                return;
            }

            CancelRetryDelay();

            Logger.Debug("Superseding download {Download}", FileName);

            if (downloadTask is null)
                DoCleanup(includeExtraCleanupFiles: false);

            OnProgressStateChanging(ProgressState.Cancelled);
            ProgressState = ProgressState.Cancelled;
            OnProgressStateChanged(ProgressState);
        }
    }

    public void Cancel()
    {
        lock (StateGate)
        {
            if (
                ProgressState
                is not (ProgressState.Working or ProgressState.Inactive or ProgressState.Pending)
            )
            {
                Logger.Warn(
                    "Attempted to cancel download {Download} but it is not in progress ({State})",
                    FileName,
                    ProgressState
                );
                return;
            }

            // Cancel any pending auto-retry delay.
            CancelRetryDelay();

            Logger.Debug("Cancelling download {Download}", FileName);

            // Cancel token if it exists
            if (ProgressState != ProgressState.Pending && downloadCancellationTokenSource is { } token)
            {
                token.Cancel();
            }
            // Otherwise handle it manually
            else
            {
                DoCleanup();

                OnProgressStateChanging(ProgressState.Cancelled);
                ProgressState = ProgressState.Cancelled;
                OnProgressStateChanged(ProgressState);
            }
        }
    }

    public void SetPending()
    {
        lock (StateGate)
        {
            if (ProgressState is not (ProgressState.Inactive or ProgressState.Paused))
                return;

            OnProgressStateChanging(ProgressState.Pending);
            ProgressState = ProgressState.Pending;
            OnProgressStateChanged(ProgressState);
        }
    }

    /// <summary>
    /// Deletes the temp file and, optionally, any extra cleanup files (e.g. sidecar metadata).
    /// Pass <paramref name="includeExtraCleanupFiles"/> as <c>false</c> when the download
    /// failed but may be retried — sidecar files (.cm-info.json, preview image) should survive
    /// so a manual retry doesn't need to recreate them.
    /// </summary>
    private void DoCleanup(bool includeExtraCleanupFiles = true)
    {
        try
        {
            DownloadDirectory.JoinFile(TempFileName).Delete();
        }
        catch (IOException)
        {
            Logger.Warn("Failed to delete temp file {TempFile}", TempFileName);
        }

        if (!includeExtraCleanupFiles)
            return;

        foreach (var extraFile in ExtraCleanupFileNames)
        {
            try
            {
                DownloadDirectory.JoinFile(extraFile).Delete();
            }
            catch (IOException)
            {
                Logger.Warn("Failed to delete extra cleanup file {ExtraFile}", extraFile);
            }
        }
    }

    /// <summary>
    /// Returns true for transient network/SSL exceptions that are safe to retry (ie: VPN tunnel resets or TLS re-key failures)
    /// (IOException, AuthenticationException, or either wrapped in an AggregateException).
    /// </summary>
    private static bool IsTransientNetworkException(Exception? ex) =>
        ex is IOException or AuthenticationException
        || ex?.InnerException is IOException or AuthenticationException
        || ex is AggregateException ae
            && ae.InnerExceptions.Any(e => e is IOException or AuthenticationException);

    /// <summary>
    /// Invoked by the task's completion callback
    /// </summary>
    private void OnDownloadTaskCompleted(Task task)
    {
        lock (StateGate)
        {
            // A paused transfer can be superseded while cancellation is winding down.
            // Its completion must not re-publish a state or recreate its tracking entry.
            if (ProgressState == ProgressState.Cancelled)
            {
                DoCleanup(includeExtraCleanupFiles: false);
                downloadTask = null;
                downloadCancellationTokenSource = null;
                downloadPauseTokenSource = null;
                return;
            }

            // Closing a cancelled network stream can fault with IOException instead of cancellation.
            var cancelled = downloadCancellationTokenSource?.IsCancellationRequested == true;
            if (
                task.IsCanceled
                || ((IsPauseCompleting || cancelled) && IsTransientNetworkException(task.Exception))
            )
            {
                // If the task was cancelled, set the state to cancelled
                if (cancelled)
                {
                    OnProgressStateChanging(ProgressState.Cancelled);
                    ProgressState = ProgressState.Cancelled;
                }
                // If the task was not cancelled, set the state to paused
                else if (downloadPauseTokenSource?.IsCancellationRequested == true)
                {
                    OnProgressStateChanging(ProgressState.Inactive);
                    ProgressState = ProgressState.Inactive;
                }
                else
                {
                    throw new InvalidOperationException(
                        "Download task was cancelled but neither cancellation token was cancelled."
                    );
                }
            }
            // For faulted
            else if (task.IsFaulted)
            {
                // Set the exception
                Exception = task.Exception;

                if (IsTransientNetworkException(Exception) && attempts < MaxRetryAttempts)
                {
                    attempts++;
                    Logger.Warn(
                        "Download {Download} failed with {Exception}, retrying ({Attempt})",
                        FileName,
                        Exception,
                        attempts
                    );

                    // Exponential backoff: 2 s → 4 s → 8 s, capped at 30 s, ±500 ms jitter.
                    // Gives the VPN tunnel time to re-key/re-route before reconnecting,
                    // which prevents the retry from hitting the same torn connection.
                    var delayMs =
                        (int)Math.Min(2000 * Math.Pow(2, attempts - 1), 30_000)
                        + Random.Shared.Next(-500, 500);
                    Logger.Debug(
                        "Download {Download} retrying in {Delay}ms (attempt {Attempt}/{MaxAttempts})",
                        FileName,
                        delayMs,
                        attempts,
                        MaxRetryAttempts
                    );

                    // Persist Inactive to disk before the delay so a restart during backoff loads it as resumable.
                    OnProgressStateChanging(ProgressState.Inactive);
                    ProgressState = ProgressState.Inactive;
                    OnProgressStateChanged(ProgressState.Inactive);

                    // Clean up the completed task resources; Resume() will create new ones.
                    downloadTask = null;
                    downloadCancellationTokenSource = null;
                    downloadPauseTokenSource = null;

                    // Schedule the retry with a cancellation token so Cancel/Pause can abort the delay.
                    retryDelayCancellationTokenSource?.Dispose();
                    retryDelayCancellationTokenSource = new CancellationTokenSource();
                    var retryToken = retryDelayCancellationTokenSource.Token;
                    Task.Delay(Math.Max(delayMs, 0), retryToken)
                        .ContinueWith(t =>
                        {
                            lock (StateGate)
                            {
                                if (t.IsCompletedSuccessfully && !retryToken.IsCancellationRequested)
                                    Resume();
                            }
                        })
                        .SafeFireAndForget();
                    return;
                }

                Logger.Warn(Exception, "Download {Download} failed", FileName);

                OnProgressStateChanging(ProgressState.Failed);
                ProgressState = ProgressState.Failed;
            }
            // Otherwise success
            else
            {
                OnProgressStateChanging(ProgressState.Success);
                ProgressState = ProgressState.Success;
            }

            // For cancelled, delete the temp file and any sidecar metadata.
            // For failed, only delete the temp file — sidecar files (.cm-info.json, preview image)
            // are preserved so a manual retry doesn't need to recreate them.
            if (ProgressState is ProgressState.Cancelled)
            {
                DoCleanup();
            }
            else if (ProgressState is ProgressState.Failed)
            {
                DoCleanup(includeExtraCleanupFiles: false);
            }
            // For pause, just do nothing

            OnProgressStateChanged(ProgressState);

            // Dispose of the task and cancellation token
            downloadTask = null;
            downloadCancellationTokenSource = null;
            downloadPauseTokenSource = null;
        }
    }

    internal void ResetAttempts()
    {
        attempts = 0;
        ProgressState = ProgressState.Inactive;
    }

    public void SetDownloadService(IDownloadService service)
    {
        downloadService = service;
    }
}
