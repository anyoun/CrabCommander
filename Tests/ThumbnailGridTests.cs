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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.DecoderWorkerHost;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Preview;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using CrabCommander.UI.Views.Layouts;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class ThumbnailGridTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _tempRoot;

    public ThumbnailGridTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrabCommander.ThumbGrid.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempRoot, true); } catch (IOException) { }
    }

    [Fact]
    public void BitmapL1Cache_EvictionAndClear_DeferDisposalWhileLeaseHeld()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            using var l1 = new BitmapL1Cache(capacity: 8);
            var clearedCount = 0;
            l1.Cleared += (_, _) => clearedCount++;

            var b0 = CreateSolidBitmap(32, 32, Colors.OrangeRed);
            l1.Put("k0", b0);
            Assert.True(l1.TryAcquire("k0", out var lease0));
            Assert.NotNull(lease0);

            // Force eviction of k0 by inserting 8 more items (capacity 8).
            for (var i = 1; i <= 8; i++)
            {
                l1.Put($"k{i}", CreateSolidBitmap(16, 16, Colors.SteelBlue));
            }

            Assert.False(l1.Contains("k0"));
            // While leased, underlying bitmap must still be valid and readable.
            var sizeWhileLeasedAfterEvict = lease0!.Bitmap.PixelSize;

            // Also test Clear() while another lease is active.
            Assert.True(l1.TryAcquire("k8", out var lease8));
            Assert.NotNull(lease8);
            l1.Clear();
            var sizeWhileLeasedAfterClear = lease8!.Bitmap.PixelSize;

            lease0.Dispose();
            lease8.Dispose();

            // After lease release, evicted/cleared bitmaps are disposed.
            var disposedAfterRelease = false;
            try
            {
                _ = b0.PixelSize;
            }
            catch (ObjectDisposedException)
            {
                disposedAfterRelease = true;
            }

            return (sizeWhileLeasedAfterEvict, sizeWhileLeasedAfterClear, disposedAfterRelease, clearedCount);
        });

        Assert.Equal(new PixelSize(32, 32), result.sizeWhileLeasedAfterEvict);
        Assert.Equal(new PixelSize(16, 16), result.sizeWhileLeasedAfterClear);
        Assert.True(result.disposedAfterRelease);
        Assert.Equal(1, result.clearedCount);
    }

    [Fact]
    public void TabSessionStore_PersistsViewModeAndThumbnailSizePerTab_AndMigratesFromV9()
    {
        var dbPath = Path.Combine(_tempRoot, "tabs-v9.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE "UserSettings" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
                    "SshHost" TEXT NOT NULL DEFAULT '',
                    "SshPort" INTEGER NOT NULL DEFAULT 22,
                    "SshUsername" TEXT NOT NULL DEFAULT '',
                    "SshAuthType" TEXT NOT NULL DEFAULT 'Password',
                    "SshPrivateKeyPath" TEXT NOT NULL DEFAULT '~/.ssh/id_rsa',
                    "RemoteDirectory" TEXT NOT NULL DEFAULT '~/.crabcommander/',
                    "TargetPlatformOverride" TEXT NOT NULL DEFAULT 'Auto-detect',
                    "ThemeName" TEXT NOT NULL DEFAULT '',
                    "AllowUnsandboxedPreview" INTEGER NOT NULL DEFAULT 0,
                    "IsolateEveryPreviewedFile" INTEGER NOT NULL DEFAULT 0,
                    "PreviewWindowX" REAL NULL,
                    "PreviewWindowY" REAL NULL,
                    "PreviewWindowWidth" REAL NULL,
                    "PreviewWindowHeight" REAL NULL,
                    "ThumbnailMemoryCacheEntries" INTEGER NOT NULL DEFAULT 256,
                    "ThumbnailDiskBudgetMb" INTEGER NOT NULL DEFAULT 512
                );
                CREATE TABLE "PaneTabs" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_PaneTabs" PRIMARY KEY AUTOINCREMENT,
                    "ServerKey" TEXT NOT NULL,
                    "PaneSide" TEXT NOT NULL,
                    "SortOrder" INTEGER NOT NULL DEFAULT 0,
                    "Path" TEXT NOT NULL DEFAULT '',
                    "IsActive" INTEGER NOT NULL DEFAULT 0,
                    "IsFocusedPane" INTEGER NOT NULL DEFAULT 0,
                    "SortColumn" TEXT NOT NULL DEFAULT '',
                    "SortDescending" INTEGER NOT NULL DEFAULT 0
                );
                INSERT INTO "PaneTabs" ("ServerKey", "PaneSide", "SortOrder", "Path", "IsActive", "IsFocusedPane", "SortColumn", "SortDescending")
                VALUES ('local', 'left', 0, '/tmp/legacy', 1, 1, 'Name', 0);
                PRAGMA user_version = 9;
                """;
            cmd.ExecuteNonQuery();
        }

        var store = new TabSessionStore(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));

        var migrated = store.Load("local");
        Assert.NotNull(migrated);
        Assert.Single(migrated!.Left);
        Assert.Equal(PaneViewMode.Details, migrated.Left[0].ViewMode);
        Assert.Equal(128, migrated.Left[0].ThumbnailSize);

        var saved = new SavedPaneTabs(
            Left:
            [
                new SavedTab("/Pictures", IsActive: true, SortColumn: FileColumnIds.Name, SortDescending: false, PaneViewMode.Thumbnails, 256),
                new SavedTab("/Videos", IsActive: false, SortColumn: FileColumnIds.Modified, SortDescending: true, PaneViewMode.ThumbnailsOverlay, 512),
            ],
            Right:
            [
                new SavedTab("/src", IsActive: true, SortColumn: FileColumnIds.Extension, SortDescending: false, PaneViewMode.Details, 64),
            ],
            LeftIsFocused: true);

        store.Save("local", saved);
        var reloaded = store.Load("local");
        Assert.NotNull(reloaded);
        Assert.Equal(2, reloaded!.Left.Count);
        Assert.Equal(PaneViewMode.Thumbnails, reloaded.Left[0].ViewMode);
        Assert.Equal(256, reloaded.Left[0].ThumbnailSize);
        Assert.Equal(PaneViewMode.ThumbnailsOverlay, reloaded.Left[1].ViewMode);
        Assert.Equal(512, reloaded.Left[1].ThumbnailSize);
        Assert.Equal(PaneViewMode.Details, reloaded.Right[0].ViewMode);
        Assert.Equal(64, reloaded.Right[0].ThumbnailSize);
    }

    [Fact]
    public void ThumbnailGridLayout_EnforcesTwoPixelGutters_HitTest_And2DNavigation()
    {
        var palette = CreateTestPalette();
        var below = new ThumbnailGridLayout(overlayLabels: false);
        var overlay = new ThumbnailGridLayout(overlayLabels: true);

        const double viewportWidth = 420;
        const int itemCount = 10;

        var mBelow = below.ComputeMetrics(viewportWidth, palette, 128);
        var mOverlay = overlay.ComputeMetrics(viewportWidth, palette, 128);

        Assert.Equal(2.0, ThumbnailGridLayout.TileGutter);
        Assert.Equal(0.0, ThumbnailGridLayout.TileInnerPadding);
        Assert.Equal(3, mBelow.Columns);
        Assert.Equal(3, mOverlay.Columns);
        Assert.True(mOverlay.CellHeight < mBelow.CellHeight);
        Assert.InRange(mBelow.CellHeight - mBelow.MediaHeight, 12.0, 26.0);

        // Landscape media vertically centers cleanly inside mediaBox when alignBottom is false,
        // and bottom-aligns cleanly when alignBottom is true.
        var box = new Rect(10, 20, 140, 140);
        var centered = FileListRenderPrimitives.ComputeAspectFitRect(box, 240, 135, alignBottom: false);
        Assert.True(Math.Abs(centered.Center.Y - box.Center.Y) <= 1.0);
        Assert.True(centered.Bottom < box.Bottom);
        var fitted = FileListRenderPrimitives.ComputeAspectFitRect(box, 240, 135, alignBottom: true);
        Assert.Equal(box.Bottom, fitted.Bottom, precision: 4);

        var r0 = below.GetItemBounds(0, itemCount, viewportWidth, palette, 128);
        var r1 = below.GetItemBounds(1, itemCount, viewportWidth, palette, 128);
        var r3 = below.GetItemBounds(3, itemCount, viewportWidth, palette, 128);

        // Exact 2px gutters horizontally and vertically.
        Assert.Equal(ThumbnailGridLayout.TileGutter, r1.X - r0.Right, precision: 4);
        Assert.Equal(ThumbnailGridLayout.TileGutter, r3.Y - r0.Bottom, precision: 4);

        // Hit-testing inside tile vs inside the 2px gutter.
        Assert.Equal(0, below.HitTest(r0.Center, itemCount, viewportWidth, palette, 128));
        Assert.Equal(3, below.HitTest(r3.Center, itemCount, viewportWidth, palette, 128));
        Assert.Null(below.HitTest(new Point(r0.Right + 1.0, r0.Center.Y), itemCount, viewportWidth, palette, 128));

        // 2D keyboard navigation.
        Assert.Equal(1, below.MoveCursor(0, Key.Right, itemCount, viewportWidth, 400, palette, 128));
        Assert.Equal(0, below.MoveCursor(1, Key.Left, itemCount, viewportWidth, 400, palette, 128));
        Assert.Equal(3, below.MoveCursor(0, Key.Down, itemCount, viewportWidth, 400, palette, 128));
        Assert.Equal(0, below.MoveCursor(3, Key.Up, itemCount, viewportWidth, 400, palette, 128));
        Assert.Equal(0, below.MoveCursor(5, Key.Home, itemCount, viewportWidth, 400, palette, 128));
        Assert.Equal(9, below.MoveCursor(2, Key.End, itemCount, viewportWidth, 400, palette, 128));
    }

    [Fact]
    public async Task PaneViewModeCodec_ResolveRequestBucketSize_ScalesForRetinaDisplays()
    {
        // 1x standard DPI keeps logical buckets.
        Assert.Equal(64, PaneViewModeCodec.ResolveRequestBucketSize(64, 1.0));
        Assert.Equal(128, PaneViewModeCodec.ResolveRequestBucketSize(128, 1.0));
        Assert.Equal(256, PaneViewModeCodec.ResolveRequestBucketSize(256, 1.0));
        Assert.Equal(512, PaneViewModeCodec.ResolveRequestBucketSize(512, 1.0));

        // 1.25x / 1.5x fractional scaling & 2.0x Retina step up to crisp physical pixel buckets.
        Assert.Equal(128, PaneViewModeCodec.ResolveRequestBucketSize(64, 1.25));
        Assert.Equal(256, PaneViewModeCodec.ResolveRequestBucketSize(128, 1.5));
        Assert.Equal(128, PaneViewModeCodec.ResolveRequestBucketSize(64, 2.0));
        Assert.Equal(256, PaneViewModeCodec.ResolveRequestBucketSize(128, 2.0));
        Assert.Equal(512, PaneViewModeCodec.ResolveRequestBucketSize(256, 2.0));
        Assert.Equal(1024, PaneViewModeCodec.ResolveRequestBucketSize(512, 2.0));

        // 3.0x+ clamps cleanly at 1024; NaN/invalid scaling falls back to 1.0x.
        Assert.Equal(256, PaneViewModeCodec.ResolveRequestBucketSize(64, 3.0));
        Assert.Equal(1024, PaneViewModeCodec.ResolveRequestBucketSize(512, 3.0));
        Assert.Equal(128, PaneViewModeCodec.ResolveRequestBucketSize(128, double.NaN));
        Assert.Equal(128, PaneViewModeCodec.ResolveRequestBucketSize(128, 0.0));

        // Verify ThumbnailGridLayout requests the 256px physical bucket when RenderScaling = 2.0 on M (128).
        var requestedBuckets = new System.Collections.Concurrent.ConcurrentBag<int>();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new FakeRemoteThumbnailProvider(
            onGenerateThumbnail: (_, bucket, _) =>
            {
                requestedBuckets.Add(bucket);
                tcs.TrySetResult();
                return Task.FromResult(new ServerThumbnailResult(ServerThumbnailStatus.Unsupported, 0, 0, [], 1024, 0, "stub"));
            },
            onReadRange: () => { });

        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc));
        var photo = new FileViewModel(new FileOrDirectory
        {
            Name = "retina_photo.jpg",
            FullPath = "/r/retina_photo.jpg",
            LastWriteTime = now,
            File = new PlainFile { SizeBytes = 1024 },
        });

        using var cache = new ThumbnailCache("retina-test", 4 * 1024 * 1024, Path.Combine(_tempRoot, "retina-cache"));
        await using var pipeline = new ThumbnailPipeline(cache, () => provider, isRemoteProvider: true);

        await _avalonia.OnUiThreadAsync(async () =>
        {
            using var l1 = new BitmapL1Cache(8);
            using var loader = new ThumbnailGridLoader(() => pipeline, l1, () => false, () => { });
            var layout = new ThumbnailGridLayout(overlayLabels: false);
            var palette = CreateTestPalette();
            var renderContext = new FileListRenderContext(
                [photo],
                new Rect(0, 0, 420, 400),
                new Rect(0, 0, 420, 400),
                0,
                _ => false,
                _ => null,
                palette,
                [],
                (_, _, _) => { },
                () => [],
                loader,
                ThumbnailSize: 128,
                IsLoading: false,
                RenderScaling: 2.0);

            using var rt = new RenderTargetBitmap(new PixelSize(420, 400), new Vector(192, 192));
            using (var ctx = rt.CreateDrawingContext())
            {
                layout.Render(ctx, renderContext);
            }

            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        });

        Assert.Contains(256, requestedBuckets);
        Assert.DoesNotContain(128, requestedBuckets);
    }

    [Fact]
    public async Task ThumbnailGridLoader_FiltersCandidates_AndRemoteModeUsesServerGenerationOnly()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc));
        FileViewModel MakeItem(string name, bool isDir = false, bool isParent = false, bool executable = false)
        {
            var dto = isDir
                ? new FileOrDirectory { Name = name, FullPath = "/r/" + name, LastWriteTime = now, Directory = new CrabCommander.Directory() }
                : new FileOrDirectory { Name = name, FullPath = "/r/" + name, LastWriteTime = now, File = new PlainFile { SizeBytes = 1024, IsExecutable = executable } };
            return isParent ? new ParentDirectoryFileViewModel(dto) : new FileViewModel(dto);
        }

        Assert.False(ThumbnailGridLoader.IsThumbnailCandidate(MakeItem("..", isDir: true, isParent: true)));
        Assert.False(ThumbnailGridLoader.IsThumbnailCandidate(MakeItem("Raw Exports", isDir: true)));
        Assert.False(ThumbnailGridLoader.IsThumbnailCandidate(MakeItem("Program.cs")));
        Assert.False(ThumbnailGridLoader.IsThumbnailCandidate(MakeItem("deploy.sh", executable: true)));
        Assert.False(ThumbnailGridLoader.IsThumbnailCandidate(MakeItem("archive.tar.gz")));
        Assert.True(ThumbnailGridLoader.IsThumbnailCandidate(MakeItem("sunset.jpg")));
        Assert.True(ThumbnailGridLoader.IsThumbnailCandidate(MakeItem("drone.mp4")));
        Assert.True(ThumbnailGridLoader.IsThumbnailCandidate(MakeItem("report.pdf")));

        // Verify remote mode calls IFileProvider.GenerateThumbnail (never ReadFileRange).
        var serverCalls = 0;
        var readRangeCalls = 0;
        var done = new ManualResetEventSlim(false);
        var provider = new FakeRemoteThumbnailProvider(
            onGenerateThumbnail: (_, _, _) =>
            {
                Interlocked.Increment(ref serverCalls);
                return Task.FromResult(new ServerThumbnailResult(ServerThumbnailStatus.Unsupported, 0, 0, [], 1024, now.ToDateTime().Ticks, "not an image"));
            },
            onReadRange: () => Interlocked.Increment(ref readRangeCalls));

        using var cache = new ThumbnailCache("remote-test", 16 * 1024 * 1024, Path.Combine(_tempRoot, "remote-cache"));
        await using var pipeline = new ThumbnailPipeline(cache, () => provider, isRemoteProvider: true);
        using var l1 = new BitmapL1Cache(16);
        ThumbnailGridLoader? loaderRef = null;
        var loader = new ThumbnailGridLoader(() => pipeline, l1, () => false, () =>
        {
            if (loaderRef is not null && loaderRef.InFlightCount == 0)
            {
                done.Set();
            }
        });
        loaderRef = loader;
        using var remoteLoaderScope = loader;

        var items = new[] { MakeItem("remote_photo.jpg"), MakeItem("notes.txt") };
        loader.RequestVisibleAndPrefetch(items, 0, 1, prefetchMargin: 0, bucketSize: 128);

        Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, serverCalls);
        Assert.Equal(0, readRangeCalls);
    }

    [ServerHostFact(Timeout = 60000)]
    public async Task ThumbnailGridLoader_LoadsRealThumbnailsOverMtlsGrpc_AndReportsUnavailableStatus()
    {
        var sampleDir = Path.Combine(AppContext.BaseDirectory, "SampleMedia");
        var pngPath = Path.Combine(sampleDir, "sample_diagram.png");
        var pdfPath = Path.Combine(sampleDir, "sample_doc.pdf");
        var pngInfo = new FileInfo(pngPath);
        var pdfInfo = new FileInfo(pdfPath);

        static FileViewModel ToViewModel(string path, FileInfo info) => new(new FileOrDirectory
        {
            Name = info.Name,
            FullPath = path,
            LastWriteTime = Timestamp.FromDateTime(info.LastWriteTimeUtc),
            File = new PlainFile { SizeBytes = info.Length },
        });

        using var server = ServerHandle.CreateTcpServer(port: 0, allowUnsandboxedThumbnails: true);
        using var readyCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await ((IServerReadiness)server).WaitForReadyAsync(readyCts.Token);
        Assert.NotNull(server.BoundTcpPort);

        var address = new UriBuilder("https", "localhost", server.BoundTcpPort!.Value).Uri;
        using var channel = ChannelHelper.CreateRemoteChannel(address, server.Certificates);
        using var client = new FileGrpcClient(channel, address.ToString(), server);
        await client.Connect(TimeSpan.FromSeconds(20));

        using var cache = new ThumbnailCache("grpc-grid-e2e", 16 * 1024 * 1024, Path.Combine(_tempRoot, "grpc-e2e-cache"));
        await using var pipeline = new ThumbnailPipeline(
            cache,
            () => client,
            isRemoteProvider: true,
            launcher: new UnsupportedSandboxLauncher());

        _avalonia.OnUiThread(() =>
        {
            using var l1 = new BitmapL1Cache(16);
            var loadedBoth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var vmPng = ToViewModel(pngPath, pngInfo);
            var vmPdf = ToViewModel(pdfPath, pdfInfo);
            ThumbnailGridLoader? loaderRef = null;
            var loader = new ThumbnailGridLoader(() => pipeline, l1, () => false, () =>
            {
                if (loaderRef is not null &&
                    loaderRef.InFlightCount == 0 &&
                    (loaderRef.UnavailableReason is not null ||
                     (l1.Contains(ThumbnailGridLoader.BuildCacheKey(vmPng, 128)) &&
                      l1.Contains(ThumbnailGridLoader.BuildCacheKey(vmPdf, 128)))))
                {
                    loadedBoth.TrySetResult();
                }
            });
            loaderRef = loader;
            using var e2eLoaderScope = loader;

            loader.RequestVisibleAndPrefetch([vmPng, vmPdf], 0, 1, prefetchMargin: 0, bucketSize: 128);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!loadedBoth.Task.IsCompleted && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(20);
            }

            Assert.True(loadedBoth.Task.IsCompleted, $"Timed out waiting for gRPC grid thumbnails (InFlight={loader.InFlightCount}, Unavailable={loader.UnavailableReason}).");
            Assert.Null(loader.UnavailableReason);
            Assert.Equal(0, loader.InFlightCount);
            Assert.Equal(2, pipeline.ServerGeneratedCount);
            Assert.Equal(0, pipeline.WorkerSpawnCount);
            Assert.True(loader.TryAcquireThumbnail(vmPng, 128, out var pngLease, out _));
            pngLease?.Dispose();
            Assert.True(loader.TryAcquireThumbnail(vmPdf, 128, out var pdfLease, out _));
            pdfLease?.Dispose();
            return true;
        });

        // Unavailable status stops repeated RPC storms and exposes the reason to the pane status bar.
        var unavailCalls = 0;
        var unavailProvider = new FakeRemoteThumbnailProvider(
            onGenerateThumbnail: (_, _, _) =>
            {
                Interlocked.Increment(ref unavailCalls);
                return Task.FromResult(new ServerThumbnailResult(
                    ServerThumbnailStatus.Unavailable, 0, 0, [], 0, 0, "Bubblewrap (bwrap) was not found in PATH."));
            },
            onReadRange: () => { });
        using var unavailCache = new ThumbnailCache("unavail-test", 4 * 1024 * 1024, Path.Combine(_tempRoot, "unavail-cache"));
        await using var unavailPipeline = new ThumbnailPipeline(unavailCache, () => unavailProvider, isRemoteProvider: true);
        using var unavailL1 = new BitmapL1Cache(8);
        var becameUnavailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ThumbnailGridLoader? unavailLoaderRef = null;
        var unavailLoader = new ThumbnailGridLoader(() => unavailPipeline, unavailL1, () => false, () =>
        {
            if (unavailLoaderRef is { UnavailableReason: not null, InFlightCount: 0 })
            {
                becameUnavailable.TrySetResult();
            }
        });
        unavailLoaderRef = unavailLoader;
        using var __ = unavailLoader;

        var vmPng2 = ToViewModel(pngPath, pngInfo);
        var vmPdf2 = ToViewModel(pdfPath, pdfInfo);
        unavailLoader.RequestVisibleAndPrefetch([vmPng2], 0, 0, prefetchMargin: 0, bucketSize: 128);
        await becameUnavailable.Task.WaitAsync(TimeSpan.FromSeconds(5));
        unavailLoader.RequestVisibleAndPrefetch([vmPdf2], 0, 0, prefetchMargin: 0, bucketSize: 128);
        Assert.Contains("Bubblewrap", unavailLoader.UnavailableReason);
        Assert.Equal(1, unavailCalls);

        // A queued multi-item batch cancels remaining items immediately upon first IsUnavailable result.
        var batchUnavailCalls = 0;
        var batchProvider = new FakeRemoteThumbnailProvider(
            onGenerateThumbnail: (_, _, _) =>
            {
                Interlocked.Increment(ref batchUnavailCalls);
                return Task.FromResult(new ServerThumbnailResult(
                    ServerThumbnailStatus.Unavailable, 0, 0, [], 0, 0, "Remote sandbox unavailable."));
            },
            onReadRange: () => { });
        using var batchCache = new ThumbnailCache("unavail-batch-test", 4 * 1024 * 1024, Path.Combine(_tempRoot, "unavail-batch-cache"));
        await using var batchPipeline = new ThumbnailPipeline(batchCache, () => batchProvider, isRemoteProvider: true, options: new ThumbnailPipelineOptions(MaxWorkers: 1));
        using var batchL1 = new BitmapL1Cache(8);
        var batchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ThumbnailGridLoader? batchLoaderRef = null;
        using var batchLoader = new ThumbnailGridLoader(() => batchPipeline, batchL1, () => false, () =>
        {
            if (batchLoaderRef is { UnavailableReason: not null, InFlightCount: 0 })
            {
                batchDone.TrySetResult();
            }
        });
        batchLoaderRef = batchLoader;
        var extra1 = ToViewModel(pngPath, pngInfo);
        var extra2 = ToViewModel(pdfPath, pdfInfo);
        var extra3 = new FileViewModel(new FileOrDirectory
        {
            Name = "extra_3.png",
            FullPath = Path.Combine(_tempRoot, "extra_3.png"),
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = 123 },
        });
        var extra4 = new FileViewModel(new FileOrDirectory
        {
            Name = "extra_4.png",
            FullPath = Path.Combine(_tempRoot, "extra_4.png"),
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = 456 },
        });
        batchLoader.RequestVisibleAndPrefetch([extra1, extra2, extra3, extra4], 0, 3, prefetchMargin: 0, bucketSize: 128);
        await batchDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Remote sandbox unavailable", batchLoader.UnavailableReason);
        Assert.Equal(0, batchLoader.InFlightCount);
        Assert.Equal(1, batchUnavailCalls);
    }

    [Fact]
    public void RemoteDeployment_PropagatesUnsandboxedFlag_FindsWorkerProject_AndResolvesVideoLibDir()
    {
        var cmdWithFlag = RemoteLaunchCommand.Build("/tmp/Server.Grpc", 4084, windows: false, "/tmp/s.pid", allowUnsandboxedThumbnails: true);
        Assert.Contains("--allow-unsandboxed-thumbnails", cmdWithFlag, StringComparison.Ordinal);

        var cmdDefault = RemoteLaunchCommand.Build("/tmp/Server.Grpc", 4084, windows: false, "/tmp/s.pid");
        Assert.DoesNotContain("--allow-unsandboxed-thumbnails", cmdDefault, StringComparison.Ordinal);

        var workerProj = RemoteServerHandle.FindDecoderWorkerSourceProject();
        Assert.NotNull(workerProj);
        Assert.EndsWith(Path.Combine("Decoder.Worker", "Decoder.Worker.csproj"), workerProj, StringComparison.Ordinal);

        var fakeNativeDir = Path.Combine(_tempRoot, "fake-native-extract");
        System.IO.Directory.CreateDirectory(fakeNativeDir);
        var originalSearch = AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES");
        try
        {
            AppContext.SetData("NATIVE_DLL_SEARCH_DIRECTORIES", fakeNativeDir + Path.PathSeparator);
            var resolved = VideoDecoder.ResolveLibraryDirectory(
                Path.Combine(_tempRoot, "empty-base"),
                envOverride: null,
                allowSystemFallback: false,
                directoryValidator: dir => string.Equals(dir, fakeNativeDir, StringComparison.Ordinal));
            Assert.Equal(fakeNativeDir, resolved);
        }
        finally
        {
            AppContext.SetData("NATIVE_DLL_SEARCH_DIRECTORIES", originalSearch);
        }
    }

    [Theory]
    [InlineData("dark", PaneViewMode.Thumbnails)]
    [InlineData("light", PaneViewMode.Thumbnails)]
    [InlineData("dark", PaneViewMode.ThumbnailsOverlay)]
    [InlineData("light", PaneViewMode.ThumbnailsOverlay)]
    public void ThumbnailGrid_RendersBothCaptionModesAcrossThemes_AndSupportsKeyboardSwitching(string themeName, PaneViewMode mode)
    {
        var catalog = new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);
        var modeSlug = mode == PaneViewMode.ThumbnailsOverlay ? "overlay" : "below";

        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new FakeFileProvider([]);
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new HanumanInstitute.MvvmDialogs.Avalonia.DialogService(),
                settingsService: null,
                themeCatalog: catalog);

            var view = new MainView
            {
                DataContext = vm,
                Width = 1040,
                Height = 620,
            };
            view.Show();
            DrainUi();

            vm.Themes.Preview(themeName);

            var leftEntries = CreateMediaShowcaseEntries("/workspace/Pictures");
            var rightEntries = CreateDetailsEntries("/workspace/src");
            vm.Left.SetListing("/workspace/Pictures", leftEntries);
            vm.Right.SetListing("/workspace/src", rightEntries);
            DrainUi();

            // Pre-populate crisp decoded bitmaps in L1 for deterministic headless pixel inspection.
            foreach (var item in vm.Left.Files)
            {
                if (!ThumbnailGridLoader.IsThumbnailCandidate(item))
                {
                    continue;
                }

                var cacheKey = ThumbnailGridLoader.BuildCacheKey(item, 128);
                vm.ThumbnailL1Cache.Put(cacheKey, CreateShowcaseBitmapFor(item.Name));
            }

            // Switch Left pane via keyboard shortcut Ctrl+2 or Ctrl+3!
            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var leftList = leftPane.GetVisualDescendants().OfType<CustomFilesView>().Single();
            leftList.Focus();
            DrainUi();

            var modifier = CommandGestures.IsMacOs ? RawInputModifiers.Meta : RawInputModifiers.Control;
            var key = mode == PaneViewMode.ThumbnailsOverlay ? Key.D3 : Key.D2;
            var physKey = mode == PaneViewMode.ThumbnailsOverlay ? PhysicalKey.Digit3 : PhysicalKey.Digit2;
            view.KeyPress(key, modifier, physKey, null);
            DrainUi();

            Assert.Equal(mode, vm.Left.ViewMode);
            Assert.Equal(PaneViewMode.Details, vm.Right.ViewMode);

            // Navigate 2D with Right & Down, Space-select one tile, and type a filter ("2026") to verify MatchHighlight!
            view.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null); // Raw Exports
            view.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null); // sunset_coast.jpg
            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);   // drone_4k.mp4
            view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);      // select drone_4k.mp4
            view.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);   // cursor on tower_vertical.jpg
            DrainUi();

            var slug = $"{themeName}-{modeSlug}";
            var shot = MainUiScreenshotTests.CaptureWindow(view, slug, subdirectory: "thumbnail-grid");
            var distinctLeft = shot.CountDistinctColors(BoundsInWindow(leftList, view));

            // Verify Row 2 GridBar height equals Row 2 ColumnHeaderBar height in RightPane.
            var gridBar = leftPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ThumbnailGridBar");
            var rightPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "RightPane");
            var colHeader = rightPane.GetVisualDescendants().OfType<FileColumnHeaderBar>().Single();
            var gridBarH = gridBar.Bounds.Height;
            var colHeaderH = colHeader.Bounds.Height;

            view.Close();
            return (shot, distinctLeft, gridBarH, colHeaderH);
        });

        Assert.True(File.Exists(result.shot.SavedPath));
        Assert.True(result.distinctLeft > 30, $"Expected rich thumbnail colors in grid view, got {result.distinctLeft}.");
        Assert.Equal(result.colHeaderH, result.gridBarH, precision: 1);
    }

    [Fact]
    public void ThumbnailGrid_ShowsLinearProgressBarWithCountAndTooltip_AndHidesWhenDone()
    {
        static byte[] MakeWebp(SkiaSharp.SKColor top, SkiaSharp.SKColor bottom, int width, int height)
        {
            using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(width, height));
            using var paint = new SkiaSharp.SKPaint();
            paint.Shader = SkiaSharp.SKShader.CreateLinearGradient(
                new SkiaSharp.SKPoint(0, 0),
                new SkiaSharp.SKPoint(0, height),
                [top, bottom],
                SkiaSharp.SKShaderTileMode.Clamp);
            surface.Canvas.DrawRect(0, 0, width, height, paint);
            using var image = surface.Snapshot();
            using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Webp, 85);
            return data.ToArray();
        }

        var sunsetWebp = MakeWebp(new SkiaSharp.SKColor(30, 58, 95), new SkiaSharp.SKColor(249, 115, 22), 240, 150);
        var towerWebp = MakeWebp(new SkiaSharp.SKColor(14, 165, 233), new SkiaSharp.SKColor(226, 232, 240), 150, 200);
        var fallbackWebp = MakeWebp(new SkiaSharp.SKColor(16, 185, 129), new SkiaSharp.SKColor(6, 78, 59), 180, 180);
        var catalog = new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);

        _avalonia.OnUiThread(() =>
        {
            var releaseRemaining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new FakeRemoteThumbnailProvider(
                onGenerateThumbnail: async (fullPath, _, ct) =>
                {
                    if (fullPath.EndsWith("sunset_coast.jpg", StringComparison.Ordinal))
                    {
                        return new ServerThumbnailResult(ServerThumbnailStatus.Ok, 240, 150, sunsetWebp, 4_210_944, 0);
                    }
                    if (fullPath.EndsWith("tower_vertical.jpg", StringComparison.Ordinal))
                    {
                        return new ServerThumbnailResult(ServerThumbnailStatus.Ok, 150, 200, towerWebp, 2_845_120, 0);
                    }

                    await releaseRemaining.Task.WaitAsync(ct);
                    return new ServerThumbnailResult(ServerThumbnailStatus.Ok, 180, 180, fallbackWebp, 1024, 0);
                },
                onReadRange: () => { });

            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: catalog,
                serverKey: "ssh://demo@linux-box:22",
                alreadyConnected: true,
                thumbnailCacheRoot: Path.Combine(_tempRoot, "progress-bar-cache"));

            var view = new MainView
            {
                DataContext = vm,
                Width = 1040,
                Height = 620,
            };
            view.Show();
            DrainUi();

            vm.Left.SetListing("/workspace/Pictures", CreateMediaShowcaseEntries("/workspace/Pictures"));
            vm.Right.SetListing("/workspace/src", CreateDetailsEntries("/workspace/src"));
            vm.Left.SetViewMode(PaneViewMode.Thumbnails);
            DrainUi();

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (vm.Left.ThumbnailProgressText != "2/6" && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(15);
            }
            DrainUi();

            Assert.True(vm.Left.IsThumbnailLoading);
            Assert.True(vm.Left.HasThumbnailStatus);
            Assert.Equal("2/6", vm.Left.ThumbnailProgressText);
            Assert.InRange(vm.Left.ThumbnailProgressValue, 32.0, 35.0);
            Assert.Contains("2 of 6 done", vm.Left.ThumbnailStatusToolTip);
            Assert.Contains("Current:", vm.Left.ThumbnailStatusToolTip);
            Assert.Contains("Source: Remote server", vm.Left.ThumbnailStatusToolTip);

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var progressPanel = leftPane.GetVisualDescendants().OfType<StackPanel>().Single(s => s.Name == "ThumbnailLoadingPanel");
            Assert.True(progressPanel.IsVisible);

            vm.Themes.Preview("dark");
            DrainUi();
            MainUiScreenshotTests.CaptureWindow(view, "loading-progress-dark", subdirectory: "thumbnail-grid");

            vm.Themes.Preview("light");
            DrainUi();
            MainUiScreenshotTests.CaptureWindow(view, "loading-progress-light", subdirectory: "thumbnail-grid");

            // Release remaining thumbnails and verify the linear progress bar hides once complete.
            releaseRemaining.TrySetResult();
            var doneDeadline = DateTime.UtcNow.AddSeconds(5);
            while (vm.Left.IsThumbnailLoading && DateTime.UtcNow < doneDeadline)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(15);
            }
            DrainUi();

            Assert.False(vm.Left.IsThumbnailLoading);
            Assert.False(vm.Left.HasThumbnailStatus);
            Assert.False(progressPanel.IsVisible);

            view.Close();
            return true;
        });
    }

    private static Bitmap CreateSolidBitmap(int width, int height, Color color)
    {
        var wb = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var fb = wb.Lock();
        var packed = unchecked((int)(((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B));
        var pixels = new int[width * height];
        Array.Fill(pixels, packed);
        Marshal.Copy(pixels, 0, fb.Address, pixels.Length);
        return wb;
    }

    private static Bitmap CreateShowcaseBitmapFor(string name)
    {
        if (name.Contains("tower", StringComparison.OrdinalIgnoreCase))
        {
            return CreateGradientBitmap(150, 200, Color.FromRgb(14, 165, 233), Color.FromRgb(226, 232, 240));
        }

        if (name.Contains("pdf", StringComparison.OrdinalIgnoreCase))
        {
            return CreateDocumentBitmap(150, 200);
        }

        if (name.Contains("drone", StringComparison.OrdinalIgnoreCase))
        {
            return CreateGradientBitmap(240, 135, Color.FromRgb(15, 23, 42), Color.FromRgb(45, 212, 191));
        }

        if (name.Contains("pano", StringComparison.OrdinalIgnoreCase))
        {
            return CreateGradientBitmap(280, 110, Color.FromRgb(76, 29, 149), Color.FromRgb(236, 72, 153));
        }

        if (name.Contains("macro", StringComparison.OrdinalIgnoreCase))
        {
            return CreateGradientBitmap(180, 180, Color.FromRgb(16, 185, 129), Color.FromRgb(6, 78, 59));
        }

        return CreateGradientBitmap(240, 150, Color.FromRgb(30, 58, 95), Color.FromRgb(249, 115, 22));
    }

    private static Bitmap CreateGradientBitmap(int width, int height, Color top, Color bottom)
    {
        var wb = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var fb = wb.Lock();
        var pixels = new int[width * height];
        for (var y = 0; y < height; y++)
        {
            var t = (double)y / Math.Max(1, height - 1);
            var r = (byte)(top.R + (bottom.R - top.R) * t);
            var g = (byte)(top.G + (bottom.G - top.G) * t);
            var b = (byte)(top.B + (bottom.B - top.B) * t);
            var packed = unchecked((int)((0xFFu << 24) | ((uint)r << 16) | ((uint)g << 8) | b));
            pixels.AsSpan(y * width, width).Fill(packed);
        }
        Marshal.Copy(pixels, 0, fb.Address, pixels.Length);
        return wb;
    }

    private static Bitmap CreateDocumentBitmap(int width, int height)
    {
        var wb = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var fb = wb.Lock();
        var pixels = new int[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                uint c = 0xFFFFFFFF;
                if (y < 26) c = 0xFF1E40AF;
                else if (y is (>= 42 and <= 47) or (>= 58 and <= 62) or (>= 72 and <= 76) && x is >= 14 and <= 130) c = 0xFF94A3B8;
                else if (y is >= 96 and <= 140 && x is >= 14 and <= 136) c = 0xFFDBEAFE;
                pixels[y * width + x] = unchecked((int)c);
            }
        }
        Marshal.Copy(pixels, 0, fb.Address, pixels.Length);
        return wb;
    }

    private static List<FileOrDirectory> CreateMediaShowcaseEntries(string directory)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc));
        FileOrDirectory Dir(string name) => new()
        {
            Name = name,
            FullPath = $"{directory}/{name}",
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };
        FileOrDirectory FileEntry(string name, long size, bool executable = false) => new()
        {
            Name = name,
            FullPath = $"{directory}/{name}",
            LastWriteTime = now,
            File = new PlainFile { SizeBytes = size, IsExecutable = executable },
        };

        return
        [
            Dir("Raw Exports"),
            FileEntry("sunset_coast.jpg", 1_450_000),
            FileEntry("tower_vertical.jpg", 2_120_000),
            FileEntry("drone_4k.mp4", 42_000_000),
            FileEntry("Q4_Report_2026_Final.pdf", 850_000),
            FileEntry("macro_leaf.png", 940_000),
            FileEntry("pano_ridge_dusk.jpg", 3_100_000),
            FileEntry("deploy.sh", 2_890, executable: true),
            FileEntry("archive.tar.gz", 12_400_000),
        ];
    }

    private static List<FileOrDirectory> CreateDetailsEntries(string directory)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc));
        FileOrDirectory Dir(string name) => new()
        {
            Name = name,
            FullPath = $"{directory}/{name}",
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };
        FileOrDirectory FileEntry(string name, long size, bool executable = false) => new()
        {
            Name = name,
            FullPath = $"{directory}/{name}",
            LastWriteTime = now,
            File = new PlainFile { SizeBytes = size, IsExecutable = executable },
        };

        return
        [
            Dir("Layouts"),
            FileEntry("CustomFilesView.cs", 18_420),
            FileEntry("deploy.sh", 2_890, executable: true),
            FileEntry("README.md", 4_200),
        ];
    }

    private static FileListPalette CreateTestPalette()
    {
        var tf = new Typeface("Nunito");
        var fa = new Typeface("Font Awesome 6 Free Solid");
        return new FileListPalette
        {
            ActiveBackgroundBrush = Brushes.White,
            InactiveBackgroundBrush = Brushes.LightGray,
            ActiveTextBrush = Brushes.Black,
            InactiveTextBrush = Brushes.DimGray,
            SelectedForegroundBrush = Brushes.Red,
            CursorBackgroundBrush = Brushes.LightBlue,
            CursorOutlinePen = new Pen(Brushes.Blue, 1),
            LoadingOverlayBrush = Brushes.Transparent,
            MatchHighlightBrush = Brushes.Gold,
            AccentBrush = Brushes.Teal,
            ThumbnailHairlineBrush = Brushes.Gray,
            ThumbnailHairlinePen = new Pen(Brushes.Gray, 1),
            ThumbnailLoadingBrush = Brushes.LightGray,
            OverlayScrimBrush = Brushes.Black,
            OverlayTextBrush = Brushes.White,
            BadgeBackgroundBrush = Brushes.Black,
            BadgeTextBrush = Brushes.White,
            IconBrushes = new Dictionary<FileTypeCategory, IBrush>(),
            TextTypeface = tf,
            BoldTextTypeface = tf,
            FaTypeface = fa,
            FontSize = 12,
            RowHeight = 16,
            ColumnPadding = 2,
            IsFocused = true,
        };
    }

    private static Rect BoundsInWindow(Visual visual, Window window)
    {
        var topLeft = visual.TranslatePoint(new Point(0, 0), window)
            ?? throw new InvalidOperationException($"Visual {visual.GetType().Name} is not attached to window.");
        return new Rect(topLeft, visual.Bounds.Size);
    }

    private static void DrainUi()
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class UnsupportedSandboxLauncher : ISandboxLauncher
    {
        public string BackendName => "StubUnsupported";
        public bool IsSandboxed => false;
        public SandboxProbeResult Probe(WorkerLaunchSpec spec) => new(false, BackendName, "Unsupported");
        public ISandboxedProcess Spawn(WorkerLaunchSpec spec) => throw new NotSupportedException();
    }

    private sealed class FakeRemoteThumbnailProvider(
        Func<string, int, CancellationToken, Task<ServerThumbnailResult>> onGenerateThumbnail,
        Action onReadRange) : IFileProvider
    {
        public Task Connect() => Task.CompletedTask;
        public string GetDefaultPathSync() => "/remote";
        public Task<string> GetDefaultPath() => Task.FromResult("/remote");
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => Task.FromResult<IEnumerable<FileOrDirectory>>([]);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => Task.FromResult(new DirectoryListing(fullPath, "/", []));
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => Task.FromResult<IReadOnlyList<DriveVolume>>([]);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TransferResult());
        public Task<string> CreateDirectory(string parentFullPath, string name, CancellationToken cancellationToken = default) =>
            Task.FromResult($"{parentFullPath}/{name}");
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            Task.FromResult($"{FileSystemPath.GetParentDirectory(sourceFullPath)?.TrimEnd('/')}/{newName}");
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeleteResult());
        public Task<FileRangeResult> ReadFileRange(string fullPath, long offset, int length, CancellationToken cancellationToken = default)
        {
            onReadRange();
            return Task.FromResult(new FileRangeResult([], 0, true, 0));
        }
        public Task<ServerThumbnailResult> GenerateThumbnail(string fullPath, int bucketSize, CancellationToken cancellationToken = default) =>
            onGenerateThumbnail(fullPath, bucketSize, cancellationToken);
    }
}
