using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using StabilityMatrix.Core.Models.FileInterfaces;
using StabilityMatrix.Core.Models.Progress;
using StabilityMatrix.Core.Models.Settings;
using StabilityMatrix.Core.Services;

namespace StabilityMatrix.Tests.Models;

[TestClass]
public class TrackedDownloadQueueTests
{
    [DataTestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RemovingQueuedDownloadLetsNextDownloadStart(bool supersede, bool duringDequeue)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var settings = Substitute.For<ISettingsManager>();
            settings.Settings.Returns(new Settings { MaxConcurrentDownloads = 1 });
            settings.DownloadsDirectory.Returns(directory.FullName);
            var started = new ConcurrentQueue<string>();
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
                    started.Enqueue(new Uri(call.ArgAt<string>(0)).AbsolutePath);
                    return Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                });

            using var service = new TrackedDownloadService(
                NullLogger<TrackedDownloadService>.Instance,
                transfer,
                Substitute.For<IModelIndexService>(),
                settings
            );
            var first = service.NewDownload(
                new Uri("https://example.test/first"),
                new FilePath(Path.Combine(directory.FullName, "first"))
            );
            var removed = service.NewDownload(
                new Uri("https://example.test/removed"),
                new FilePath(Path.Combine(directory.FullName, "removed"))
            );
            var last = service.NewDownload(
                new Uri("https://example.test/last"),
                new FilePath(Path.Combine(directory.FullName, "last"))
            );
            var lastStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lastCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.DownloadStarted += (_, item) =>
            {
                if (ReferenceEquals(item, last))
                    lastStarted.TrySetResult();
            };
            last.ProgressStateChanged += (_, state) =>
            {
                if (state == ProgressState.Cancelled)
                    lastCancelled.TrySetResult();
            };

            try
            {
                await service.TryStartDownload(first);
                await service.TryStartDownload(removed);
                await service.TryResumeDownload(last);
                Assert.AreEqual(ProgressState.Pending, removed.ProgressState);
                Assert.AreEqual(ProgressState.Pending, last.ProgressState);

                if (duringDequeue)
                {
                    lock (removed.StateGate)
                    {
                        // Let the drain take this entry, then cancel it before
                        // the drain can acquire this item's lifecycle lock.
                        service.UpdateMaxConcurrentDownloads(2);
                        Assert.IsTrue(
                            SpinWait.SpinUntil(
                                () => !service.PendingDownloads.Contains(removed),
                                TimeSpan.FromSeconds(5)
                            )
                        );
                        service.UpdateMaxConcurrentDownloads(1);
                        if (supersede)
                            removed.Supersede();
                        else
                            removed.Cancel();
                    }
                }
                else if (supersede)
                {
                    removed.Supersede();
                }
                else
                {
                    removed.Cancel();
                }

                Assert.AreEqual(ProgressState.Cancelled, removed.ProgressState);
                Assert.AreEqual(ProgressState.Pending, last.ProgressState);
                Assert.IsFalse(File.Exists(Path.Combine(directory.FullName, $"{removed.Id}.json")));

                first.Cancel();
                await lastStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                CollectionAssert.AreEqual(new[] { "/first", "/last" }, started.ToArray());
                Assert.AreEqual(ProgressState.Working, last.ProgressState);
            }
            finally
            {
                first.Cancel();
                removed.Cancel();
                last.Cancel();
                await lastCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
