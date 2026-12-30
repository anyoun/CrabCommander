// Copyright (C) 2023-2026 Will Thomas
//
// This file is part of Crab Commander.
//
// Crab Commander is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as
// published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version.
//
// Crab Commander is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with Crab Commander.  If not, see <https://www.gnu.org/licenses/>.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reactive.Disposables;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

public class MockSlowTransferTests : IDisposable
{
    private readonly string _tempDir;

    public MockSlowTransferTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cc-slow-mock-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_tempDir))
        {
            System.IO.Directory.Delete(_tempDir, true);
        }
    }

    private string WriteYaml(string yaml)
    {
        var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, yaml);
        return path;
    }

    private sealed class SyncProgressCollector : IProgress<TransferProgress>
    {
        private readonly object _gate = new();
        private readonly List<TransferProgress> _reports = [];
        private readonly Action<TransferProgress>? _onReport;

        public SyncProgressCollector(Action<TransferProgress>? onReport = null)
        {
            _onReport = onReport;
        }

        public void Report(TransferProgress value)
        {
            lock (_gate)
            {
                _reports.Add(value);
            }

            _onReport?.Invoke(value);
        }

        public List<TransferProgress> Snapshot()
        {
            lock (_gate)
            {
                return [.. _reports];
            }
        }
    }

    [Fact]
    public void TransferReporter_IntraFileProgress_DoesNotDoubleCountAndClampsToTotal()
    {
        var collector = new SyncProgressCollector();
        var reporter = new TransferReporter(collector, filesTotal: 2, bytesTotal: 1000);

        // Non-positive deltas are ignored.
        reporter.ReportBytesProgress("/a.bin", 0);
        reporter.ReportBytesProgress("/a.bin", -50);
        Assert.Empty(collector.Snapshot());

        // Partial chunks for item 1 (600 bytes total).
        reporter.ReportBytesProgress("/a.bin", 200);
        reporter.ReportBytesProgress("/a.bin", 250);
        reporter.ItemDone("/a.bin", files: 1, bytes: 600);

        // Partial chunks that would overshoot item 2 and total.
        reporter.ReportBytesProgress("/b.bin", 300);
        reporter.ReportBytesProgress("/b.bin", long.MaxValue);
        reporter.ItemDone("/b.bin", files: 1, bytes: 400);
        reporter.Complete();

        var reports = collector.Snapshot();
        Assert.Equal(7, reports.Count);

        Assert.Equal(0, reports[0].FilesDone);
        Assert.Equal(200, reports[0].BytesDone);
        Assert.Equal(0, reports[1].FilesDone);
        Assert.Equal(450, reports[1].BytesDone);
        Assert.Equal(1, reports[2].FilesDone);
        Assert.Equal(600, reports[2].BytesDone);
        Assert.Equal(1, reports[3].FilesDone);
        Assert.Equal(900, reports[3].BytesDone);
        Assert.Equal(1, reports[4].FilesDone);
        Assert.Equal(1000, reports[4].BytesDone);
        Assert.Equal(2, reports[5].FilesDone);
        Assert.Equal(1000, reports[5].BytesDone);
        Assert.False(reports[5].Completed);
        Assert.Equal(2, reports[6].FilesDone);
        Assert.Equal(1000, reports[6].BytesDone);
        Assert.True(reports[6].Completed);
    }

    [Fact]
    public void TransferReporter_WhenBytesTotalIsZero_ClampsReportBytesProgressToZero()
    {
        var collector = new SyncProgressCollector();
        var reporter = new TransferReporter(collector, filesTotal: 1, bytesTotal: 0);

        reporter.ReportBytesProgress("/empty.bin", 100);
        Assert.Empty(collector.Snapshot());

        reporter.ItemDone("/empty.bin", files: 1, bytes: 0);
        var single = Assert.Single(collector.Snapshot());
        Assert.Equal(0, single.BytesDone);
        Assert.Equal(0, single.BytesTotal);
        Assert.Equal(1, single.FilesDone);
    }

    [Fact]
    public void TransferReporter_ItemDoneExceedingTotal_ClampsWhenTotalPositive()
    {
        var collector = new SyncProgressCollector();
        var reporter = new TransferReporter(collector, filesTotal: 1, bytesTotal: 500);

        reporter.ItemDone("/a.bin", files: 1, bytes: 900);
        var single = Assert.Single(collector.Snapshot());
        Assert.Equal(500, single.BytesDone);
        Assert.Equal(500, single.BytesTotal);
    }

    [Fact]
    public async Task InMemoryFileProvider_CopyWithoutDelay_IsInstantAndDefaultsToZero()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "fast.bin"
                  IsDirectory: false
                  Size: 1000
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        Assert.True(provider.TryGetNode("/src/fast.bin", out var srcNode));
        Assert.Equal(0, srcNode!.TransferDelayMs);

        var collector = new SyncProgressCollector();
        var sw = Stopwatch.StartNew();
        var result = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/fast.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
        }, collector);
        sw.Stop();

        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(1000, result.BytesTransferred);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected instant copy, took {sw.ElapsedMilliseconds}ms");
        // Only ItemDone + Complete reports (no intra-file chunk reports).
        Assert.Equal(2, collector.Snapshot().Count);
        Assert.True(provider.TryGetNode("/dst/fast.bin", out var dstNode));
        Assert.Equal(0, dstNode!.TransferDelayMs);
    }

    [Fact]
    public async Task InMemoryFileProvider_CopyWithDelay_ReportsIncrementalBytesAndPreservesDelay()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "dst"
              IsDirectory: true
            - Name: "dst2"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var collector = new SyncProgressCollector();
        var sw = Stopwatch.StartNew();
        var result = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/slow.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
        }, collector);
        sw.Stop();

        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(1000000, result.BytesTransferred);
        Assert.True(sw.ElapsedMilliseconds >= 300, $"Expected >= 300ms delay, took {sw.ElapsedMilliseconds}ms");

        var reports = collector.Snapshot();
        var midFileReports = reports.Where(r => !r.Completed && r.FilesDone == 0 && r.BytesDone > 0 && r.BytesDone < r.BytesTotal).ToList();
        Assert.True(midFileReports.Count >= 2, $"Expected multiple mid-file progress reports, got {midFileReports.Count}");
        Assert.True(reports.All(r => r.BytesDone <= r.BytesTotal));
        Assert.True(reports[^1].Completed);
        Assert.Equal(1000000, reports[^1].BytesDone);

        // Verify strictly non-decreasing bytes.
        for (var i = 1; i < reports.Count; i++)
        {
            Assert.True(reports[i].BytesDone >= reports[i - 1].BytesDone);
        }

        // Copied node preserves TransferDelayMs for repeated testing.
        Assert.True(provider.TryGetNode("/dst/slow.bin", out var copiedNode));
        Assert.Equal(400, copiedNode!.TransferDelayMs);

        // Copying the copied node also simulates delay.
        var secondCollector = new SyncProgressCollector();
        var secondResult = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/dst/slow.bin"],
            TargetDirectory = "/dst2",
            Kind = TransferKind.Copy,
        }, secondCollector);
        Assert.Equal(1, secondResult.FilesTransferred);
        Assert.Contains(secondCollector.Snapshot(), r => r.FilesDone == 0 && r.BytesDone > 0 && r.BytesDone < r.BytesTotal);
    }

    [Fact]
    public async Task InMemoryFileProvider_MoveWithDelay_ReportsIncrementalBytesAndRemovesSourceAfterCompletion()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "movie.mov"
                  IsDirectory: false
                  Size: 2000000
                  TransferDelayMs: 360
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        bool? sourceExistedDuringMidFile = null;
        bool? destExistedDuringMidFile = null;
        var collector = new SyncProgressCollector(r =>
        {
            if (sourceExistedDuringMidFile is null && !r.Completed && r.FilesDone == 0 && r.BytesDone > 0 && r.BytesDone < r.BytesTotal)
            {
                sourceExistedDuringMidFile = provider.TryGetNode("/src/movie.mov", out _);
                destExistedDuringMidFile = provider.TryGetNode("/dst/movie.mov", out _);
            }
        });

        var result = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/movie.mov"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Move,
        }, collector);

        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(2000000, result.BytesTransferred);
        Assert.True(sourceExistedDuringMidFile, "Source must remain until move completes.");
        Assert.False(destExistedDuringMidFile, "Destination must not appear until move completes.");
        Assert.False(provider.TryGetNode("/src/movie.mov", out _));
        Assert.True(provider.TryGetNode("/dst/movie.mov", out var moved));
        Assert.Equal(360, moved!.TransferDelayMs);
        Assert.Equal(2000000, moved.Size);
    }

    [Fact]
    public async Task InMemoryFileProvider_DirectoryMoveWithDelayedChild_BypassesFastPathAndPreservesDelay()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "bundle"
                  IsDirectory: true
                  Children:
                    - Name: "nested"
                      IsDirectory: true
                      Children:
                        - Name: "big.bin"
                          IsDirectory: false
                          Size: 500000
                          TransferDelayMs: 360
                    - Name: "small.txt"
                      IsDirectory: false
                      Size: 100
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var collector = new SyncProgressCollector();

        var result = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/bundle"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Move,
        }, collector);

        Assert.False(result.Cancelled);
        Assert.Equal(2, result.FilesTransferred);
        Assert.Equal(500100, result.BytesTransferred);
        Assert.False(provider.TryGetNode("/src/bundle", out _));
        Assert.True(provider.TryGetNode("/dst/bundle/nested/big.bin", out var movedBig));
        Assert.Equal(360, movedBig!.TransferDelayMs);
        Assert.True(provider.TryGetNode("/dst/bundle/small.txt", out var movedSmall));
        Assert.Equal(0, movedSmall!.TransferDelayMs);

        var reports = collector.Snapshot();
        var midFileReports = reports.Where(r => !r.Completed && r.BytesDone > 0 && r.BytesDone < r.BytesTotal && r.CurrentPath.EndsWith("big.bin")).ToList();
        Assert.True(midFileReports.Count >= 2, $"Expected incremental byte progress for delayed child in directory Move, got {midFileReports.Count}");
        Assert.Equal(500100, reports[^1].BytesDone);
    }

    [Fact]
    public async Task InMemoryFileProvider_CancelMidFile_CopyOverwrite_Move_AndDirectoryMove_LeaveCleanState()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "large.bin"
                  IsDirectory: false
                  Size: 4000000
                  TransferDelayMs: 3000
                - Name: "dir"
                  IsDirectory: true
                  Children:
                    - Name: "slow-child.bin"
                      IsDirectory: false
                      Size: 1000000
                      TransferDelayMs: 3000
            - Name: "dst"
              IsDirectory: true
              Children:
                - Name: "large.bin"
                  IsDirectory: false
                  Size: 42
            """);

        var provider = new InMemoryFileProvider(yaml);

        // 1. Copy with Overwrite cancelled mid-file leaves existing destination intact.
        using (var cts = new CancellationTokenSource())
        {
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.BytesDone > 0)
                {
                    cts.Cancel();
                }
            });
            var sw = Stopwatch.StartNew();
            var result = await provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/src/large.bin"],
                TargetDirectory = "/dst",
                Kind = TransferKind.Copy,
                Collision = TransferCollisionPolicy.Overwrite,
            }, collector, cts.Token);
            sw.Stop();

            Assert.True(result.Cancelled);
            Assert.Equal(0, result.FilesTransferred);
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected prompt cancel, took {sw.ElapsedMilliseconds}ms");
            Assert.True(provider.TryGetNode("/dst/large.bin", out var existingDest));
            Assert.Equal(42, existingDest!.Size);
            Assert.True(provider.TryGetNode("/src/large.bin", out _));
        }

        // 2. Single-file Move cancelled mid-file preserves source and leaves no new destination.
        using (var cts = new CancellationTokenSource())
        {
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.BytesDone > 0)
                {
                    cts.Cancel();
                }
            });
            var sw = Stopwatch.StartNew();
            var result = await provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/src/large.bin"],
                TargetDirectory = "/dst",
                Kind = TransferKind.Move,
                Collision = TransferCollisionPolicy.Rename,
            }, collector, cts.Token);
            sw.Stop();

            Assert.True(result.Cancelled);
            Assert.Equal(0, result.FilesTransferred);
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected prompt cancel, took {sw.ElapsedMilliseconds}ms");
            Assert.True(provider.TryGetNode("/src/large.bin", out _));
            Assert.False(provider.TryGetNode("/dst/large (1).bin", out _));
        }

        // 3. Directory Move cancelled mid-child preserves source file and leaves no partial destination file.
        using (var cts = new CancellationTokenSource())
        {
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.BytesDone > 0)
                {
                    cts.Cancel();
                }
            });
            var sw = Stopwatch.StartNew();
            var result = await provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/src/dir"],
                TargetDirectory = "/dst",
                Kind = TransferKind.Move,
            }, collector, cts.Token);
            sw.Stop();

            Assert.True(result.Cancelled);
            Assert.Equal(0, result.FilesTransferred);
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected prompt cancel, took {sw.ElapsedMilliseconds}ms");
            Assert.True(provider.TryGetNode("/src/dir/slow-child.bin", out _));
            Assert.False(provider.TryGetNode("/dst/dir/slow-child.bin", out _));
        }
    }

    [Fact]
    public async Task InMemoryFileProvider_FollowedSymlinkToDelayedFile_SimulatesDelayAndPreservesMetadata()
    {
        var yaml = WriteYaml("""
            - Name: "real"
              IsDirectory: true
              Children:
                - Name: "target.bin"
                  IsDirectory: false
                  Size: 300000
                  TransferDelayMs: 320
            - Name: "links"
              IsDirectory: true
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        provider.AddSymlink("/links/target-link.bin", "/real/target.bin");

        var collector = new SyncProgressCollector();
        var result = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/links/target-link.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        }, collector);

        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.True(provider.TryGetNode("/dst/target-link.bin", out var copied));
        Assert.Equal(320, copied!.TransferDelayMs);
        Assert.Contains(collector.Snapshot(), r => !r.Completed && r.BytesDone > 0 && r.BytesDone < r.BytesTotal);
    }

    [Fact]
    public async Task InMemoryFileProvider_ZeroByteDelayedFile_AndNegativeDelay_BehaveSafely()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "empty-slow.bin"
                  IsDirectory: false
                  Size: 0
                  TransferDelayMs: 160
                - Name: "neg.bin"
                  IsDirectory: false
                  Size: 50
                  TransferDelayMs: -100
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var sw = Stopwatch.StartNew();
        var result = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/empty-slow.bin", "/src/neg.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
        });
        sw.Stop();

        Assert.False(result.Cancelled);
        Assert.Equal(2, result.FilesTransferred);
        Assert.True(sw.ElapsedMilliseconds >= 120, $"Expected zero-byte delayed file to honor delay, took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void ShippedFilesystemYaml_DefinesSlowTransfersAndLargeFileDelays()
    {
        var yamlPath = Path.Combine(AppContext.BaseDirectory, "filesystem.yaml");
        Assert.True(File.Exists(yamlPath), $"Expected shipped filesystem.yaml at '{yamlPath}'.");

        var provider = new InMemoryFileProvider(yamlPath);

        Assert.True(provider.TryGetNode("/SlowTransfers", out var slowDir));
        Assert.True(slowDir!.IsDirectory);

        Assert.True(provider.TryGetNode("/SlowTransfers/backup-archive-8gb.tar.zst", out var backup));
        Assert.Equal(8589934592L, backup!.Size);
        Assert.Equal(6000, backup.TransferDelayMs);

        Assert.True(provider.TryGetNode("/SlowTransfers/raw-footage-2gb.mov", out var footage));
        Assert.Equal(2147483648L, footage!.Size);
        Assert.Equal(3000, footage.TransferDelayMs);

        Assert.True(provider.TryGetNode("/SlowTransfers/batch-10-files", out var batchDir));
        Assert.True(batchDir!.IsDirectory);
        Assert.Equal(10, batchDir.Children?.Count);
        for (var i = 1; i <= 10; i++)
        {
            var path = $"/SlowTransfers/batch-10-files/part-{i:D2}.bin";
            Assert.True(provider.TryGetNode(path, out var part), $"Missing {path}");
            Assert.Equal(262144000L, part!.Size);
            Assert.Equal(800, part.TransferDelayMs);
        }

        Assert.True(provider.TryGetNode("/Users/neo/Downloads/ubuntu-24.04-desktop-amd64.iso", out var iso));
        Assert.Equal(5000, iso!.TransferDelayMs);

        Assert.True(provider.TryGetNode("/Users/neo/Movies/vacation_video.mp4", out var video));
        Assert.Equal(3000, video!.TransferDelayMs);

        Assert.True(provider.TryGetNode("/Users/neo/Documents/notes.txt", out var notes));
        Assert.Equal(0, notes!.TransferDelayMs);
    }

    [Fact]
    public async Task InMemoryFileProvider_MidBatchDirectoryCancel_PreservesCompletedFileAndByteCounts()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "batch"
                  IsDirectory: true
                  Children:
                    - Name: "01-done.bin"
                      IsDirectory: false
                      Size: 123456
                      TransferDelayMs: 0
                    - Name: "02-slow.bin"
                      IsDirectory: false
                      Size: 2000000
                      TransferDelayMs: 3000
            - Name: "dst-copy"
              IsDirectory: true
            - Name: "dst-move"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);

        // 1. Recursive directory Copy cancelled mid-way through 2nd file preserves 1st file counts.
        using (var cts = new CancellationTokenSource())
        {
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.CurrentPath.EndsWith("02-slow.bin") && r.BytesDone > 123456)
                {
                    cts.Cancel();
                }
            });

            var result = await provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/src/batch"],
                TargetDirectory = "/dst-copy",
                Kind = TransferKind.Copy,
            }, collector, cts.Token);

            Assert.True(result.Cancelled);
            Assert.Equal(1, result.FilesTransferred);
            Assert.Equal(123456, result.BytesTransferred);
            Assert.True(provider.TryGetNode("/dst-copy/batch/01-done.bin", out _));
            Assert.False(provider.TryGetNode("/dst-copy/batch/02-slow.bin", out _));
            Assert.True(provider.TryGetNode("/src/batch/02-slow.bin", out _));
        }

        // 2. Recursive directory Move cancelled mid-way through 2nd file preserves 1st file counts.
        using (var cts = new CancellationTokenSource())
        {
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.CurrentPath.EndsWith("02-slow.bin") && r.BytesDone > 123456)
                {
                    cts.Cancel();
                }
            });

            var result = await provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/src/batch"],
                TargetDirectory = "/dst-move",
                Kind = TransferKind.Move,
            }, collector, cts.Token);

            Assert.True(result.Cancelled);
            Assert.Equal(1, result.FilesTransferred);
            Assert.Equal(123456, result.BytesTransferred);
            Assert.True(provider.TryGetNode("/dst-move/batch/01-done.bin", out _));
            Assert.False(provider.TryGetNode("/src/batch/01-done.bin", out _));
            Assert.False(provider.TryGetNode("/dst-move/batch/02-slow.bin", out _));
            Assert.True(provider.TryGetNode("/src/batch/02-slow.bin", out _));
        }
    }

    [Fact]
    public async Task InMemoryFileProvider_ConcurrentOppositePaneOperations_RemainThreadSafeAndResponsiveDuringSlowTransfer()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "slow-1.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 600
                - Name: "slow-2.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 600
            - Name: "dst"
              IsDirectory: true
            - Name: "other"
              IsDirectory: true
              Children:
                - Name: "seed.txt"
                  IsDirectory: false
                  Size: 10
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/slow-1.bin", "/src/slow-2.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Opposite-pane operations must succeed immediately without waiting for the ~1.2s transfer.
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            var listing = await provider.GetDirectoryListing("/other");
            Assert.NotEmpty(listing.Entries);

            var dirName = $"concurrent-{i}";
            var created = await provider.CreateDirectory("/other", dirName);
            var renamed = await provider.Rename(created, $"{dirName}-renamed");
            var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = [renamed] });
            Assert.Equal(1, deleted.DirectoriesDeleted);
        }
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1000, $"Opposite-pane ops appeared blocked by slow transfer lock ({sw.ElapsedMilliseconds}ms).");

        var transferResult = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(transferResult.Cancelled);
        Assert.Equal(2, transferResult.FilesTransferred);
    }

    [Fact]
    public async Task InMemoryFileProvider_TargetDirectoryDeletedDuringDelayedCopy_FailsWithoutOrphan()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/slow.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dst"] });
        Assert.Equal(1, deleted.DirectoriesDeleted);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Single(result.Failures);
        Assert.Contains("no longer exists", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(provider.TryGetNode("/dst", out _));
        Assert.False(provider.TryGetNode("/dst/slow.bin", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_TargetDirectoryRenamedDuringDelayedCopy_FailsWithoutStaleOrMovedEntry()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/slow.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var renamed = await provider.Rename("/dst", "dst-renamed");
        Assert.Equal("/dst-renamed", renamed);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Single(result.Failures);
        Assert.Contains("no longer exists", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(provider.TryGetNode("/dst/slow.bin", out _));
        Assert.False(provider.TryGetNode("/dst-renamed/slow.bin", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_SourceDeletedDuringDelayedMove_FailsWithoutCountingOrCreatingDestination()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/slow.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Move,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/src/slow.bin"] });
        Assert.Equal(1, deleted.FilesDeleted);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(0, result.BytesTransferred);
        Assert.Single(result.Failures);
        Assert.Contains("no longer exists", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(provider.TryGetNode("/src/slow.bin", out _));
        Assert.False(provider.TryGetNode("/dst/slow.bin", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_SourceDeletedDuringDelayedCopy_FailsWithoutCountingOrCreatingDestination()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/slow.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/src/slow.bin"] });
        Assert.Equal(1, deleted.FilesDeleted);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(0, result.BytesTransferred);
        Assert.Single(result.Failures);
        Assert.Equal("Source '/src/slow.bin' no longer exists.", result.Failures[0].Message);
        Assert.False(provider.TryGetNode("/src/slow.bin", out _));
        Assert.False(provider.TryGetNode("/dst/slow.bin", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_BatchCopy_ConcurrentlyDeletedQueuedTopLevelSource_RecordsFailureAndStopsBatch()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "first.bin"
                  IsDirectory: false
                  Size: 1024
                  TransferDelayMs: 250
                - Name: "second.bin"
                  IsDirectory: false
                  Size: 1024
                - Name: "third.bin"
                  IsDirectory: false
                  Size: 1024
            - Name: "dst"
              IsDirectory: true
              Children: []
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(p =>
        {
            if (!p.Completed && p.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/first.bin", "/src/second.bin", "/src/third.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Overwrite,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/src/second.bin"] });
        Assert.Equal(1, deleted.FilesDeleted);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(3, result.FilesTotal);
        Assert.Equal(1, result.FilesTransferred);
        var failure = Assert.Single(result.Failures);
        Assert.Equal("/src/second.bin", failure.Source);
        Assert.Contains("no longer exists", failure.Message, StringComparison.OrdinalIgnoreCase);

        Assert.True(provider.TryGetNode("/dst/first.bin", out _));
        Assert.False(provider.TryGetNode("/dst/second.bin", out _));
        Assert.False(provider.TryGetNode("/dst/third.bin", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_SymlinkSourceDeletedDuringDelayedCopy_FailsWithoutCountingOrCreatingDestination()
    {
        var yaml = WriteYaml("""
            - Name: "real"
              IsDirectory: true
              Children:
                - Name: "target.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "links"
              IsDirectory: true
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        provider.AddSymlink("/links/target-link.bin", "/real/target.bin");

        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/links/target-link.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/links/target-link.bin"] });
        Assert.Equal(1, deleted.FilesDeleted);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(0, result.BytesTransferred);
        Assert.Single(result.Failures);
        Assert.Equal("Source '/links/target-link.bin' no longer exists.", result.Failures[0].Message);
        Assert.False(provider.TryGetNode("/links/target-link.bin", out _));
        Assert.False(provider.TryGetNode("/dst/target-link.bin", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_FollowedSymlinkTargetDeletedDuringDelayedCopy_FailsWithoutCreatingDestination()
    {
        var yaml = WriteYaml("""
            - Name: "real"
              IsDirectory: true
              Children:
                - Name: "target.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "links"
              IsDirectory: true
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        provider.AddSymlink("/links/target-link.bin", "/real/target.bin");

        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/links/target-link.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/real/target.bin"] });
        Assert.Equal(1, deleted.FilesDeleted);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(0, result.BytesTransferred);
        Assert.Single(result.Failures);
        Assert.Contains("no longer exists", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(provider.TryGetNode("/links/target-link.bin", out _));
        Assert.False(provider.TryGetNode("/real/target.bin", out _));
        Assert.False(provider.TryGetNode("/dst/target-link.bin", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_FollowedSymlinkRetargetedDuringDelayedCopy_FailsWithoutCreatingDestination()
    {
        var yaml = WriteYaml("""
            - Name: "real"
              IsDirectory: true
              Children:
                - Name: "target.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
                - Name: "other.bin"
                  IsDirectory: false
                  Size: 10
            - Name: "links"
              IsDirectory: true
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var link = provider.AddSymlink("/links/target-link.bin", "/real/target.bin");

        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/links/target-link.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        link.LinkTarget = "/real/other.bin";

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal(0, result.BytesTransferred);
        Assert.Single(result.Failures);
        Assert.Contains("changed target", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(provider.TryGetNode("/dst/target-link.bin", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_DeletedSiblingDuringDelayedDirectoryCopy_FailsWithoutResurrectingSibling()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "bundle"
                  IsDirectory: true
                  Children:
                    - Name: "01-slow.bin"
                      IsDirectory: false
                      Size: 1000000
                      TransferDelayMs: 400
                    - Name: "02-fast.txt"
                      IsDirectory: false
                      Size: 50
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/bundle"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/src/bundle/02-fast.txt"] });
        Assert.Equal(1, deleted.FilesDeleted);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Single(result.Failures);
        Assert.Equal("Source '/src/bundle/02-fast.txt' no longer exists.", result.Failures[0].Message);
        Assert.True(provider.TryGetNode("/dst/bundle/01-slow.bin", out _));
        Assert.False(provider.TryGetNode("/dst/bundle/02-fast.txt", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_FastPathMoveAfterTargetDirectoryDeleted_FailsWithoutOrphaningSource()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "01-slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
                - Name: "fastdir"
                  IsDirectory: true
                  Children:
                    - Name: "keep.txt"
                      IsDirectory: false
                      Size: 10
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/01-slow.bin", "/src/fastdir"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Move,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dst"] });
        Assert.Equal(1, deleted.DirectoriesDeleted);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Single(result.Failures);
        Assert.Contains("no longer exists", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(provider.TryGetNode("/src/fastdir", out _));
        Assert.True(provider.TryGetNode("/src/fastdir/keep.txt", out _));
        Assert.False(provider.TryGetNode("/dst/fastdir", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_DelayedOverwriteWhenDestinationBecomesDirectory_FailsWithoutDeletingDirectory()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "dst"
              IsDirectory: true
              Children:
                - Name: "slow.bin"
                  IsDirectory: false
                  Size: 42
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/slow.bin"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Overwrite,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var deleted = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dst/slow.bin"] });
        Assert.Equal(1, deleted.FilesDeleted);
        var createdDir = await provider.CreateDirectory("/dst", "slow.bin");
        Assert.Equal("/dst/slow.bin", createdDir);

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.FilesTransferred);
        Assert.Single(result.Failures);
        Assert.Contains("Cannot overwrite directory", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(provider.TryGetNode("/dst/slow.bin", out var dirNode));
        Assert.True(dirNode!.IsDirectory);
    }

    [Fact]
    public async Task InMemoryFileProvider_FastPathDirectoryMove_RewritesDescendantFullPathsAndNodeKeys()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "tree"
                  IsDirectory: true
                  Children:
                    - Name: "sub"
                      IsDirectory: true
                      Children:
                        - Name: "leaf.txt"
                          IsDirectory: false
                          Size: 123
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);

        var result = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/tree"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Move,
        });

        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(1, result.DirectoriesTransferred);
        Assert.False(provider.TryGetNode("/src/tree", out _));
        Assert.False(provider.TryGetNode("/src/tree/sub", out _));
        Assert.False(provider.TryGetNode("/src/tree/sub/leaf.txt", out _));

        Assert.True(provider.TryGetNode("/dst/tree", out var treeNode));
        Assert.Equal("/dst/tree", treeNode!.FullPath);
        Assert.True(provider.TryGetNode("/dst/tree/sub", out var subNode));
        Assert.Equal("/dst/tree/sub", subNode!.FullPath);
        Assert.True(provider.TryGetNode("/dst/tree/sub/leaf.txt", out var leafNode));
        Assert.Equal("/dst/tree/sub/leaf.txt", leafNode!.FullPath);

        var listing = await provider.GetDirectoryListing("/dst/tree/sub");
        var entry = Assert.Single(listing.Entries);
        Assert.Equal("/dst/tree/sub/leaf.txt", entry.FullPath);
    }

    [Fact]
    public async Task InMemoryFileProvider_ConcurrentCreateDuringDelayedNonOverwriteCopyAndMove_FailsWithoutClobberingOrDuplicatingChild()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
                - Name: "slow-move.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);

        // 1. Copy with Skip (overwrite: false) when a directory is created concurrently at destination.
        {
            var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.BytesDone > 0)
                {
                    transferStarted.TrySetResult();
                }
            });

            var transferTask = provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/src/slow.bin"],
                TargetDirectory = "/dst",
                Kind = TransferKind.Copy,
                Collision = TransferCollisionPolicy.Skip,
            }, collector);

            await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await provider.CreateDirectory("/dst", "slow.bin");
            await provider.CreateDirectory("/dst/slow.bin", "keep");

            var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.FilesTransferred);
            Assert.Single(result.Failures);
            Assert.Contains("already exists", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(provider.TryGetNode("/dst/slow.bin", out var dirNode));
            Assert.True(dirNode!.IsDirectory);
            Assert.True(provider.TryGetNode("/dst/slow.bin/keep", out _));
            Assert.True(provider.TryGetNode("/dst", out var dstNode));
            Assert.Single(dstNode!.Children!, c => c.Name == "slow.bin");
        }

        // 2. Move with Skip (overwrite: false) when a directory is created concurrently at destination.
        {
            var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.BytesDone > 0)
                {
                    transferStarted.TrySetResult();
                }
            });

            var transferTask = provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/src/slow-move.bin"],
                TargetDirectory = "/dst",
                Kind = TransferKind.Move,
                Collision = TransferCollisionPolicy.Skip,
            }, collector);

            await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await provider.CreateDirectory("/dst", "slow-move.bin");

            var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.FilesTransferred);
            Assert.Single(result.Failures);
            Assert.Contains("already exists", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(provider.TryGetNode("/src/slow-move.bin", out _));
            Assert.True(provider.TryGetNode("/dst/slow-move.bin", out var dirNode));
            Assert.True(dirNode!.IsDirectory);
            Assert.True(provider.TryGetNode("/dst", out var dstNode));
            Assert.Single(dstNode!.Children!, c => c.Name == "slow-move.bin");
        }
    }

    [Fact]
    public async Task InMemoryFileProvider_DirectoryCopyWhenDestinationBecomesSymlinkDuringPriorDelayedItem_RecordsFailureInsteadOfThrowing()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "01-slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
                - Name: "sub"
                  IsDirectory: true
                  Children:
                    - Name: "child.txt"
                      IsDirectory: false
                      Size: 10
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/01-slow.bin", "/src/sub"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Skip,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        provider.AddSymlink("/dst/sub", "/nowhere");

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Single(result.Failures);
        Assert.Contains("symbolic link", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(provider.TryGetNode("/dst/sub", out var linkNode));
        Assert.True(linkNode!.IsSymlink);
    }

    [Fact]
    public async Task InMemoryFileProvider_FollowedSymlinkToDirRetargetedDuringDelayedChildCopy_DoesNotDeleteRetargetedLink()
    {
        var yaml = WriteYaml("""
            - Name: "real"
              IsDirectory: true
              Children:
                - Name: "dir"
                  IsDirectory: true
                  Children:
                    - Name: "slow.bin"
                      IsDirectory: false
                      Size: 1000000
                      TransferDelayMs: 400
                - Name: "other"
                  IsDirectory: true
            - Name: "links"
              IsDirectory: true
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var dirLink = provider.AddSymlink("/links/dir-link", "/real/dir", isDirectory: true);

        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/links/dir-link"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Move,
            FollowSymlinks = true,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        dirLink.LinkTarget = "/real/other";

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Single(result.Failures);
        Assert.Equal(
            "Symbolic link '/links/dir-link' changed target during transfer; source link was not removed.",
            result.Failures[0].Message);
        Assert.True(provider.TryGetNode("/dst/dir-link/slow.bin", out _));
        Assert.True(provider.TryGetNode("/links/dir-link", out var stillLink));
        Assert.Equal("/real/other", stillLink!.LinkTarget);
    }

    [Fact]
    public async Task InMemoryFileProvider_FollowedDirectorySymlinkSourceDeletedDuringMove_RecordsFailure()
    {
        var yaml = WriteYaml("""
            - Name: "real"
              IsDirectory: true
              Children:
                - Name: "dir"
                  IsDirectory: true
                  Children:
                    - Name: "slow.bin"
                      IsDirectory: false
                      Size: 1000000
                      TransferDelayMs: 400
            - Name: "links"
              IsDirectory: true
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        provider.AddSymlink("/links/dir-link", "/real/dir", isDirectory: true);

        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new SyncProgressCollector(r =>
        {
            if (!r.Completed && r.BytesDone > 0)
            {
                transferStarted.TrySetResult();
            }
        });

        var transferTask = provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/links/dir-link"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Move,
            FollowSymlinks = true,
        }, collector);

        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/links/dir-link"] });

        var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Single(result.Failures);
        Assert.Equal("Source '/links/dir-link' no longer exists.", result.Failures[0].Message);
        Assert.True(provider.TryGetNode("/dst/dir-link/slow.bin", out _));
        Assert.False(provider.TryGetNode("/links/dir-link", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_MultiHopSymlinkIntermediateMutatedDuringDelayedCopy_FailsWithoutCreatingDestination()
    {
        // 1. Intermediate hop deleted during delay.
        {
            var yaml = WriteYaml("""
                - Name: "real"
                  IsDirectory: true
                  Children:
                    - Name: "target.bin"
                      IsDirectory: false
                      Size: 1000000
                      TransferDelayMs: 400
                - Name: "links"
                  IsDirectory: true
                - Name: "dst"
                  IsDirectory: true
                """);

            var provider = new InMemoryFileProvider(yaml);
            provider.AddSymlink("/links/hop2", "/real/target.bin");
            provider.AddSymlink("/links/hop1", "/links/hop2");

            var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.BytesDone > 0)
                {
                    transferStarted.TrySetResult();
                }
            });

            var transferTask = provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/links/hop1"],
                TargetDirectory = "/dst",
                Kind = TransferKind.Copy,
                FollowSymlinks = true,
            }, collector);

            await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/links/hop2"] });

            var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.FilesTransferred);
            Assert.Single(result.Failures);
            Assert.Contains("changed target", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(provider.TryGetNode("/dst/hop1", out _));
        }

        // 2. Intermediate hop retargeted during delay.
        {
            var yaml = WriteYaml("""
                - Name: "real"
                  IsDirectory: true
                  Children:
                    - Name: "target.bin"
                      IsDirectory: false
                      Size: 1000000
                      TransferDelayMs: 400
                    - Name: "other.bin"
                      IsDirectory: false
                      Size: 10
                - Name: "links"
                  IsDirectory: true
                - Name: "dst"
                  IsDirectory: true
                """);

            var provider = new InMemoryFileProvider(yaml);
            var hop2 = provider.AddSymlink("/links/hop2", "/real/target.bin");
            provider.AddSymlink("/links/hop1", "/links/hop2");

            var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.BytesDone > 0)
                {
                    transferStarted.TrySetResult();
                }
            });

            var transferTask = provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/links/hop1"],
                TargetDirectory = "/dst",
                Kind = TransferKind.Copy,
                FollowSymlinks = true,
            }, collector);

            await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            hop2.LinkTarget = "/real/other.bin";

            var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.Cancelled);
            Assert.Equal(0, result.FilesTransferred);
            Assert.Single(result.Failures);
            Assert.Contains("changed target", result.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(provider.TryGetNode("/dst/hop1", out _));
        }
    }

    [Fact]
    public async Task InMemoryFileProvider_MultiHopDirectorySymlinkIntermediateMutatedDuringMove_DoesNotDeleteLink()
    {
        // 1. Intermediate hop retargeted during delay.
        {
            var yaml = WriteYaml("""
                - Name: "real"
                  IsDirectory: true
                  Children:
                    - Name: "dir"
                      IsDirectory: true
                      Children:
                        - Name: "slow.bin"
                          IsDirectory: false
                          Size: 1000000
                          TransferDelayMs: 400
                    - Name: "other"
                      IsDirectory: true
                - Name: "links"
                  IsDirectory: true
                - Name: "dst"
                  IsDirectory: true
                """);

            var provider = new InMemoryFileProvider(yaml);
            var hop2 = provider.AddSymlink("/links/hop2", "/real/dir", isDirectory: true);
            provider.AddSymlink("/links/hop1", "/links/hop2", isDirectory: true);

            var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.BytesDone > 0)
                {
                    transferStarted.TrySetResult();
                }
            });

            var transferTask = provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/links/hop1"],
                TargetDirectory = "/dst",
                Kind = TransferKind.Move,
                FollowSymlinks = true,
            }, collector);

            await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            hop2.LinkTarget = "/real/other";

            var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.Cancelled);
            Assert.Equal(1, result.FilesTransferred);
            Assert.Single(result.Failures);
            Assert.Equal(
                "Symbolic link '/links/hop1' changed target during transfer; source link was not removed.",
                result.Failures[0].Message);
            Assert.True(provider.TryGetNode("/dst/hop1/slow.bin", out _));
            Assert.True(provider.TryGetNode("/links/hop1", out var stillHop1));
            Assert.Equal("/links/hop2", stillHop1!.LinkTarget);
            Assert.True(provider.TryGetNode("/links/hop2", out var stillHop2));
            Assert.Equal("/real/other", stillHop2!.LinkTarget);
        }

        // 2. Intermediate hop deleted during delay.
        {
            var yaml = WriteYaml("""
                - Name: "real"
                  IsDirectory: true
                  Children:
                    - Name: "dir"
                      IsDirectory: true
                      Children:
                        - Name: "slow.bin"
                          IsDirectory: false
                          Size: 1000000
                          TransferDelayMs: 400
                - Name: "links"
                  IsDirectory: true
                - Name: "dst"
                  IsDirectory: true
                """);

            var provider = new InMemoryFileProvider(yaml);
            provider.AddSymlink("/links/hop2", "/real/dir", isDirectory: true);
            provider.AddSymlink("/links/hop1", "/links/hop2", isDirectory: true);

            var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var collector = new SyncProgressCollector(r =>
            {
                if (!r.Completed && r.BytesDone > 0)
                {
                    transferStarted.TrySetResult();
                }
            });

            var transferTask = provider.TransferFiles(new TransferRequest
            {
                SourcePaths = ["/links/hop1"],
                TargetDirectory = "/dst",
                Kind = TransferKind.Move,
                FollowSymlinks = true,
            }, collector);

            await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/links/hop2"] });

            var result = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result.Cancelled);
            Assert.Equal(1, result.FilesTransferred);
            Assert.Single(result.Failures);
            Assert.Equal(
                "Symbolic link '/links/hop1' changed target during transfer; source link was not removed.",
                result.Failures[0].Message);
            Assert.True(provider.TryGetNode("/dst/hop1/slow.bin", out _));
            Assert.True(provider.TryGetNode("/links/hop1", out var stillHop1));
            Assert.Equal("/links/hop2", stillHop1!.LinkTarget);
            Assert.False(provider.TryGetNode("/links/hop2", out _));
        }
    }

    [Fact]
    public async Task InMemoryFileProvider_RelativeRootDirectory_TargetDeletedBetweenItems_FailsWithoutResurrectingDestination()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "a"
                  IsDirectory: true
                  Children:
                    - Name: "first.txt"
                      IsDirectory: false
                      Size: 100
                - Name: "b"
                  IsDirectory: true
                  Children:
                    - Name: "second.txt"
                      IsDirectory: false
                      Size: 200
            - Name: "dst"
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);
        var deletedTarget = false;
        var collector = new SyncProgressCollector(r =>
        {
            if (!deletedTarget && !r.Completed && r.FilesDone == 1)
            {
                deletedTarget = true;
                provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dst"] }).GetAwaiter().GetResult();
            }
        });

        var result = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/a/first.txt", "/src/b/second.txt"],
            TargetDirectory = "/dst",
            RelativeRootDirectory = "/src",
            Kind = TransferKind.Copy,
        }, collector);

        Assert.True(deletedTarget);
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Single(result.Failures);
        Assert.Equal("Destination directory '/dst' no longer exists.", result.Failures[0].Message);
        Assert.False(provider.TryGetNode("/dst", out _));
        Assert.False(provider.TryGetNode("/dst/b", out _));
        Assert.False(provider.TryGetNode("/dst/b/second.txt", out _));
    }

    private sealed class SyncDeleteProgressCollector(Action<DeleteProgress> onReport) : IProgress<DeleteProgress>
    {
        public void Report(DeleteProgress value) => onReport(value);
    }

    [Fact]
    public async Task InMemoryFileProvider_DeleteNodeBottomUp_ReplacedNodeAtSamePath_PreservesReplacementAndDoesNotOvercount()
    {
        var yaml = WriteYaml("""
            - Name: "dir"
              IsDirectory: true
              Children:
                - Name: "a.bin"
                  IsDirectory: false
                  Size: 100
                - Name: "b.bin"
                  IsDirectory: false
                  Size: 200
            """);

        var provider = new InMemoryFileProvider(yaml);
        var replaced = false;
        var progress = new SyncDeleteProgressCollector(p =>
        {
            if (!replaced && !p.Completed && p.CurrentPath == "/dir/a.bin")
            {
                replaced = true;
                provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dir/b.bin"] }).GetAwaiter().GetResult();
                provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dir"] }).GetAwaiter().GetResult();
                provider.CreateDirectory("/", "dir").GetAwaiter().GetResult();
                provider.CreateDirectory("/dir", "b.bin").GetAwaiter().GetResult();
            }
        });

        var result = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dir"] }, progress);

        Assert.True(replaced);
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(0, result.DirectoriesDeleted);
        Assert.Equal(100, result.BytesDeleted);
        Assert.Empty(result.DeletedRootPaths);

        Assert.True(provider.TryGetNode("/dir", out var liveDir));
        Assert.True(liveDir!.IsDirectory);
        Assert.True(provider.TryGetNode("/dir/b.bin", out var liveB));
        Assert.True(liveB!.IsDirectory);
        var listing = await provider.GetDirectoryListing("/dir");
        Assert.Contains(listing.Entries, e => e.Name == "b.bin" && e.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory);
    }

    [Fact]
    public async Task InMemoryFileProvider_DeleteNodeBottomUp_NestedDirectoryReplacedWhileParentLive_PreservesParentAndReplacement()
    {
        var yaml = WriteYaml("""
            - Name: "dir"
              IsDirectory: true
              Children:
                - Name: "a.bin"
                  IsDirectory: false
                  Size: 100
                - Name: "sub"
                  IsDirectory: true
                  Children:
                    - Name: "old.bin"
                      IsDirectory: false
                      Size: 200
            """);

        var provider = new InMemoryFileProvider(yaml);
        var replaced = false;
        var progress = new SyncDeleteProgressCollector(p =>
        {
            if (!replaced && !p.Completed && p.CurrentPath == "/dir/a.bin")
            {
                replaced = true;
                provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dir/sub"] }).GetAwaiter().GetResult();
                provider.CreateDirectory("/dir", "sub").GetAwaiter().GetResult();
                provider.CreateDirectory("/dir/sub", "keep").GetAwaiter().GetResult();
            }
        });

        var result = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dir"] }, progress);

        Assert.True(replaced);
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(0, result.DirectoriesDeleted);
        Assert.Equal(100, result.BytesDeleted);
        Assert.Empty(result.DeletedRootPaths);
        var failure = Assert.Single(result.Failures);
        Assert.Equal("/dir", failure.Path);
        Assert.Contains("not empty", failure.Message, StringComparison.OrdinalIgnoreCase);

        Assert.True(provider.TryGetNode("/dir", out var liveDir) && liveDir!.IsDirectory);
        Assert.True(provider.TryGetNode("/dir/sub", out var liveSub) && liveSub!.IsDirectory);
        Assert.True(provider.TryGetNode("/dir/sub/keep", out var liveKeep) && liveKeep!.IsDirectory);
        var dirListing = await provider.GetDirectoryListing("/dir");
        Assert.Contains(dirListing.Entries, e => e.Name == "sub" && e.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory);
        var subListing = await provider.GetDirectoryListing("/dir/sub");
        Assert.Contains(subListing.Entries, e => e.Name == "keep" && e.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory);
    }

    [Fact]
    public async Task InMemoryFileProvider_DeleteNodeBottomUp_ConcurrentChildDeleted_RemovesEmptyParent()
    {
        var yaml = WriteYaml("""
            - Name: "dir"
              IsDirectory: true
              Children:
                - Name: "a.bin"
                  IsDirectory: false
                  Size: 100
                - Name: "b.bin"
                  IsDirectory: false
                  Size: 50
            """);

        var provider = new InMemoryFileProvider(yaml);
        var deletedExternally = false;
        var progress = new SyncDeleteProgressCollector(p =>
        {
            if (!deletedExternally && !p.Completed && p.CurrentPath == "/dir/a.bin")
            {
                deletedExternally = true;
                provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dir/b.bin"] }).GetAwaiter().GetResult();
            }
        });

        var result = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dir"] }, progress);

        Assert.True(deletedExternally);
        Assert.False(result.Cancelled);
        Assert.Empty(result.Failures);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(1, result.DirectoriesDeleted);
        Assert.Equal(["/dir"], result.DeletedRootPaths);
        Assert.False(provider.TryGetNode("/dir", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_DeleteFiles_MixedCasePath_MatchesCaseInsensitiveIndex()
    {
        var yaml = WriteYaml("""
            - Name: "dir"
              IsDirectory: true
              Children:
                - Name: "file.bin"
                  IsDirectory: false
                  Size: 42
            """);

        var provider = new InMemoryFileProvider(yaml);
        var result = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/DIR"] });

        Assert.False(result.Cancelled);
        Assert.Empty(result.Failures);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(1, result.DirectoriesDeleted);
        Assert.False(provider.TryGetNode("/dir", out _));
    }

    [Fact]
    public async Task InMemoryFileProvider_DeleteNodeBottomUp_ConcurrentChildAddedAfterSnapshot_RecordsFailureAndPreservesChild()
    {
        var yaml = WriteYaml("""
            - Name: "dir"
              IsDirectory: true
              Children:
                - Name: "a.bin"
                  IsDirectory: false
                  Size: 100
            """);

        var provider = new InMemoryFileProvider(yaml);
        var added = false;
        var progress = new SyncDeleteProgressCollector(p =>
        {
            if (!added && !p.Completed && p.CurrentPath == "/dir/a.bin")
            {
                added = true;
                provider.CreateDirectory("/dir", "new-child").GetAwaiter().GetResult();
            }
        });

        var result = await provider.DeleteFiles(new DeleteRequest { FullPaths = ["/dir"] }, progress);

        Assert.True(added);
        Assert.False(result.Cancelled);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(0, result.DirectoriesDeleted);
        Assert.Equal(100, result.BytesDeleted);
        Assert.Empty(result.DeletedRootPaths);
        Assert.Single(result.Failures);
        Assert.Equal("/dir", result.Failures[0].Path);
        Assert.Equal("Directory '/dir' is not empty.", result.Failures[0].Message);

        Assert.True(provider.TryGetNode("/dir", out var liveDir) && liveDir!.IsDirectory);
        Assert.True(provider.TryGetNode("/dir/new-child", out var liveChild) && liveChild!.IsDirectory);
        var listing = await provider.GetDirectoryListing("/dir");
        Assert.Contains(listing.Entries, e => e.Name == "new-child" && e.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory);
    }

    [Fact]
    public async Task InMemoryFileProvider_DirectoryOverwriteWithFileOverDirectory_RecordsTransferFailureInsteadOfThrowing()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "bundle"
                  IsDirectory: true
                  Children:
                    - Name: "item.bin"
                      IsDirectory: false
                      Size: 100
            - Name: "dst"
              IsDirectory: true
              Children:
                - Name: "bundle"
                  IsDirectory: true
                  Children:
                    - Name: "item.bin"
                      IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yaml);

        var copyResult = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/bundle"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Overwrite,
        });

        Assert.False(copyResult.Cancelled);
        Assert.Equal(0, copyResult.FilesTransferred);
        Assert.Single(copyResult.Failures);
        Assert.Equal("/src/bundle/item.bin", copyResult.Failures[0].Source);
        Assert.Equal("/dst/bundle/item.bin", copyResult.Failures[0].Destination);
        Assert.Contains("copy", copyResult.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(provider.TryGetNode("/dst/bundle/item.bin", out var copyDest) && copyDest!.IsDirectory);

        var moveResult = await provider.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/src/bundle"],
            TargetDirectory = "/dst",
            Kind = TransferKind.Move,
            Collision = TransferCollisionPolicy.Overwrite,
        });

        Assert.False(moveResult.Cancelled);
        Assert.Equal(0, moveResult.FilesTransferred);
        Assert.Single(moveResult.Failures);
        Assert.Equal("/src/bundle/item.bin", moveResult.Failures[0].Source);
        Assert.Equal("/dst/bundle/item.bin", moveResult.Failures[0].Destination);
        Assert.Contains("move", moveResult.Failures[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(provider.TryGetNode("/src/bundle/item.bin", out _));
        Assert.True(provider.TryGetNode("/dst/bundle/item.bin", out var moveDest) && moveDest!.IsDirectory);
    }
}

[Collection(HeadlessAvaloniaCollection.Name)]
public class MockSlowTransferUiTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _fixture;
    private readonly string _tempDir;

    public MockSlowTransferUiTests(HeadlessAvaloniaFixture fixture)
    {
        _fixture = fixture;
        _tempDir = Path.Combine(Path.GetTempPath(), $"cc-slow-ui-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_tempDir))
        {
            System.IO.Directory.Delete(_tempDir, true);
        }
    }

    private string WriteYaml(string yaml)
    {
        var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, yaml);
        return path;
    }

    private static async Task WaitForInitialLoadAsync(MainViewModel vm, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (!vm.Left.IsLoading && !vm.Right.IsLoading)
            {
                return;
            }

            await Task.Delay(15);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.Left.IsLoading || vm.Right.IsLoading, "Initial pane loads did not finish in time.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failureMessage, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            await Task.Delay(15);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), failureMessage);
    }

    [Fact]
    public async Task SingleLargeFileCopy_AnimatesByteWeightedPercentAndTelemetry()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "archive.tar.zst"
                  IsDirectory: false
                  Size: 10000000
                  TransferDelayMs: 560
            - Name: "dst"
              IsDirectory: true
            """);

        await _fixture.OnUiThreadAsync(async () =>
        {
            var provider = new InMemoryFileProvider(yaml);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Mock,
                alreadyConnected: true);

            await WaitForInitialLoadAsync(vm);

            var observedPercents = new ConcurrentQueue<double>();
            var observedOpPercents = new ConcurrentQueue<double>();
            var observedRates = new ConcurrentQueue<double?>();

            vm.Left.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PaneViewModel.Percent))
                {
                    observedPercents.Enqueue(vm.Left.Percent);
                }
                else if (e.PropertyName == nameof(PaneViewModel.OperationPercent))
                {
                    observedOpPercents.Enqueue(vm.Left.OperationPercent);
                }
                else if (e.PropertyName == nameof(PaneViewModel.OperationBytesPerSecond))
                {
                    observedRates.Enqueue(vm.Left.OperationBytesPerSecond);
                }
            };

            var task = vm.Left.Transfer(
                vm.Right,
                TransferKind.Copy,
                "/dst",
                TransferCollisionPolicy.Skip,
                ["/src/archive.tar.zst"]);

            await WaitUntilAsync(() => task.IsCompleted, "Copy transfer did not complete in time.");
            var result = await task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(result);
            Assert.False(result!.Cancelled);
            Assert.Equal(1, result.FilesTransferred);
            Assert.False(vm.Left.IsTransferring);
            Assert.Equal(0, vm.Left.Percent);

            var midPercents = observedPercents.Where(p => p > 0 && p < 100).ToList();
            var midOpPercents = observedOpPercents.Where(p => p > 0 && p < 100).ToList();
            Assert.True(midPercents.Count >= 2, $"Expected smooth byte-weighted Percent ticks between 0 and 100, got [{string.Join(", ", observedPercents)}]");
            Assert.True(midOpPercents.Count >= 2, $"Expected smooth OperationPercent ticks between 0 and 100, got [{string.Join(", ", observedOpPercents)}]");
            Assert.Contains(observedRates, r => r is > 0);
        });
    }

    [Fact]
    public async Task SingleLargeFileMove_CancelTransfer_AbortsPromptlyAndLeavesStateClean()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "huge.iso"
                  IsDirectory: false
                  Size: 5120000000
                  TransferDelayMs: 5000
            - Name: "dst"
              IsDirectory: true
            """);

        await _fixture.OnUiThreadAsync(async () =>
        {
            var provider = new InMemoryFileProvider(yaml);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Mock,
                alreadyConnected: true);

            await WaitForInitialLoadAsync(vm);

            var task = vm.Left.Transfer(
                vm.Right,
                TransferKind.Move,
                "/dst",
                TransferCollisionPolicy.Skip,
                ["/src/huge.iso"]);

            await WaitUntilAsync(() => vm.Left.Percent > 0, "Transfer progress did not start ticking.", timeoutMs: 2500);
            Assert.True(vm.Left.IsTransferring);
            Assert.True(vm.Left.Percent > 0 && vm.Left.Percent < 100);

            var sw = Stopwatch.StartNew();
            vm.Left.CancelTransfer();
            await WaitUntilAsync(() => task.IsCompleted, "Cancelled move transfer did not finish in time.", timeoutMs: 2500);
            var result = await task.WaitAsync(TimeSpan.FromSeconds(5));
            sw.Stop();

            Assert.NotNull(result);
            Assert.True(result!.Cancelled);
            Assert.True(sw.ElapsedMilliseconds < 2500, $"Expected prompt cancel, took {sw.ElapsedMilliseconds}ms");
            Assert.False(vm.Left.IsTransferring);
            Assert.Equal(0, vm.Left.Percent);
            Assert.True(provider.TryGetNode("/src/huge.iso", out _));
            Assert.False(provider.TryGetNode("/dst/huge.iso", out _));
        });
    }

    [Fact]
    public async Task BatchWithZeroByteFileBeforeDelayedFile_PercentNeverDecreases()
    {
        var yaml = WriteYaml("""
            - Name: "src"
              IsDirectory: true
              Children:
                - Name: "empty.txt"
                  IsDirectory: false
                  Size: 0
                - Name: "large-slow.bin"
                  IsDirectory: false
                  Size: 1000000
                  TransferDelayMs: 400
            - Name: "dst"
              IsDirectory: true
            """);

        await _fixture.OnUiThreadAsync(async () =>
        {
            var provider = new InMemoryFileProvider(yaml);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Mock,
                alreadyConnected: true);

            await WaitForInitialLoadAsync(vm);

            var percentsDuringTransfer = new List<double>();
            var opPercentsDuringTransfer = new List<double>();
            vm.Left.PropertyChanged += (_, e) =>
            {
                if (!vm.Left.IsTransferring)
                {
                    return;
                }

                if (e.PropertyName == nameof(PaneViewModel.Percent))
                {
                    percentsDuringTransfer.Add(vm.Left.Percent);
                }
                else if (e.PropertyName == nameof(PaneViewModel.OperationPercent))
                {
                    opPercentsDuringTransfer.Add(vm.Left.OperationPercent);
                }
            };

            var task = vm.Left.Transfer(
                vm.Right,
                TransferKind.Copy,
                "/dst",
                TransferCollisionPolicy.Skip,
                ["/src/empty.txt", "/src/large-slow.bin"]);

            await WaitUntilAsync(() => task.IsCompleted, "Batch transfer did not complete in time.");
            var result = await task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(result);
            Assert.False(result!.Cancelled);
            Assert.Equal(2, result.FilesTransferred);

            Assert.Contains(percentsDuringTransfer, p => p > 0 && p < 100);
            Assert.Contains(opPercentsDuringTransfer, p => p > 0 && p < 100);

            for (var i = 1; i < percentsDuringTransfer.Count; i++)
            {
                Assert.True(
                    percentsDuringTransfer[i] >= percentsDuringTransfer[i - 1],
                    $"Percent jumped backwards: [{string.Join(", ", percentsDuringTransfer)}]");
            }

            for (var i = 1; i < opPercentsDuringTransfer.Count; i++)
            {
                Assert.True(
                    opPercentsDuringTransfer[i] >= opPercentsDuringTransfer[i - 1],
                    $"OperationPercent jumped backwards: [{string.Join(", ", opPercentsDuringTransfer)}]");
            }
        });
    }

    [Fact]
    public async Task PreviewController_CloseAndReopenQuickViewWithinDebounceWindow_SuppressesStaleReload()
    {
        var yaml = WriteYaml("""
            - Name: "workspace"
              IsDirectory: true
              Children:
                - Name: "note.txt"
                  IsDirectory: false
                  Size: 100
            """);

        await _fixture.OnUiThreadAsync(async () =>
        {
            var provider = new InMemoryFileProvider(yaml);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Mock,
                alreadyConnected: true);

            await WaitForInitialLoadAsync(vm);

            // Open Quick View, arm a debounced reload, then immediately close and reopen within the debounce window.
            vm.Preview.ToggleQuickView();
            vm.Preview.ScheduleDebouncedReload(debounceMs: 120);
            vm.Preview.ToggleQuickView(); // close
            vm.Preview.ToggleQuickView(); // reopen

            await Task.Delay(30);
            Dispatcher.UIThread.RunJobs();

            // Place a sentinel on ViewModel; if the stale debounce timer fires, LoadItemAsync overwrites it.
            vm.Preview.ViewModel.ShowFallback("Sentinel", string.Empty, "Sentinel", "Sentinel");
            var reloadsAfterSentinel = 0;
            vm.Preview.ViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(UI.Preview.PreviewViewModel.FileName) &&
                    vm.Preview.ViewModel.FileName != "Sentinel")
                {
                    reloadsAfterSentinel++;
                }
            };

            // Wait well past the 120ms debounce window while pumping UI jobs.
            var deadline = Environment.TickCount64 + 300;
            while (Environment.TickCount64 < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, reloadsAfterSentinel);
            Assert.Equal("Sentinel", vm.Preview.ViewModel.FileName);
        });
    }

    [Fact]
    public async Task PreviewController_ToggleHexModeWithinDebounceWindow_SuppressesStaleDebouncedReload()
    {
        var yaml = WriteYaml("""
            - Name: "workspace"
              IsDirectory: true
              Children:
                - Name: "note.txt"
                  IsDirectory: false
                  Size: 100
            """);

        await _fixture.OnUiThreadAsync(async () =>
        {
            var provider = new InMemoryFileProvider(yaml);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Mock,
                alreadyConnected: true);

            await WaitForInitialLoadAsync(vm);

            // Open Quick View, arm a debounced reload, then toggle Hex mode via the direct LoadItemAsync path.
            vm.Preview.ToggleQuickView();
            vm.Preview.ScheduleDebouncedReload(debounceMs: 120);
            await vm.Preview.ToggleHexModeAsync();

            await Task.Delay(30);
            Dispatcher.UIThread.RunJobs();

            // Place a sentinel on ViewModel; if the stale debounce timer fires, LoadItemAsync overwrites it.
            vm.Preview.ViewModel.ShowFallback("Sentinel", string.Empty, "Sentinel", "Sentinel");
            var reloadsAfterSentinel = 0;
            vm.Preview.ViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(UI.Preview.PreviewViewModel.FileName) &&
                    vm.Preview.ViewModel.FileName != "Sentinel")
                {
                    reloadsAfterSentinel++;
                }
            };

            // Wait well past the 120ms debounce window while pumping UI jobs.
            var deadline = Environment.TickCount64 + 300;
            while (Environment.TickCount64 < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, reloadsAfterSentinel);
            Assert.Equal("Sentinel", vm.Preview.ViewModel.FileName);
        });
    }
}
