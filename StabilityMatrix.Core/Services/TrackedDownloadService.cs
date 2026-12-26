using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AsyncAwaitBestPractices;
using Microsoft.Extensions.Logging;
using StabilityMatrix.Core.Helper;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Progress;

namespace StabilityMatrix.Core.Services;

public class TrackedDownloadService : ITrackedDownloadService, IDisposable
{
    private readonly ILogger<TrackedDownloadService> logger;
    private readonly IDownloadService downloadService;
    private readonly ISettingsManager settingsManager;
    private readonly IModelIndexService modelIndexService;

    private readonly ConcurrentDictionary<Guid, (TrackedDownload Download, FileStream Stream)> downloads =
        new();
    private readonly ConcurrentQueue<(TrackedDownload Download, bool Resume)> pendingDownloads = new();
    private readonly object admissionGate = new();
    private readonly HashSet<Guid> admittedDownloads = [];
    private readonly SemaphoreSlim queueProcessor = new(1, 1);
    private volatile bool disposed;

    public IEnumerable<TrackedDownload> Downloads => downloads.Values.Select(x => x.Download);
    public IEnumerable<TrackedDownload> PendingDownloads =>
        pendingDownloads
            .Select(entry => entry.Download)
            .Where(download => download.ProgressState == ProgressState.Pending);

    /// <inheritdoc />
    public event EventHandler<TrackedDownload>? DownloadAdded;
    public event EventHandler<TrackedDownload>? DownloadStarted;

    private int MaxConcurrentDownloads { get; set; }

    public int ActiveDownloads =>
        downloads.Count(kvp => kvp.Value.Download.ProgressState == ProgressState.Working);

    public TrackedDownloadService(
        ILogger<TrackedDownloadService> logger,
        IDownloadService downloadService,
        IModelIndexService modelIndexService,
        ISettingsManager settingsManager
    )
    {
        this.logger = logger;
        this.downloadService = downloadService;
        this.settingsManager = settingsManager;
        this.modelIndexService = modelIndexService;

        // Index for in-progress downloads when library dir loaded
        settingsManager.RegisterOnLibraryDirSet(path =>
        {
            var downloadsDir = new DirectoryPath(settingsManager.DownloadsDirectory);
            // Ignore if not exist
            if (!downloadsDir.Exists)
                return;

            try
            {
                LoadInProgressDownloads(downloadsDir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A disconnected or locked drive can report the folder as present and still fail to list it
                logger.LogWarning(
                    e,
                    "Could not load in-progress downloads from {DownloadsDir}",
                    downloadsDir.FullPath
                );
            }
        });

        MaxConcurrentDownloads = settingsManager.Settings.MaxConcurrentDownloads;
    }

    private void OnDownloadAdded(TrackedDownload download)
    {
        logger.LogInformation("Download added: ({Download}, {State})", download.Id, download.ProgressState);
        DownloadAdded?.Invoke(this, download);
    }

    private void OnDownloadStarted(TrackedDownload download)
    {
        logger.LogInformation("Download started: ({Download}, {State})", download.Id, download.ProgressState);
        DownloadStarted?.Invoke(this, download);
    }

    /// <summary>
    /// Creates a new tracked download with backed json file and adds it to the dictionary.
    /// </summary>
    /// <param name="download"></param>
    private void AddDownload(TrackedDownload download)
    {
        // Set download service
        download.SetDownloadService(downloadService);

        // Create json file
        var downloadsDir = new DirectoryPath(settingsManager.DownloadsDirectory);
        downloadsDir.Create();
        var jsonFile = downloadsDir.JoinFile($"{download.Id}.json");
        var jsonFileStream = jsonFile.Info.Open(FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);

        // Serialize to json
        var json = JsonSerializer.Serialize(download);
        jsonFileStream.Write(Encoding.UTF8.GetBytes(json));
        jsonFileStream.Flush();

        // Add to dictionary
        downloads.TryAdd(download.Id, (download, jsonFileStream));

        // Connect to state changed event to update json file
        AttachHandlers(download);

        OnDownloadAdded(download);
    }

    public Task TryStartDownload(TrackedDownload download) => StartOrQueue(download, resume: false);

    public async Task TryResumeDownload(TrackedDownload download)
    {
        // Pause signals cancellation before the old transfer has left the temp file.
        Task? stopping;
        lock (download.StateGate)
        {
            stopping = download.ProgressState == ProgressState.Paused ? download.CurrentTask : null;
        }

        if (stopping is not null)
            await stopping.ConfigureAwait(false);

        await StartOrQueue(download, resume: true).ConfigureAwait(false);
    }

    private Task StartOrQueue(TrackedDownload download, bool resume)
    {
        lock (download.StateGate)
        {
            // A pending item already has a queue entry. The drain owns that entry.
            if (
                disposed
                || !downloads.ContainsKey(download.Id)
                || (
                    download.ProgressState != ProgressState.Inactive
                    && !(resume && download.ProgressState == ProgressState.Paused)
                )
            )
            {
                return Task.CompletedTask;
            }

            if (TryAdmit(download))
            {
                StartAdmittedDownload(download, resume);
            }
            else
            {
                logger.LogDebug("Download {Download} is pending", download.FileName);
                download.SetPending();
                pendingDownloads.Enqueue((download, resume));
                SchedulePendingDownloads();
            }
        }

        return Task.CompletedTask;
    }

    private bool TryAdmit(TrackedDownload download)
    {
        lock (admissionGate)
        {
            if (admittedDownloads.Contains(download.Id))
                return true;

            if (MaxConcurrentDownloads > 0 && admittedDownloads.Count >= MaxConcurrentDownloads)
                return false;

            admittedDownloads.Add(download.Id);
            return true;
        }
    }

    private bool HasCapacity()
    {
        lock (admissionGate)
        {
            return MaxConcurrentDownloads <= 0 || admittedDownloads.Count < MaxConcurrentDownloads;
        }
    }

    private void ReleaseAdmission(TrackedDownload download)
    {
        lock (admissionGate)
        {
            admittedDownloads.Remove(download.Id);
        }
    }

    private void StartAdmittedDownload(TrackedDownload download, bool resume)
    {
        try
        {
            logger.LogDebug(
                "{Action} download {Download}",
                resume ? "Resuming" : "Starting",
                download.FileName
            );

            if (resume)
                download.Resume();
            else
                download.Start();

            OnDownloadStarted(download);
        }
        finally
        {
            if (download.CurrentTask is null)
                ReleaseAdmission(download);
        }
    }

    public Task TryRestartDownload(TrackedDownload download)
    {
        lock (download.StateGate)
        {
            if (
                disposed
                || download.ProgressState != ProgressState.Failed
                || downloads.ContainsKey(download.Id)
            )
                return Task.CompletedTask;

            var downloadsDir = new DirectoryPath(settingsManager.DownloadsDirectory);
            downloadsDir.Create();
            var jsonFile = downloadsDir.JoinFile($"{download.Id}.json");
            var stream = jsonFile.Info.Open(FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            try
            {
                download.ResetAttempts();
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(download));
                stream.Flush();
                downloads.TryAdd(download.Id, (download, stream));
            }
            catch
            {
                download.ProgressState = ProgressState.Failed;
                stream.Dispose();
                throw;
            }

            return StartOrQueue(download, resume: true);
        }
    }

    public void UpdateMaxConcurrentDownloads(int newMax)
    {
        lock (admissionGate)
        {
            if (MaxConcurrentDownloads == newMax)
                return;

            logger.LogInformation(
                "Updating max concurrent downloads from {OldMax} to {NewMax}",
                MaxConcurrentDownloads,
                newMax
            );
            MaxConcurrentDownloads = newMax;
        }

        SchedulePendingDownloads();
    }

    /// <summary>
    /// Update the json file for the download.
    /// </summary>
    private void UpdateJsonForDownload(TrackedDownload download)
    {
        // Hold the same lock as terminal removal, from lookup through flush.
        lock (download.StateGate)
        {
            if (!downloads.TryGetValue(download.Id, out var downloadInfo))
                return;

            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(download);
            var (_, fs) = downloadInfo;
            fs.Seek(0, SeekOrigin.Begin);
            fs.Write(jsonBytes);
            fs.SetLength(jsonBytes.Length);
            fs.Flush();
        }
    }

    private void AttachHandlers(TrackedDownload download)
    {
        download.ProgressStateChanged += TrackedDownload_OnProgressStateChanged;
    }

    private void SchedulePendingDownloads()
    {
        // Do not take another item's state lock on the caller's state-change stack.
        Task.Run(ProcessPendingDownloads)
            .SafeFireAndForget(onException: exception =>
                logger.LogError(exception, "Failed to process queued downloads")
            );
    }

    internal async Task ProcessPendingDownloads()
    {
        await queueProcessor.WaitAsync().ConfigureAwait(false);
        try
        {
            while (!disposed && HasCapacity() && pendingDownloads.TryDequeue(out var entry))
            {
                var nextDownload = entry.Download;
                lock (nextDownload.StateGate)
                {
                    if (disposed)
                        return;

                    if (
                        nextDownload.ProgressState != ProgressState.Pending
                        || !downloads.ContainsKey(nextDownload.Id)
                    )
                    {
                        continue;
                    }

                    if (!TryAdmit(nextDownload))
                    {
                        // Another submission took the free slot. Its completion will retry the queue.
                        pendingDownloads.Enqueue(entry);
                        return;
                    }

                    try
                    {
                        StartAdmittedDownload(nextDownload, entry.Resume);
                    }
                    catch (Exception exception)
                    {
                        logger.LogError(
                            exception,
                            "Failed to start queued download {Download}",
                            nextDownload.Id
                        );
                    }
                }
            }
        }
        finally
        {
            queueProcessor.Release();
        }
    }

    /// <summary>
    /// Handler when the download's state changes
    /// </summary>
    private void TrackedDownload_OnProgressStateChanged(object? sender, ProgressState e)
    {
        if (sender is not TrackedDownload download)
        {
            return;
        }

        if (e is ProgressState.Success or ProgressState.Failed or ProgressState.Cancelled)
        {
            try
            {
                lock (download.StateGate)
                {
                    if (downloads.TryRemove(download.Id, out var downloadInfo))
                    {
                        downloadInfo.Stream.Dispose();
                        new DirectoryPath(settingsManager.DownloadsDirectory)
                            .JoinFile($"{download.Id}.json")
                            .Delete();
                        logger.LogDebug("Removed download {Download}", download.FileName);
                    }
                }
            }
            finally
            {
                if (
                    e == ProgressState.Cancelled
                    && download.IsPauseCompleting
                    && download.CurrentTask is { } stopping
                )
                    ReleaseAfterSupersession(download, stopping)
                        .SafeFireAndForget(onException: ex =>
                            logger.LogError(ex, "Failed to close superseded download {Download}", download.Id)
                        );
                else
                    ReleaseAndDrain(download);
            }
        }
        else
        {
            try
            {
                UpdateJsonForDownload(download);
            }
            finally
            {
                if (e == ProgressState.Inactive && download.IsPauseCompleting)
                    ReleaseAndDrain(download);
            }
        }

        // On successes, run the continuation action
        if (e == ProgressState.Success)
        {
            if (download.ContextAction is not null)
            {
                logger.LogDebug("Running context action for {Download}", download.FileName);
            }

            switch (download.ContextAction)
            {
                case CivitPostDownloadContextAction action:
                    action.Invoke(settingsManager, modelIndexService);
                    break;
                case ModelPostDownloadContextAction action:
                    action.Invoke(modelIndexService);
                    break;
            }
        }
    }

    private async Task ReleaseAfterSupersession(TrackedDownload download, Task stopping)
    {
        try
        {
            await stopping.ConfigureAwait(false);
        }
        finally
        {
            ReleaseAndDrain(download);
        }
    }

    private void ReleaseAndDrain(TrackedDownload download)
    {
        ReleaseAdmission(download);
        if (!disposed)
            SchedulePendingDownloads();
    }

    private void LoadInProgressDownloads(DirectoryPath downloadsDir)
    {
        // FullPath, since DirectoryPath is IEnumerable and the log formatter would list its contents
        logger.LogDebug("Indexing in-progress downloads at {DownloadsDir}...", downloadsDir.FullPath);

        var jsonFiles = downloadsDir.Info.EnumerateFiles("*.json", EnumerationOptionConstants.TopLevelOnly);

        // Add to dictionary, the file name is the guid
        foreach (var file in jsonFiles)
        {
            // Try to get a shared write handle
            try
            {
                var fileStream = file.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.Read);

                // Deserialize json and add to dictionary
                var download = JsonSerializer.Deserialize<TrackedDownload>(fileStream)!;

                // If the download is marked as working, pause it
                if (download.ProgressState is ProgressState.Working or ProgressState.Pending)
                {
                    download.ProgressState = ProgressState.Paused;
                }
                else if (
                    download.ProgressState != ProgressState.Inactive
                    && download.ProgressState != ProgressState.Paused
                    && download.ProgressState != ProgressState.Pending
                )
                {
                    // If the download is not inactive, skip it
                    logger.LogWarning(
                        "Skipping download {Download} with state {State}",
                        download.FileName,
                        download.ProgressState
                    );
                    fileStream.Dispose();

                    // Delete json file
                    logger.LogDebug(
                        "Deleting json file for {Download} with unsupported state",
                        download.FileName
                    );
                    file.Delete();
                    continue;
                }

                download.SetDownloadService(downloadService);

                downloads.TryAdd(download.Id, (download, fileStream));

                if (download.ProgressState == ProgressState.Pending)
                {
                    pendingDownloads.Enqueue((download, download.DownloadedBytes > 0));
                }

                AttachHandlers(download);

                OnDownloadAdded(download);

                logger.LogDebug("Loaded in-progress download {Download}", download.FileName);
            }
            catch (Exception e)
            {
                logger.LogInformation(e, "Could not open file {File} for reading", file.Name);
            }
        }
    }

    public TrackedDownload NewDownload(Uri downloadUrl, FilePath downloadPath)
    {
        var download = new TrackedDownload
        {
            Id = Guid.NewGuid(),
            SourceUrl = downloadUrl,
            DownloadDirectory = downloadPath.Directory!,
            FileName = downloadPath.Name,
            TempFileName = NewTempFileName(downloadPath.Directory!),
        };

        AddDownload(download);

        return download;
    }

    /// <summary>
    /// Generate a new temp file name that is unique in the given directory.
    /// In format of "Unconfirmed {id}.smdownload"
    /// </summary>
    /// <param name="parentDir"></param>
    /// <returns></returns>
    private static string NewTempFileName(DirectoryPath parentDir)
    {
        FilePath? tempFile = null;

        for (var i = 0; i < 10; i++)
        {
            if (tempFile is { Exists: false })
            {
                return tempFile.Name;
            }
            var id = Random.Shared.Next(1000000, 9999999);
            tempFile = parentDir.JoinFile($"Unconfirmed {id}.smdownload");
        }

        throw new Exception("Failed to generate a unique temp file name.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        disposed = true;
        foreach (var download in Downloads)
        {
            lock (download.StateGate)
            {
                if (download.ProgressState != ProgressState.Working && !download.HasPendingRetry)
                    continue;

                try
                {
                    download.Pause();
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "Failed to pause download {Download}", download.FileName);
                }
            }
        }

        GC.SuppressFinalize(this);
    }
}
