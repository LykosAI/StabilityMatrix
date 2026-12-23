using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using StabilityMatrix.Avalonia.ViewModels.Progress;
using StabilityMatrix.Core.Models;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Progress;
using StabilityMatrix.Core.Models.Settings;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Tests.Models;

[TestClass]
public class TrackedDownloadLifecycleTests
{
    [TestMethod]
    public async Task DuplicateConcurrentSubmissionsUseOneSlotAndOneQueueEntry()
    {
        await using var fixture = new DownloadFixture();
        var first = fixture.NewDownload("first");
        var second = fixture.NewDownload("second");
        await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => Task.Run(() => fixture.Service.TryStartDownload(first)))
        );
        await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => Task.Run(() => fixture.Service.TryResumeDownload(second)))
        );
        Assert.AreEqual(1, fixture.Started.Count);
        Assert.AreEqual(1, fixture.Service.PendingDownloads.Count());

        var started = ObserveState(second, ProgressState.Working);
        first.Cancel();
        await started.WaitAsync(TimeSpan.FromSeconds(5));
        CollectionAssert.AreEqual(new[] { "/first", "/second" }, fixture.Started.ToArray());
    }

    [TestMethod]
    public async Task PausingKeepsSlotUntilTransferClosesAndResumeWaits()
    {
        await using var fixture = new DownloadFixture();
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        fixture.Transfer = async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) != 1)
            {
                await Task.Delay(Timeout.Infinite, token);
                return;
            }
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                closing.TrySetResult();
                await release.Task;
            }
        };
        var first = fixture.NewDownload("first");
        var second = fixture.NewDownload("second");
        await fixture.Service.TryStartDownload(first);
        await fixture.Service.TryStartDownload(second);
        first.Pause();
        await closing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var resume = fixture.Service.TryResumeDownload(first);
        try
        {
            Assert.IsFalse(resume.IsCompleted);
            Assert.AreEqual(ProgressState.Pending, second.ProgressState);
            var secondStarted = ObserveState(second, ProgressState.Working);
            var firstResumed = ObserveState(first, ProgressState.Working);
            release.TrySetResult();
            await resume.WaitAsync(TimeSpan.FromSeconds(5));
            // Either the queued item or the explicit resume can acquire the slot first.
            await Task.WhenAny(firstResumed, secondStarted).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, fixture.Service.ActiveDownloads);
            first.Cancel();
            await secondStarted.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    public async Task PauseWithIoFailureDoesNotScheduleAnAutomaticRetry()
    {
        await using var fixture = new DownloadFixture();
        var transfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Transfer = (path, token) =>
            path == "/first" ? transfer.Task : Task.Delay(Timeout.Infinite, token);
        var first = fixture.NewDownload("first");
        var second = fixture.NewDownload("second");
        await fixture.Service.TryStartDownload(first);
        var stopped = first.CurrentTask!;
        var started = ObserveState(second, ProgressState.Working);
        await fixture.Service.TryStartDownload(second);
        first.Pause();
        transfer.SetException(new IOException("Connection closed during pause"));
        await Task.WhenAll(stopped, started).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(ProgressState.Inactive, first.ProgressState);
        Assert.IsFalse(first.HasPendingRetry);
        Assert.AreEqual(1, fixture.Service.ActiveDownloads);
    }

    [TestMethod]
    public async Task SupersededPauseRetainsAdmissionUntilTransferCloses()
    {
        await using var fixture = new DownloadFixture();
        var transfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Transfer = (path, token) =>
            path == "/first" ? transfer.Task : Task.Delay(Timeout.Infinite, token);
        var first = fixture.NewDownload("first");
        var second = fixture.NewDownload("second");
        await fixture.Service.TryStartDownload(first);
        var stopped = first.CurrentTask!;
        var started = ObserveState(second, ProgressState.Working);
        var temp = Path.Combine(fixture.Directory.FullName, first.TempFileName);
        await File.WriteAllTextAsync(temp, "partial");
        first.Pause();
        first.Supersede();
        try
        {
            await fixture.Service.TryStartDownload(second);
            Assert.AreEqual(ProgressState.Pending, second.ProgressState);
            Assert.IsTrue(File.Exists(temp));
        }
        finally
        {
            transfer.TrySetCanceled();
            await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await started.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(File.Exists(temp));
        Assert.AreEqual(ProgressState.Cancelled, first.ProgressState);
    }

    [TestMethod]
    public async Task DisposeDoesNotStartPendingDownloadsWhenPauseCompletes()
    {
        await using var fixture = new DownloadFixture();
        var transfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Transfer = (path, token) =>
            path == "/first" ? transfer.Task : Task.Delay(Timeout.Infinite, token);
        var first = fixture.NewDownload("first");
        var second = fixture.NewDownload("second");
        await fixture.Service.TryStartDownload(first);
        var stopped = first.CurrentTask!;
        await fixture.Service.TryStartDownload(second);
        fixture.Service.Dispose();
        transfer.SetCanceled();
        await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Service.ProcessPendingDownloads().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(ProgressState.Pending, second.ProgressState);
        Assert.AreEqual(1, fixture.Started.Count);
    }

    [TestMethod]
    public async Task DisablingLimitDrainsPendingDownloads()
    {
        await using var fixture = new DownloadFixture();
        var first = fixture.NewDownload("first");
        var second = fixture.NewDownload("second");
        await fixture.Service.TryStartDownload(first);
        await fixture.Service.TryStartDownload(second);
        var started = ObserveState(second, ProgressState.Working);
        fixture.Service.UpdateMaxConcurrentDownloads(0);
        await started.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(2, fixture.Service.ActiveDownloads);
    }

    [TestMethod]
    public async Task ReducingLimitWaitsForExistingTransfers()
    {
        await using var fixture = new DownloadFixture(maxConcurrent: 2);
        var first = fixture.NewDownload("first");
        var second = fixture.NewDownload("second");
        var third = fixture.NewDownload("third");
        await fixture.Service.TryStartDownload(first);
        await fixture.Service.TryStartDownload(second);
        await fixture.Service.TryStartDownload(third);
        fixture.Service.UpdateMaxConcurrentDownloads(1);
        var firstStopped = ObserveState(first, ProgressState.Cancelled);
        first.Cancel();
        await firstStopped.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(ProgressState.Pending, third.ProgressState);
        var started = ObserveState(third, ProgressState.Working);
        second.Cancel();
        await started.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, fixture.Service.ActiveDownloads);
    }

    [TestMethod]
    public async Task ConcurrentTrackingWritesAndRemovalDoNotUseClosedStream()
    {
        await using var fixture = new DownloadFixture();
        var download = fixture.NewDownload("cancelled");
        var update = typeof(TrackedDownloadService).GetMethod(
            "UpdateJsonForDownload",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var entries =
            (ConcurrentDictionary<Guid, (TrackedDownload Download, FileStream Stream)>)
                typeof(TrackedDownloadService)
                    .GetField("downloads", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(fixture.Service)!;
        entries[download.Id].Stream.Dispose();
        using var blocked = new BlockingTrackingStream(fixture.TrackingPath(download));
        entries[download.Id] = (download, blocked);
        var writer = Task.Run(() => update.Invoke(fixture.Service, new object[] { download }));
        Task? cancellation = null;
        try
        {
            await blocked.Writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellation = Task.Run(() =>
            {
                cancelling.SetResult();
                download.Cancel();
            });
            await cancelling.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            blocked.Continue.Set();
            await writer.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancellation is not null)
                await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.IsFalse(blocked.DisposedWhileWriting);
        Assert.AreEqual(ProgressState.Cancelled, download.ProgressState);
        Assert.IsFalse(File.Exists(fixture.TrackingPath(download)));
        download.SetPending();
        await fixture.Service.TryStartDownload(download);
        Assert.AreEqual(ProgressState.Cancelled, download.ProgressState);
        Assert.AreEqual(0, fixture.Started.Count);
    }

    [TestMethod]
    public async Task ConcurrentRestartRestoresOneTrackingStream()
    {
        await using var fixture = new DownloadFixture();
        fixture.Transfer = (_, _) => Task.FromException(new InvalidOperationException("Download failed"));
        var download = fixture.NewDownload("retry");
        var failed = ObserveState(download, ProgressState.Failed);
        await fixture.Service.TryStartDownload(download);
        await failed.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Transfer = (_, token) => Task.Delay(Timeout.Infinite, token);
        var item = new DownloadProgressItemViewModel(fixture.Service, download);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(item.Retry)));
        await item.Retry();
        Assert.AreEqual(ProgressState.Working, download.ProgressState);
        Assert.AreEqual(2, fixture.Started.Count);
        Assert.IsTrue(File.Exists(fixture.TrackingPath(download)));
    }

    [TestMethod]
    public async Task RealHttpDownloadSkipsCancelledQueueItemAndWritesNextFile()
    {
        await using var fixture = new DownloadFixture();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var requests = new ConcurrentQueue<string>();
        var firstRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var server = ServeDownloads(listener, requests, firstRequested, release, stop.Token);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        using var service = new TrackedDownloadService(
            NullLogger<TrackedDownloadService>.Instance,
            new DownloadService(
                NullLogger<DownloadService>.Instance,
                factory,
                Substitute.For<ISecretsManager>()
            ),
            Substitute.For<IModelIndexService>(),
            fixture.Settings
        );
        var items = new[] { "first", "removed", "last" }
            .Select(name =>
                service.NewDownload(
                    new Uri(address, name),
                    new FilePath(Path.Combine(fixture.Directory.FullName, name))
                )
            )
            .ToArray();
        try
        {
            var firstDone = ObserveState(items[0], ProgressState.Success);
            var lastDone = ObserveState(items[2], ProgressState.Success);
            foreach (var item in items)
                await service.TryStartDownload(item);
            await firstRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(ProgressState.Pending, items[1].ProgressState);
            items[1].Cancel();
            release.TrySetResult();
            await Task.WhenAll(firstDone, lastDone).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(requests.Contains("/removed"));
            Assert.IsTrue(requests.Contains("/last"));
            Assert.AreEqual(
                "model payload",
                await File.ReadAllTextAsync(Path.Combine(fixture.Directory.FullName, "last"))
            );
            Assert.IsFalse(File.Exists(fixture.TrackingPath(items[1])));
            Assert.AreEqual(0, service.ActiveDownloads);
        }
        finally
        {
            release.TrySetResult();
            foreach (var item in items)
                item.Cancel();
            stop.Cancel();
            listener.Stop();
            try
            {
                await server;
            }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task ServeDownloads(
        TcpListener listener,
        ConcurrentQueue<string> requests,
        TaskCompletionSource firstRequested,
        TaskCompletionSource release,
        CancellationToken cancellationToken
    )
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var request = await reader.ReadLineAsync(cancellationToken);
            var path = request!.Split(' ')[1];
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken))) { }
            requests.Enqueue(path);
            if (path == "/first")
            {
                firstRequested.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
            var response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Length: 13\r\nConnection: close\r\n\r\nmodel payload"
            );
            await stream.WriteAsync(response, cancellationToken);
        }
    }

    private static Task ObserveState(TrackedDownload download, ProgressState expected)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        download.ProgressStateChanged += (_, state) =>
        {
            if (state == expected)
                changed.TrySetResult();
        };
        return changed.Task;
    }

    private sealed class BlockingTrackingStream(string path)
        : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)
    {
        public TaskCompletionSource Writing { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Continue { get; } = new();
        public bool DisposedWhileWriting { get; private set; }
        private bool writing;

        public override long Seek(long offset, SeekOrigin origin)
        {
            writing = true;
            Writing.TrySetResult();
            if (!Continue.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Tracking write was not released");
            return base.Seek(offset, origin);
        }

        public override void Flush()
        {
            base.Flush();
            writing = false;
        }

        protected override void Dispose(bool disposing)
        {
            DisposedWhileWriting |= writing;
            base.Dispose(disposing);
        }
    }

    private sealed class DownloadFixture : IAsyncDisposable
    {
        public DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory();
        public ISettingsManager Settings { get; } = Substitute.For<ISettingsManager>();
        public TrackedDownloadService Service { get; }
        public ConcurrentQueue<string> Started { get; } = new();
        public Func<string, CancellationToken, Task> Transfer { get; set; } =
            (_, token) => Task.Delay(Timeout.Infinite, token);

        public DownloadFixture(int maxConcurrent = 1)
        {
            Settings.Settings.Returns(new Settings { MaxConcurrentDownloads = maxConcurrent });
            Settings.DownloadsDirectory.Returns(Directory.FullName);
            var transfer = Substitute.For<IDownloadService>();
            transfer
                .ResumeDownloadToFileAsync(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<long>(),
                    Arg.Any<IProgress<ProgressReport>>(),
                    Arg.Any<string?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                {
                    var path = new Uri(call.ArgAt<string>(0)).AbsolutePath;
                    Started.Enqueue(path);
                    return Transfer(path, call.Arg<CancellationToken>());
                });
            Service = new TrackedDownloadService(
                NullLogger<TrackedDownloadService>.Instance,
                transfer,
                Substitute.For<IModelIndexService>(),
                Settings
            );
        }

        public TrackedDownload NewDownload(string name) =>
            Service.NewDownload(
                new Uri($"https://example.test/{name}"),
                new FilePath(Path.Combine(Directory.FullName, name))
            );

        public string TrackingPath(TrackedDownload download) =>
            Path.Combine(Directory.FullName, $"{download.Id}.json");

        public async ValueTask DisposeAsync()
        {
            var downloads = Service.Downloads.ToArray();
            foreach (var download in downloads)
            {
                if (download.ProgressState == ProgressState.Paused)
                    await Service.TryResumeDownload(download);
                var task = download.CurrentTask;
                download.Cancel();
                if (task is not null)
                    await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            Service.Dispose();
            Directory.Delete(recursive: true);
        }
    }
}
