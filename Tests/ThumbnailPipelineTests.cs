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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CrabCommander.Common;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Settings;
using CrabCommander.DecoderWorkerHost;
using CrabCommander.UI.Preview;
using CrabCommander.UI.ViewModels;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class ThumbnailPipelineTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly ITestOutputHelper _output;
    private readonly string _tempRoot;
    private readonly string _sampleDir;

    public ThumbnailPipelineTests(HeadlessAvaloniaFixture avalonia, ITestOutputHelper output)
    {
        _avalonia = avalonia;
        _output = output;
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrabThumbTest.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempRoot);
        _sampleDir = Path.Combine(AppContext.BaseDirectory, "SampleMedia");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempRoot, true); } catch { }
    }

    private string SamplePath(string name) => Path.Combine(_sampleDir, name);

    [Fact]
    public void ThumbnailCache_IsolatesPerServer_SeparatesFromSettingsDb_AndInvalidatesOnMtime()
    {
        var cacheRoot = Path.Combine(_tempRoot, "thumb-cache");
        using var localCache = new ThumbnailCache("local", 16 * 1024 * 1024, cacheRoot);
        using var sshCache = new ThumbnailCache("ssh://alice@example.com:22", 16 * 1024 * 1024, cacheRoot);

        Assert.NotEqual(localCache.DatabasePath, sshCache.DatabasePath);
        Assert.NotEqual(SettingsDbContext.DbPath, localCache.DatabasePath);
        Assert.True(File.Exists(localCache.DatabasePath));
        Assert.True(File.Exists(sshCache.DatabasePath));

        var webpA = new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 1, 2, 3, 4 };
        localCache.Put("/photos/a.jpg", 1024, 1000, 128, 128, 96, webpA);
        sshCache.Put("/photos/a.jpg", 1024, 1000, 128, 128, 96, webpA);

        Assert.NotNull(localCache.TryGet("/photos/a.jpg", 1024, 1000, 128));
        Assert.Null(localCache.TryGet("/photos/a.jpg", 1024, 2000, 128)); // mtime changed -> miss
        Assert.Null(localCache.TryGet("/photos/a.jpg", 2048, 1000, 128)); // size changed -> miss

        // Clearing local cache leaves SSH cache intact
        localCache.Clear();
        Assert.Equal(0, localCache.GetStats().EntryCount);
        Assert.Equal(1, sshCache.GetStats().EntryCount);

        // Total stats across servers reflects remaining entry
        var totals = ThumbnailCache.GetStatsAcrossServers(cacheRoot);
        Assert.Equal(1, totals.EntryCount);
    }

    [Fact]
    public void ThumbnailCache_EnforcesLruBudgetEviction()
    {
        var cacheRoot = Path.Combine(_tempRoot, "evict-cache");
        using var cache = new ThumbnailCache("local", 4 * 1024 * 1024, cacheRoot);

        // Store two ~600 KB blobs, then tighten MaxDiskBytes to 1 MB so the older one is evicted.
        var payload1 = new byte[600 * 1024];
        var payload2 = new byte[600 * 1024];
        Random.Shared.NextBytes(payload1);
        Random.Shared.NextBytes(payload2);

        cache.Put("/a.png", 10, 100, 128, 128, 128, payload1);
        Thread.Sleep(25);
        cache.Put("/b.png", 10, 100, 128, 128, 128, payload2);

        // Touch /a.png so /b.png becomes least recently accessed!
        Assert.NotNull(cache.TryGet("/a.png", 10, 100, 128));
        Thread.Sleep(25);

        cache.MaxDiskBytes = 1024 * 1024;
        var stats = cache.GetStats();
        Assert.Equal(1, stats.EntryCount);
        Assert.NotNull(cache.TryGet("/a.png", 10, 100, 128));
        Assert.Null(cache.TryGet("/b.png", 10, 100, 128));
    }

    [Fact]
    public void ExifFastPath_ExtractsEmbeddedThumbnailJpeg()
    {
        // Construct a minimal synthetic JPEG containing an APP1 Exif header + embedded JPEG SOI..EOI.
        var embeddedThumb = new byte[] { 0xFF, 0xD8, 0xFF, 0xDB, 0x00, 0x04, 0x01, 0x02, 0xFF, 0xD9 };
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0xFF, 0xD8 }); // outer SOI
        ms.Write(new byte[] { 0xFF, 0xE1 }); // APP1 marker
        var segLen = 2 + 6 + 4 + embeddedThumb.Length;
        ms.WriteByte((byte)(segLen >> 8));
        ms.WriteByte((byte)(segLen & 0xFF));
        ms.Write("Exif\0\0"u8);
        ms.Write("II*\0"u8);
        ms.Write(embeddedThumb);
        ms.Write(new byte[] { 0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9 });

        var extracted = ImageDecoder.TryExtractExifThumbnailJpeg(ms.ToArray());
        Assert.NotNull(extracted);
        Assert.Equal(embeddedThumb, extracted);
    }

    [Fact]
    public async Task ThumbnailPipeline_GeneratesBatchCacheHitsPoisonPillsAndRecyclesWorkers()
    {
        var cacheRoot = Path.Combine(_tempRoot, "batch-cache");
        using var cache = new ThumbnailCache("local", 64 * 1024 * 1024, cacheRoot);

        // Corrupt image file to test poison-pill negative cache
        var corruptPath = Path.Combine(_tempRoot, "corrupt.png");
        await File.WriteAllBytesAsync(corruptPath, Encoding.UTF8.GetBytes("NOT A REAL PNG HEADER AT ALL"));

        var items = new[]
        {
            MakeReq(SamplePath("sample_diagram.png"), ThumbnailPriority.Viewport),
            MakeReq(SamplePath("sample_photo.jpg"), ThumbnailPriority.Prefetch),
            MakeReq(SamplePath("sample_doc.pdf"), ThumbnailPriority.Viewport),
            MakeReq(SamplePath("sample_clip.mp4"), ThumbnailPriority.Background),
        };

        await using var pipeline = new ThumbnailPipeline(
            cache,
            () => null,
            isRemoteProvider: false,
            launcher: new UnsandboxedProcessLauncher(),
            options: new ThumbnailPipelineOptions(MaxWorkers: 1, RecycleAfterItems: 2));

        var results = await pipeline.ProcessBatchAsync(items);
        Assert.Equal(4, results.Count);
        Assert.All(results, r =>
        {
            Assert.True(r.Supported, $"Expected supported thumbnail for {r.FullPath}: {r.ErrorMessage}");
            Assert.False(r.FromCache);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(r.WebpBytes, 0, 4));
            Assert.Equal("WEBP", Encoding.ASCII.GetString(r.WebpBytes, 8, 4));
        });

        // With 4 items and RecycleAfterItems = 2, worker must have been recycled cleanly!
        Assert.True(pipeline.WorkerSpawnCount >= 2, $"Expected >=2 worker spawns, got {pipeline.WorkerSpawnCount}");

        // Second pass hits L2 cache cleanly!
        var cachedResults = await pipeline.ProcessBatchAsync(items);
        Assert.All(cachedResults, r => Assert.True(r.FromCache));

        // Corrupt file fails once -> recorded as poison-pill -> second attempt skipped immediately
        var corruptReq = MakeReq(corruptPath, ThumbnailPriority.Viewport);
        var fail1 = await pipeline.EnqueueAsync(corruptReq);
        Assert.False(fail1.Supported);
        Assert.True(cache.IsPoisonPill(corruptPath, corruptReq.FileSize, corruptReq.MtimeUtcTicks, corruptReq.BucketSize));

        var fail2 = await pipeline.EnqueueAsync(corruptReq);
        Assert.False(fail2.Supported);
        Assert.Contains("poison-pill", fail2.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BitmapL1Cache_EvictsAndDisposesLeastRecentlyUsed()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            using var l1 = new BitmapL1Cache(capacity: 8);
            l1.Capacity = 8;
            // Fill 8 bitmaps (clamped minimum capacity is 8)
            var bitmaps = new List<WriteableBitmap>();
            for (var i = 0; i < 9; i++)
            {
                var bmp = new WriteableBitmap(new PixelSize(16, 16), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
                bitmaps.Add(bmp);
                l1.Put($"k{i}", bmp);
            }

            var has0 = l1.TryGet("k0", out _); // evicted!
            var has8 = l1.TryGet("k8", out _);
            var count = l1.Count;
            return (count, has0, has8);
        });

        Assert.Equal(8, result.count);
        Assert.False(result.has0);
        Assert.True(result.has8);
    }

    [Fact]
    public void SettingsSchemaV9_MigratesV8AndSettingsViewModelClearsCache()
    {
        var dbPath = Path.Combine(_tempRoot, "v8settings.db");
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
                    "ThemeName" TEXT NOT NULL DEFAULT 'Default',
                    "AllowUnsandboxedPreview" INTEGER NOT NULL DEFAULT 1,
                    "IsolateEveryPreviewedFile" INTEGER NOT NULL DEFAULT 0,
                    "PreviewWindowX" REAL NULL,
                    "PreviewWindowY" REAL NULL,
                    "PreviewWindowWidth" REAL NULL,
                    "PreviewWindowHeight" REAL NULL
                );
                INSERT INTO "UserSettings" ("Id", "ThemeName", "AllowUnsandboxedPreview") VALUES (1, 'Default', 1);
                PRAGMA user_version = 8;
                """;
            cmd.ExecuteNonQuery();
        }

        var service = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        service.Load();

        Assert.Equal(256, service.Current.ThumbnailMemoryCacheEntries);
        Assert.Equal(512, service.Current.ThumbnailDiskBudgetMb);
        Assert.True(service.Current.AllowUnsandboxedPreview);

        var cacheRoot = Path.Combine(_tempRoot, "settings-cache");
        using var cache = new ThumbnailCache("local", 64 * 1024 * 1024, cacheRoot);
        cache.Put("/x.png", 10, 10, 128, 128, 128, new byte[4096]);
        Assert.Equal(1, ThumbnailCache.GetStatsAcrossServers(cacheRoot).EntryCount);

        var svm = new SettingsViewModel(
            ["Default"],
            "Default",
            _ => { },
            new DialogService(),
            thumbnailMemoryCacheEntries: 512,
            thumbnailDiskBudgetMb: 1024,
            thumbnailCacheUsageText: "0.0 MB across 1 cached thumbnail",
            clearThumbnailCache: () =>
            {
                ThumbnailCache.ClearAllServers(cacheRoot);
                var s = ThumbnailCache.GetStatsAcrossServers(cacheRoot);
                return $"Using {s.TotalDiskBytes / (1024.0 * 1024.0):0.0} MB across {s.EntryCount} cached thumbnails";
            });

        Assert.Equal(512, svm.ThumbnailMemoryCacheEntries);
        Assert.Equal(1024, svm.ThumbnailDiskBudgetMb);
        svm.ClearThumbnailCacheCommand.Execute(null);
        Assert.Equal(0, ThumbnailCache.GetStatsAcrossServers(cacheRoot).EntryCount);
        Assert.Contains("0 cached thumbnails", svm.ThumbnailCacheUsageText);
    }

    [Fact]
    public void Benchmark_AvaloniaThumbnailDecodeFormats_WebpVsPngVsRawBgra()
    {
        // Prepare 128x128 synthetic gradient thumbnail encoded as WebP, PNG, and raw BGRA
        const int size = 128;
        using var srcBitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        var pixels = srcBitmap.GetPixelSpan();
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(i % 255);
            pixels[i + 1] = (byte)((i / 4) % 255);
            pixels[i + 2] = 180;
            pixels[i + 3] = 255;
        }
        using var skImg = SKImage.FromBitmap(srcBitmap);
        var webpBytes = skImg.Encode(SKEncodedImageFormat.Webp, 82).ToArray();
        var pngBytes = skImg.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        var rawBgra = pixels.ToArray();

        const int iterations = 50;
        var timings = _avalonia.OnUiThread(() =>
        {
            // Warmup once
            using (var wMs = new MemoryStream(webpBytes)) new Bitmap(wMs).Dispose();
            using (var pMs = new MemoryStream(pngBytes)) new Bitmap(pMs).Dispose();
            PreviewViewModel.CreateBitmapFromBgra(size, size, rawBgra)?.Dispose();

            var swWebp = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                using var ms = new MemoryStream(webpBytes, writable: false);
                using var bmp = new Bitmap(ms);
            }
            swWebp.Stop();

            var swPng = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                using var ms = new MemoryStream(pngBytes, writable: false);
                using var bmp = new Bitmap(ms);
            }
            swPng.Stop();

            var swRaw = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
            {
                using var bmp = PreviewViewModel.CreateBitmapFromBgra(size, size, rawBgra);
            }
            swRaw.Stop();

            return (swWebp.Elapsed.TotalMilliseconds, swPng.Elapsed.TotalMilliseconds, swRaw.Elapsed.TotalMilliseconds);
        });

        _output.WriteLine($"Avalonia {iterations}x {size}x{size} decode benchmark:");
        _output.WriteLine($"  WebP ({webpBytes.Length} B): {timings.Item1:0.0} ms total ({timings.Item1 / iterations:0.00} ms/img)");
        _output.WriteLine($"  PNG  ({pngBytes.Length} B): {timings.Item2:0.0} ms total ({timings.Item2 / iterations:0.00} ms/img)");
        _output.WriteLine($"  Raw  ({rawBgra.Length} B): {timings.Item3:0.0} ms total ({timings.Item3 / iterations:0.00} ms/img)");

        Assert.True(webpBytes.Length < rawBgra.Length);
        Assert.True(timings.Item1 >= 0 && timings.Item2 >= 0 && timings.Item3 >= 0);
    }

    private static ThumbnailRequest MakeReq(string path, ThumbnailPriority priority)
    {
        var fi = new FileInfo(path);
        return new ThumbnailRequest(path, fi.Name, fi.Length, fi.LastWriteTimeUtc.Ticks, 128, priority, IsLocal: true);
    }
}
