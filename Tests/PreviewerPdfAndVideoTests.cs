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
using System.IO.Compression;
using System.Linq;
using System.Reactive.Disposables;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Settings;
using CrabCommander.DecoderWorker;
using CrabCommander.DecoderWorkerHost;
using CrabCommander.UI.Preview;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class PreviewerPdfAndVideoTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _sampleDir;

    public PreviewerPdfAndVideoTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _sampleDir = Path.Combine(AppContext.BaseDirectory, "SampleMedia");
    }

    private string SamplePath(string name) => Path.Combine(_sampleDir, name);

    [Fact]
    public async Task DecoderWorker_RendersPdfPagesTextRunsAndThumbnail()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);

        await using var session = new WorkerSession(new UnsandboxedProcessLauncher(), spec!);
        await session.WaitForReadyAsync();

        var pdfPath = SamplePath("sample_doc.pdf");
        var fileId = await session.OpenFileAsync(new LocalFileByteSource(pdfPath), "sample_doc.pdf");

        var inspect = await session.InspectAsync(fileId);
        Assert.Equal(PreviewContentKind.Pdf, inspect.Kind);
        Assert.Equal(2, inspect.PageCount);
        Assert.Equal(612, inspect.Width);
        Assert.Equal(792, inspect.Height);

        var page0 = await session.RenderPdfPageAsync(fileId, 0, 800, 1000, includeTextBoxes: true);
        Assert.Equal(0, page0.PageIndex);
        Assert.Equal(2, page0.PageCount);
        Assert.Equal(page0.Width * page0.Height * 4, page0.Bgra8888.Length);
        Assert.Contains(page0.TextRuns, r => r.Text.Contains("CrabCommander Public Domain PDF Sample"));
        Assert.All(page0.TextRuns, r =>
        {
            Assert.InRange(r.X, 0f, 1f);
            Assert.InRange(r.Y, 0f, 1f);
            Assert.True(r.W > 0f && r.H > 0f);
        });
        // Verify rendered page has dark ink pixels as well as white background.
        var pageBytes = page0.Bgra8888.Span;
        var hasDarkInk = false;
        for (var i = 0; i < pageBytes.Length; i += 4)
        {
            if (pageBytes[i] < 128 && pageBytes[i + 1] < 128 && pageBytes[i + 2] < 128)
            {
                hasDarkInk = true;
                break;
            }
        }
        Assert.True(hasDarkInk);

        var page1 = await session.RenderPdfPageAsync(fileId, 1, 800, 1000, includeTextBoxes: true);
        Assert.Equal(1, page1.PageIndex);
        Assert.Contains(page1.TextRuns, r => r.Text.Contains("Page Two: Selectable Text Sample"));

        var thumb = await session.GenerateThumbnailAsync(fileId, "sample_doc.pdf", new FileInfo(pdfPath).Length, 160, encodeWebp: true);
        Assert.True(thumb.Supported);
        Assert.True(thumb.IsWebp);
        var thumbBytes = thumb.ImageBytes.ToByteArray();
        Assert.Equal("RIFF", Encoding.ASCII.GetString(thumbBytes, 0, 4));
        Assert.Equal("WEBP", Encoding.ASCII.GetString(thumbBytes, 8, 4));

        await session.CloseFileAsync(fileId, disposeSource: true);
    }

    [Fact]
    public async Task DecoderWorker_ExtractsFfmpegVideoFramesContactSheetAndThumbnail()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);

        var ffmpegCodecLibPattern = OperatingSystem.IsWindows() ? "avcodec-63*.dll"
            : OperatingSystem.IsMacOS() ? "libavcodec.63*.dylib"
            : "libavcodec*.so.63*";
        var bundledFfmpeg = System.IO.Directory.GetFiles(spec!.WorkerDirectory, ffmpegCodecLibPattern, SearchOption.AllDirectories);
        Assert.NotEmpty(bundledFfmpeg);

        await using var session = new WorkerSession(new UnsandboxedProcessLauncher(), spec);
        await session.WaitForReadyAsync();

        var videoPath = SamplePath("sample_clip.mp4");
        var fileId = await session.OpenFileAsync(new LocalFileByteSource(videoPath), "sample_clip.mp4");

        var inspect = await session.InspectAsync(fileId);
        Assert.Equal(PreviewContentKind.Video, inspect.Kind);
        Assert.Equal(320, inspect.Width);
        Assert.Equal(240, inspect.Height);
        Assert.True(inspect.DurationMs >= 1500, $"Expected duration >= 1500ms, got {inspect.DurationMs}ms");
        Assert.Contains("264", inspect.EncodingOrCodec, StringComparison.OrdinalIgnoreCase);

        var frameStart = await session.ExtractVideoFrameAsync(fileId, 0, 320, 240, exact: false);
        Assert.True(frameStart.Width > 0 && frameStart.Height > 0);
        Assert.Equal(frameStart.Width * frameStart.Height * 4, frameStart.Bgra8888.Length);

        var frameMid = await session.ExtractVideoFrameAsync(fileId, 1000, 320, 240, exact: true);
        Assert.True(frameMid.ActualTimestampMs >= 900);
        Assert.False(frameStart.Bgra8888.Span.SequenceEqual(frameMid.Bgra8888.Span));

        var sheet = await session.ExtractVideoContactSheetAsync(fileId, frameCount: 4, thumbWidth: 160, thumbHeight: 120);
        Assert.Equal(4, sheet.Frames.Count);
        Assert.All(sheet.Frames, f =>
        {
            Assert.True(f.Width > 0 && f.Height > 0);
            Assert.Equal(f.Width * f.Height * 4, f.Bgra8888.Length);
        });

        var thumb = await session.GenerateThumbnailAsync(fileId, "sample_clip.mp4", new FileInfo(videoPath).Length, 160, encodeWebp: true);
        Assert.True(thumb.Supported);
        Assert.True(thumb.IsWebp);
        var thumbBytes = thumb.ImageBytes.ToByteArray();
        Assert.Equal("RIFF", Encoding.ASCII.GetString(thumbBytes, 0, 4));
        Assert.Equal("WEBP", Encoding.ASCII.GetString(thumbBytes, 8, 4));

        await session.CloseFileAsync(fileId, disposeSource: true);
    }

    [Fact]
    public async Task PreviewController_NavigatesPdfSelectsTextAndScrubsVideoWithOpenInPlayer()
    {
        var openedPaths = new List<string>();
        var opener = new RecordingOpener(p => openedPaths.Add(p));

        var pdfPath = SamplePath("sample_doc.pdf");
        var videoPath = SamplePath("sample_clip.mp4");

        var pdfVm = new FileViewModel(new FileOrDirectory
        {
            Name = "sample_doc.pdf",
            FullPath = pdfPath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(pdfPath).Length },
        });
        var videoVm = new FileViewModel(new FileOrDirectory
        {
            Name = "sample_clip.mp4",
            FullPath = videoPath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(videoPath).Length },
        });

        using var vm = new MainViewModel(
            new FakeFileProvider([]),
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: null,
            serverKey: ServerScopeKey.Local,
            shellFileOpener: opener,
            previewSandboxLauncher: new UnsandboxedProcessLauncher());

        // Preview PDF page 1 -> navigate to page 2 -> search -> overlay select
        vm.Left.CursorItem = pdfVm;
        vm.ViewFileCommand.Execute(null);
        for (var i = 0; i < 40 && !vm.Preview.ViewModel.IsPdfMode; i++)
        {
            await Task.Delay(50);
        }

        Assert.True(vm.Preview.ViewModel.IsPdfMode);
        Assert.Equal("Page 1 / 2", vm.Preview.ViewModel.PdfPageLabel);
        Assert.True(vm.Preview.ViewModel.NextPdfPageCommand.CanExecute(null));

        vm.Preview.ViewModel.NextPdfPageCommand.Execute(null);
        for (var i = 0; i < 40 && vm.Preview.ViewModel.PdfPageIndex != 1; i++)
        {
            await Task.Delay(50);
        }
        Assert.Equal("Page 2 / 2", vm.Preview.ViewModel.PdfPageLabel);

        vm.Preview.ViewModel.SearchQuery = "Selectable";
        Assert.True(vm.Preview.ViewModel.SearchMatchCount >= 1);

        var selected = _avalonia.OnUiThread(() =>
        {
            var overlay = new PdfTextSelectionOverlay
            {
                TextRuns = vm.Preview.ViewModel.PdfTextRuns,
            };
            return overlay.SelectRunsInNormalizedRect(0f, 0f, 1f, 1f);
        });
        Assert.Contains("Selectable Text Sample", selected);

        // Preview Video -> contact sheet populated -> scrub -> Open in Player
        await vm.Preview.LoadItemAsync(videoVm);
        for (var i = 0; i < 40 && !vm.Preview.ViewModel.IsVideoMode; i++)
        {
            await Task.Delay(50);
        }
        Assert.True(vm.Preview.ViewModel.IsVideoMode);
        Assert.True(vm.Preview.ViewModel.VideoDurationMs >= 1500);

        for (var i = 0; i < 120 && !vm.Preview.ViewModel.ContactSheetFrames.Any(f => f.IsLoaded); i++)
        {
            await Task.Delay(50);
        }
        Assert.Equal(PreviewViewModel.DefaultVideoContactSheetCount, vm.Preview.ViewModel.ContactSheetFrames.Count);
        Assert.Contains(vm.Preview.ViewModel.ContactSheetFrames, f => f.IsLoaded);

        await vm.Preview.ScrubVideoAsync(1000);
        Assert.True(vm.Preview.ViewModel.VideoPositionMs >= 0);

        vm.Preview.ViewModel.OpenExternallyCommand.Execute(null);
        Assert.Single(openedPaths);
        Assert.Equal(videoPath, openedPaths[0]);
    }

    [Fact]
    public async Task DecoderWorker_PdfiumRendersFlateCompressedVectorPdfAndRejectsCorruptPdf()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);

        // Verify native PDFium binary is present in the worker runtimes directory for sandboxed launches.
        var pdfiumFile = OperatingSystem.IsWindows() ? "pdfium.dll"
            : OperatingSystem.IsMacOS() ? "libpdfium.dylib"
            : "libpdfium.so";
        var nativeHits = System.IO.Directory.GetFiles(spec!.WorkerDirectory, pdfiumFile, SearchOption.AllDirectories);
        Assert.NotEmpty(nativeHits);

        var tempDir = Path.Combine(Path.GetTempPath(), $"CrabPdfiumTest.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            var flatePdfPath = Path.Combine(tempDir, "flate_vector.pdf");
            await File.WriteAllBytesAsync(flatePdfPath, BuildFlateCompressedVectorPdfBytes());

            var corruptPdfPath = Path.Combine(tempDir, "corrupt.pdf");
            await File.WriteAllTextAsync(corruptPdfPath, "not a pdf at all");

            await using var session = new WorkerSession(new UnsandboxedProcessLauncher(), spec);
            await session.WaitForReadyAsync();

            var flateFileId = await session.OpenFileAsync(new LocalFileByteSource(flatePdfPath), "flate_vector.pdf");
            var inspect = await session.InspectAsync(flateFileId);
            Assert.Equal(PreviewContentKind.Pdf, inspect.Kind);
            Assert.Equal(1, inspect.PageCount);

            var page0 = await session.RenderPdfPageAsync(flateFileId, 0, 400, 800, includeTextBoxes: true);
            Assert.Equal(page0.Width * page0.Height * 4, page0.Bgra8888.Length);
            Assert.Contains(page0.TextRuns, r => r.Text.Contains("FlateDecode Vector PDF"));

            // Verify PDFium actually decoded the FlateDecode vector stream and painted the blue rectangle (BGRA: B>200, G<50, R<50).
            var pixels = page0.Bgra8888.Span;
            var hasBlueVectorPixel = false;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i] > 200 && pixels[i + 1] < 50 && pixels[i + 2] < 50)
                {
                    hasBlueVectorPixel = true;
                    break;
                }
            }
            Assert.True(hasBlueVectorPixel);

            // Corrupt PDF fails cleanly without crashing the worker process.
            var corruptFileId = await session.OpenFileAsync(new LocalFileByteSource(corruptPdfPath), "corrupt.pdf");
            await Assert.ThrowsAnyAsync<Exception>(() => session.InspectAsync(corruptFileId));
            await session.CloseFileAsync(corruptFileId, disposeSource: true);

            // Worker remains healthy after rejecting the corrupt PDF.
            var inspectAfter = await session.InspectAsync(flateFileId);
            Assert.Equal(1, inspectAfter.PageCount);
            await session.CloseFileAsync(flateFileId, disposeSource: true);
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildFlateCompressedVectorPdfBytes()
    {
        const string contentOps = "0 0 1 rg\n72 600 200 100 re\nf\n0 0 0 rg\nBT\n/F1 18 Tf\n72 520 Td\n(FlateDecode Vector PDF) Tj\nET\n";
        byte[] compressedOps;
        using (var compressedMs = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressedMs, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(Encoding.ASCII.GetBytes(contentOps));
            }
            compressedOps = compressedMs.ToArray();
        }

        using var ms = new MemoryStream();
        void WriteAscii(string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            ms.Write(bytes, 0, bytes.Length);
        }

        WriteAscii("%PDF-1.4\n");
        var offsets = new long[6];

        offsets[1] = ms.Position;
        WriteAscii("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        offsets[2] = ms.Position;
        WriteAscii("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");

        offsets[3] = ms.Position;
        WriteAscii("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 800] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>\nendobj\n");

        offsets[4] = ms.Position;
        WriteAscii("4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

        offsets[5] = ms.Position;
        WriteAscii($"5 0 obj\n<< /Length {compressedOps.Length} /Filter /FlateDecode >>\nstream\n");
        ms.Write(compressedOps, 0, compressedOps.Length);
        WriteAscii("\nendstream\nendobj\n");

        var xrefOffset = ms.Position;
        WriteAscii("xref\n0 6\n0000000000 65535 f \n");
        for (var id = 1; id <= 5; id++)
        {
            WriteAscii($"{offsets[id]:0000000000} 00000 n \n");
        }
        WriteAscii($"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return ms.ToArray();
    }

    [Fact]
    public void VideoDecoder_PrefersBundledFfmpegDirectoryOverSystemFallback()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"CrabFfmpegResolve.{Guid.NewGuid():N}");
        var fakeBaseDir = Path.Combine(tempRoot, "worker");
        var bundledDir = Path.Combine(fakeBaseDir, "ffmpeg");
        var envOverrideDir = Path.Combine(tempRoot, "override");
        System.IO.Directory.CreateDirectory(bundledDir);
        System.IO.Directory.CreateDirectory(envOverrideDir);

        static string LibName(string name, int abi)
        {
            if (OperatingSystem.IsWindows()) return $"{name}-{abi}.dll";
            if (OperatingSystem.IsMacOS()) return $"lib{name}.{abi}.dylib";
            return $"lib{name}.so.{abi}";
        }

        try
        {
            // No bundled libs + fallback disabled => null.
            Assert.Null(VideoDecoder.ResolveLibraryDirectory(
                fakeBaseDir,
                envOverride: null,
                allowSystemFallback: false,
                nativeDllSearchDirectories: string.Empty));

            // Create sentinel bundled FFmpeg 9.x files in WorkerDirectory/ffmpeg/.
            foreach (var dir in new[] { bundledDir, envOverrideDir })
            {
                File.WriteAllBytes(Path.Combine(dir, LibName("avutil", 61)), []);
                File.WriteAllBytes(Path.Combine(dir, LibName("avcodec", 63)), []);
                File.WriteAllBytes(Path.Combine(dir, LibName("avformat", 63)), []);
                File.WriteAllBytes(Path.Combine(dir, LibName("swscale", 10)), []);
            }

            // Bundled WorkerDirectory/ffmpeg wins over system fallback even when allowSystemFallback=true.
            var pickedBundled = VideoDecoder.ResolveLibraryDirectory(
                fakeBaseDir,
                envOverride: null,
                allowSystemFallback: true,
                nativeDllSearchDirectories: string.Empty);
            Assert.Equal(bundledDir, pickedBundled);

            // Explicit CRABCOMMANDER_FFMPEG_DIR override wins over bundled.
            var pickedOverride = VideoDecoder.ResolveLibraryDirectory(
                fakeBaseDir,
                envOverride: envOverrideDir,
                allowSystemFallback: true,
                nativeDllSearchDirectories: string.Empty);
            Assert.Equal(envOverrideDir, pickedOverride);
        }
        finally
        {
            try { System.IO.Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DecoderWorker_RejectsCorruptVideoCleanlyAndStaysHealthy()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);

        var tempDir = Path.Combine(Path.GetTempPath(), $"CrabCorruptVideoTest.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            var corruptMp4 = Path.Combine(tempDir, "corrupt.mp4");
            await File.WriteAllTextAsync(corruptMp4, "not a valid mp4 stream");

            await using var session = new WorkerSession(new UnsandboxedProcessLauncher(), spec!);
            await session.WaitForReadyAsync();

            var corruptId = await session.OpenFileAsync(new LocalFileByteSource(corruptMp4), "corrupt.mp4");
            var corruptInspect = await session.InspectAsync(corruptId);
            Assert.Equal(PreviewContentKind.Video, corruptInspect.Kind);
            Assert.Equal(0, corruptInspect.Width);
            await Assert.ThrowsAnyAsync<Exception>(() => session.ExtractVideoFrameAsync(corruptId, 0, 320, 240, exact: false));
            await session.CloseFileAsync(corruptId, disposeSource: true);

            // Worker remains healthy after corrupt video rejection.
            var validPath = SamplePath("sample_clip.mp4");
            var validId = await session.OpenFileAsync(new LocalFileByteSource(validPath), "sample_clip.mp4");
            var validInspect = await session.InspectAsync(validId);
            Assert.Equal(320, validInspect.Width);
            Assert.Equal(240, validInspect.Height);
            await session.CloseFileAsync(validId, disposeSource: true);
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MockServer_ExposesAllChallengingSampleMediaFiles()
    {
        var provider = new InMemoryFileProvider();
        var samples = (await provider.GetFiles("/Samples")).ToList();

        var expected = new[]
        {
            "pdf_rotated_cropbox.pdf",
            "pdf_objstm_images_alpha.pdf",
            "pdf_unicode_embedded_font.pdf",
            "pdf_vector_dark_slide.pdf",
            "pdf_encrypted.pdf",
            "video_moov_end_bframes.mp4",
            "video_vp9_odd_dims.mkv",
            "video_hevc_10bit_rotated.mp4",
            "video_av1_short.webm",
            "video_black_intro.mp4",
        };

        foreach (var fileName in expected)
        {
            var item = Assert.Single(samples, f => f.Name == fileName);
            Assert.NotNull(item.File);
            Assert.True(item.File.SizeBytes > 512, $"{fileName} should be non-trivial ({item.File.SizeBytes} B)");
        }

        var pdfHead = await provider.ReadFileRange("/Samples/pdf_rotated_cropbox.pdf", 0, 16);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdfHead.Data));

        var mkvHead = await provider.ReadFileRange("/Samples/video_vp9_odd_dims.mkv", 0, 16);
        Assert.Equal([0x1A, 0x45, 0xDF, 0xA3], mkvHead.Data.Take(4).ToArray());
    }

    [Fact]
    public async Task DecoderWorker_HandlesChallengingPdfs_RotatedObjStmUnicodeDarkAndEncrypted()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);

        await using var session = new WorkerSession(new UnsandboxedProcessLauncher(), spec!);
        await session.WaitForReadyAsync();

        static void AssertValidWebpThumbnail(GenerateThumbnailReply thumb)
        {
            Assert.True(thumb.Supported);
            Assert.True(thumb.IsWebp);
            var bytes = thumb.ImageBytes.ToByteArray();
            Assert.True(bytes.Length > 12);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WEBP", Encoding.ASCII.GetString(bytes, 8, 4));
        }

        static void AssertNormalizedRuns(IEnumerable<PdfCharRun> runs)
        {
            Assert.All(runs, r =>
            {
                Assert.InRange(r.X, 0f, 1f);
                Assert.InRange(r.Y, 0f, 1f);
                Assert.True(r.W > 0f && r.X + r.W <= 1.001f);
                Assert.True(r.H > 0f && r.Y + r.H <= 1.001f);
            });
        }

        // 1. Rotated CropBox + mixed portrait/landscape page sizes
        var rotatedPath = SamplePath("pdf_rotated_cropbox.pdf");
        var rotatedId = await session.OpenFileAsync(new LocalFileByteSource(rotatedPath), "pdf_rotated_cropbox.pdf");
        var rotatedInspect = await session.InspectAsync(rotatedId);
        Assert.Equal(2, rotatedInspect.PageCount);
        Assert.True(rotatedInspect.Width > rotatedInspect.Height, $"Expected landscape rotated page 1, got {rotatedInspect.Width}x{rotatedInspect.Height}");

        var rotP0 = await session.RenderPdfPageAsync(rotatedId, 0, 800, 800, includeTextBoxes: true);
        Assert.True(rotP0.Width > rotP0.Height);
        Assert.Contains(rotP0.TextRuns, r => r.Text.Contains("Rotated CropBox Page One"));
        AssertNormalizedRuns(rotP0.TextRuns);

        var rotP1 = await session.RenderPdfPageAsync(rotatedId, 1, 800, 800, includeTextBoxes: true);
        Assert.True(rotP1.Height > rotP1.Width, $"Expected portrait page 2, got {rotP1.Width}x{rotP1.Height}");
        Assert.Contains(rotP1.TextRuns, r => r.Text.Contains("Mixed Size Portrait Page Two"));

        var rotThumb = await session.GenerateThumbnailAsync(rotatedId, "pdf_rotated_cropbox.pdf", new FileInfo(rotatedPath).Length, 160, encodeWebp: true);
        AssertValidWebpThumbnail(rotThumb);
        Assert.True(rotThumb.Width > rotThumb.Height);
        await session.CloseFileAsync(rotatedId, disposeSource: true);

        // 2. PDF 1.5 compressed ObjStm/XRef streams + embedded JPEG & alpha SMask
        var objStmPath = SamplePath("pdf_objstm_images_alpha.pdf");
        var objStmId = await session.OpenFileAsync(new LocalFileByteSource(objStmPath), "pdf_objstm_images_alpha.pdf");
        var objStmInspect = await session.InspectAsync(objStmId);
        Assert.Equal(1, objStmInspect.PageCount);

        var objStmPage = await session.RenderPdfPageAsync(objStmId, 0, 640, 480, includeTextBoxes: true);
        Assert.Contains(objStmPage.TextRuns, r => r.Text.Contains("ObjStm"));
        var objPixels = objStmPage.Bgra8888.Span;
        var hasColoredPixel = false;
        for (var i = 0; i < objPixels.Length; i += 4)
        {
            if (Math.Abs(objPixels[i] - objPixels[i + 2]) > 30)
            {
                hasColoredPixel = true;
                break;
            }
        }
        Assert.True(hasColoredPixel);
        AssertValidWebpThumbnail(await session.GenerateThumbnailAsync(objStmId, "pdf_objstm_images_alpha.pdf", new FileInfo(objStmPath).Length, 160, encodeWebp: true));
        await session.CloseFileAsync(objStmId, disposeSource: true);

        // 3. Embedded subsetted TrueType font with ToUnicode CMap & multi-column Unicode text
        var unicodePath = SamplePath("pdf_unicode_embedded_font.pdf");
        var unicodeId = await session.OpenFileAsync(new LocalFileByteSource(unicodePath), "pdf_unicode_embedded_font.pdf");
        var unicodePage = await session.RenderPdfPageAsync(unicodeId, 0, 800, 600, includeTextBoxes: true);
        Assert.Contains(unicodePage.TextRuns, r => r.Text.Contains("Café"));
        Assert.Contains(unicodePage.TextRuns, r => r.Text.Contains("résumé"));
        AssertNormalizedRuns(unicodePage.TextRuns);
        AssertValidWebpThumbnail(await session.GenerateThumbnailAsync(unicodeId, "pdf_unicode_embedded_font.pdf", new FileInfo(unicodePath).Length, 160, encodeWebp: true));
        await session.CloseFileAsync(unicodeId, disposeSource: true);

        // 4. Dark navy slide with overlapping translucent vectors, curves, hairline grid, and light title
        var darkPath = SamplePath("pdf_vector_dark_slide.pdf");
        var darkId = await session.OpenFileAsync(new LocalFileByteSource(darkPath), "pdf_vector_dark_slide.pdf");
        var darkInspect = await session.InspectAsync(darkId);
        Assert.True(darkInspect.Width > darkInspect.Height);
        var darkPage = await session.RenderPdfPageAsync(darkId, 0, 640, 360, includeTextBoxes: true);
        Assert.Contains(darkPage.TextRuns, r => r.Text.Contains("Dark Slide Vector Stress Test"));
        var darkPixels = darkPage.Bgra8888.Span;
        bool hasDarkBg = false, hasBrightAccent = false;
        for (var i = 0; i < darkPixels.Length; i += 4)
        {
            if (darkPixels[i] < 60 && darkPixels[i + 1] < 50 && darkPixels[i + 2] < 40)
            {
                hasDarkBg = true;
            }
            if (darkPixels[i] > 200 || darkPixels[i + 1] > 200 || darkPixels[i + 2] > 200)
            {
                hasBrightAccent = true;
            }
            if (hasDarkBg && hasBrightAccent)
            {
                break;
            }
        }
        Assert.True(hasDarkBg && hasBrightAccent);
        AssertValidWebpThumbnail(await session.GenerateThumbnailAsync(darkId, "pdf_vector_dark_slide.pdf", new FileInfo(darkPath).Length, 160, encodeWebp: true));
        await session.CloseFileAsync(darkId, disposeSource: true);

        // 5. Password-protected encrypted PDF fails cleanly and worker remains healthy
        var encPath = SamplePath("pdf_encrypted.pdf");
        var encId = await session.OpenFileAsync(new LocalFileByteSource(encPath), "pdf_encrypted.pdf");
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => session.InspectAsync(encId));
        Assert.Contains("password", ex.Message, StringComparison.OrdinalIgnoreCase);
        var encThumb = await session.GenerateThumbnailAsync(encId, "pdf_encrypted.pdf", new FileInfo(encPath).Length, 160, encodeWebp: true);
        Assert.False(encThumb.Supported);
        await session.CloseFileAsync(encId, disposeSource: true);

        var okId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_doc.pdf")), "sample_doc.pdf");
        var okInspect = await session.InspectAsync(okId);
        Assert.Equal(2, okInspect.PageCount);
        await session.CloseFileAsync(okId, disposeSource: true);
    }

    [Fact]
    public async Task DecoderWorker_HandlesChallengingVideos_MoovEndVp9Hevc10BitAv1ShortAndBlackIntro()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);

        await using var session = new WorkerSession(new UnsandboxedProcessLauncher(), spec!);
        await session.WaitForReadyAsync();

        static void AssertValidWebpThumbnail(GenerateThumbnailReply thumb)
        {
            Assert.True(thumb.Supported);
            Assert.True(thumb.IsWebp);
            var bytes = thumb.ImageBytes.ToByteArray();
            Assert.True(bytes.Length > 12);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WEBP", Encoding.ASCII.GetString(bytes, 8, 4));
        }

        static double MeanLuma(ReadOnlySpan<byte> bgra)
        {
            long sum = 0;
            var pixels = bgra.Length / 4;
            for (var i = 0; i < bgra.Length; i += 4)
            {
                sum += (bgra[i] + bgra[i + 1] + bgra[i + 2]) / 3;
            }
            return pixels > 0 ? (double)sum / pixels : 0.0;
        }

        // 1. moov atom at EOF + H.264 B-frames + distinct scenes across 4 seconds
        var moovPath = SamplePath("video_moov_end_bframes.mp4");
        var moovId = await session.OpenFileAsync(new LocalFileByteSource(moovPath), "video_moov_end_bframes.mp4");
        var moovInspect = await session.InspectAsync(moovId);
        Assert.Equal(320, moovInspect.Width);
        Assert.Equal(240, moovInspect.Height);
        Assert.True(moovInspect.DurationMs >= 3500);
        Assert.Contains("264", moovInspect.EncodingOrCodec, StringComparison.OrdinalIgnoreCase);

        var f0 = await session.ExtractVideoFrameAsync(moovId, 100, 320, 240, exact: true);
        var f1 = await session.ExtractVideoFrameAsync(moovId, 1500, 320, 240, exact: true);
        var f2 = await session.ExtractVideoFrameAsync(moovId, 3500, 320, 240, exact: true);
        Assert.False(f0.Bgra8888.Span.SequenceEqual(f1.Bgra8888.Span));
        Assert.False(f1.Bgra8888.Span.SequenceEqual(f2.Bgra8888.Span));
        var moovSheet = await session.ExtractVideoContactSheetAsync(moovId, 4, 160, 120);
        Assert.Equal(4, moovSheet.Frames.Count);
        AssertValidWebpThumbnail(await session.GenerateThumbnailAsync(moovId, "video_moov_end_bframes.mp4", new FileInfo(moovPath).Length, 160, encodeWebp: true));
        await session.CloseFileAsync(moovId, disposeSource: true);

        // 2. VP9 in MKV with non-16-aligned width (426x240) and container duration
        var vp9Path = SamplePath("video_vp9_odd_dims.mkv");
        var vp9Id = await session.OpenFileAsync(new LocalFileByteSource(vp9Path), "video_vp9_odd_dims.mkv");
        var vp9Inspect = await session.InspectAsync(vp9Id);
        Assert.Equal(426, vp9Inspect.Width);
        Assert.Equal(240, vp9Inspect.Height);
        Assert.True(vp9Inspect.DurationMs >= 2500, $"Expected container duration >= 2500ms, got {vp9Inspect.DurationMs}ms");
        Assert.Contains("VP9", vp9Inspect.EncodingOrCodec, StringComparison.OrdinalIgnoreCase);
        var vp9Frame = await session.ExtractVideoFrameAsync(vp9Id, 1000, 426, 240, exact: false);
        Assert.Equal(426, vp9Frame.Width);
        Assert.Equal(240, vp9Frame.Height);
        AssertValidWebpThumbnail(await session.GenerateThumbnailAsync(vp9Id, "video_vp9_odd_dims.mkv", new FileInfo(vp9Path).Length, 160, encodeWebp: true));
        await session.CloseFileAsync(vp9Id, disposeSource: true);

        // 3. 10-bit HEVC (yuv420p10le) with display-matrix rotation metadata
        var hevcPath = SamplePath("video_hevc_10bit_rotated.mp4");
        var hevcId = await session.OpenFileAsync(new LocalFileByteSource(hevcPath), "video_hevc_10bit_rotated.mp4");
        var hevcInspect = await session.InspectAsync(hevcId);
        Assert.Equal(320, hevcInspect.Width);
        Assert.Equal(240, hevcInspect.Height);
        Assert.True(hevcInspect.DurationMs >= 2000);
        Assert.True(
            hevcInspect.EncodingOrCodec.Contains("HEVC", StringComparison.OrdinalIgnoreCase) ||
            hevcInspect.EncodingOrCodec.Contains("265", StringComparison.OrdinalIgnoreCase));
        var hevcFrame = await session.ExtractVideoFrameAsync(hevcId, 500, 320, 320, exact: false);
        Assert.True(hevcFrame.Width > hevcFrame.Height, $"Expected upright rotated frame (W>H), got {hevcFrame.Width}x{hevcFrame.Height}");
        Assert.Equal(hevcFrame.Width * hevcFrame.Height * 4, hevcFrame.Bgra8888.Length);
        var hevcThumb = await session.GenerateThumbnailAsync(hevcId, "video_hevc_10bit_rotated.mp4", new FileInfo(hevcPath).Length, 160, encodeWebp: true);
        AssertValidWebpThumbnail(hevcThumb);
        Assert.True(hevcThumb.Width > hevcThumb.Height);
        await session.CloseFileAsync(hevcId, disposeSource: true);

        // 4. Short 0.4s AV1 WebM (< 500ms thumbnail threshold)
        var av1Path = SamplePath("video_av1_short.webm");
        var av1Id = await session.OpenFileAsync(new LocalFileByteSource(av1Path), "video_av1_short.webm");
        var av1Inspect = await session.InspectAsync(av1Id);
        Assert.InRange(av1Inspect.DurationMs, 200, 1000);
        Assert.Contains("AV1", av1Inspect.EncodingOrCodec, StringComparison.OrdinalIgnoreCase);
        var av1Frame = await session.ExtractVideoFrameAsync(av1Id, 0, 320, 180, exact: false);
        Assert.True(av1Frame.Width > 0 && av1Frame.Height > 0);
        var av1Sheet = await session.ExtractVideoContactSheetAsync(av1Id, 4, 160, 90);
        Assert.NotEmpty(av1Sheet.Frames);
        AssertValidWebpThumbnail(await session.GenerateThumbnailAsync(av1Id, "video_av1_short.webm", new FileInfo(av1Path).Length, 160, encodeWebp: true));
        await session.CloseFileAsync(av1Id, disposeSource: true);

        // 5. Black intro (0-600ms) followed by colorful content (600ms-3000ms)
        var blackPath = SamplePath("video_black_intro.mp4");
        var blackId = await session.OpenFileAsync(new LocalFileByteSource(blackPath), "video_black_intro.mp4");
        var blackInspect = await session.InspectAsync(blackId);
        Assert.True(blackInspect.DurationMs >= 2500);
        var blackStart = await session.ExtractVideoFrameAsync(blackId, 0, 320, 240, exact: true);
        var blackMid = await session.ExtractVideoFrameAsync(blackId, 1500, 320, 240, exact: true);
        Assert.True(MeanLuma(blackStart.Bgra8888.Span) < 25.0, "Start frame should be black");
        Assert.True(MeanLuma(blackMid.Bgra8888.Span) > 45.0, "Mid frame should be bright test pattern");
        var blackThumb = await session.GenerateThumbnailAsync(blackId, "video_black_intro.mp4", new FileInfo(blackPath).Length, 160, encodeWebp: true);
        AssertValidWebpThumbnail(blackThumb);
        using (var decodedThumb = SkiaSharp.SKBitmap.Decode(blackThumb.ImageBytes.ToByteArray()))
        {
            Assert.NotNull(decodedThumb);
            var thumbBytes = decodedThumb!.GetPixelSpan();
            Assert.True(MeanLuma(thumbBytes) > 35.0, "Thumbnailer should skip the black intro and pick a non-black frame");
        }
        await session.CloseFileAsync(blackId, disposeSource: true);
    }

    [Fact]
    public async Task PreviewController_EncryptedPdfDoesNotPoisonSandboxAndToolbarFlagsMatchMode()
    {
        var encPath = SamplePath("pdf_encrypted.pdf");
        var docPath = SamplePath("sample_doc.pdf");
        var vidPath = SamplePath("sample_clip.mp4");

        var encVm = new FileViewModel(new FileOrDirectory
        {
            Name = "pdf_encrypted.pdf",
            FullPath = encPath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(encPath).Length },
        });
        var docVm = new FileViewModel(new FileOrDirectory
        {
            Name = "sample_doc.pdf",
            FullPath = docPath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(docPath).Length },
        });
        var vidVm = new FileViewModel(new FileOrDirectory
        {
            Name = "sample_clip.mp4",
            FullPath = vidPath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(vidPath).Length },
        });

        using var vm = new MainViewModel(
            new FakeFileProvider([]),
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: null,
            serverKey: ServerScopeKey.Local,
            shellFileOpener: new RecordingOpener(_ => { }),
            previewSandboxLauncher: new FakeSandboxedLauncher());

        // Corrupt/encrypted PDF failure after worker launch must NOT offer unsandboxed opt-in.
        await vm.Preview.LoadItemAsync(encVm);
        Assert.True(vm.Preview.ViewModel.HasError);
        Assert.False(vm.Preview.ViewModel.CanEnableUnsandboxedOptIn);

        // Local PDF shows "Open", not "Open in Player".
        await vm.Preview.LoadItemAsync(docVm);
        Assert.True(vm.Preview.ViewModel.IsPdfMode);
        Assert.True(vm.Preview.ViewModel.CanOpenNonVideoExternally);
        Assert.False(vm.Preview.ViewModel.CanOpenVideoExternally);

        // Local video shows "Open in Player", not "Open".
        await vm.Preview.LoadItemAsync(vidVm);
        Assert.True(vm.Preview.ViewModel.IsVideoMode);
        Assert.True(vm.Preview.ViewModel.CanOpenVideoExternally);
        Assert.False(vm.Preview.ViewModel.CanOpenNonVideoExternally);
        Assert.True(vm.Preview.ViewModel.HasVideoDuration);
    }

    [Fact]
    public void PreviewViewModel_ActivePdfMatchRunIndex_StepsThroughMatches()
    {
        using var vm = new PreviewViewModel(() => { }, () => { }, () => { }, () => { }, () => { });
        vm.SetPdfPage(new RenderPdfPageReply
        {
            PageIndex = 0,
            PageCount = 1,
            Width = 100,
            Height = 100,
            Bgra8888 = Google.Protobuf.ByteString.CopyFrom(new byte[100 * 100 * 4]),
            TextRuns =
            {
                new PdfCharRun { Text = "alpha header", X = 0.1f, Y = 0.1f, W = 0.2f, H = 0.05f },
                new PdfCharRun { Text = "target first", X = 0.1f, Y = 0.2f, W = 0.2f, H = 0.05f },
                new PdfCharRun { Text = "target second", X = 0.1f, Y = 0.3f, W = 0.2f, H = 0.05f },
            },
        });

        Assert.Equal(-1, vm.ActivePdfMatchRunIndex);
        vm.SearchQuery = "target";
        Assert.Equal(2, vm.SearchMatchCount);
        Assert.Equal(1, vm.ActivePdfMatchRunIndex);

        vm.FindNextCommand.Execute(null);
        Assert.Equal(2, vm.ActivePdfMatchRunIndex);

        vm.FindNextCommand.Execute(null);
        Assert.Equal(1, vm.ActivePdfMatchRunIndex);
    }

    [Fact]
    public void VideoDecoder_FindLibraryPathInDirectory_MatchesStandardAndHashedNames()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"CrabFfmpegFind.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            var winHashed = Path.Combine(tempDir, "avcodec-63-2756d4fffb772585dcdece87427716a4.dll");
            var macHashed = Path.Combine(tempDir, "libavcodec.63.1.102.dylib");
            var linuxHashed = Path.Combine(tempDir, "libavcodec-d61378e8.so.63.1.102");
            var unrelatedLinuxAbi = Path.Combine(tempDir, "libavutil-8f0ab4ee.so.63.0.0");
            File.WriteAllBytes(winHashed, []);
            File.WriteAllBytes(macHashed, []);
            File.WriteAllBytes(linuxHashed, []);
            File.WriteAllBytes(unrelatedLinuxAbi, []);

            Assert.Equal(winHashed, VideoDecoder.FindLibraryPathInDirectory(tempDir, "avcodec", 63, OSPlatform.Windows));
            Assert.Equal(macHashed, VideoDecoder.FindLibraryPathInDirectory(tempDir, "avcodec", 63, OSPlatform.OSX));
            Assert.Equal(linuxHashed, VideoDecoder.FindLibraryPathInDirectory(tempDir, "avcodec", 63, OSPlatform.Linux));
            // ABI 6 must not match .so.63.1.102
            Assert.Null(VideoDecoder.FindLibraryPathInDirectory(tempDir, "avcodec", 6, OSPlatform.Linux));

            // Standard unhashed sonames win over hashed variants when both exist.
            var winStd = Path.Combine(tempDir, "avcodec-63.dll");
            var macStd = Path.Combine(tempDir, "libavcodec.63.dylib");
            var linuxStd = Path.Combine(tempDir, "libavcodec.so.63");
            File.WriteAllBytes(winStd, []);
            File.WriteAllBytes(macStd, []);
            File.WriteAllBytes(linuxStd, []);

            Assert.Equal(winStd, VideoDecoder.FindLibraryPathInDirectory(tempDir, "avcodec", 63, OSPlatform.Windows));
            Assert.Equal(macStd, VideoDecoder.FindLibraryPathInDirectory(tempDir, "avcodec", 63, OSPlatform.OSX));
            Assert.Equal(linuxStd, VideoDecoder.FindLibraryPathInDirectory(tempDir, "avcodec", 63, OSPlatform.Linux));
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DecoderWorker_DecodesMkvWithZlibCompressedTrack()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);

        var tempDir = Path.Combine(Path.GetTempPath(), $"CrabMkvZlibTest.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        try
        {
            var sourceBytes = await File.ReadAllBytesAsync(SamplePath("video_vp9_odd_dims.mkv"));
            var mkvWithZlibTrack = BuildMkvWithZlibCompressedSubtitleTrack(sourceBytes);
            var mkvPath = Path.Combine(tempDir, "zlib_subtitle_track.mkv");
            await File.WriteAllBytesAsync(mkvPath, mkvWithZlibTrack);

            var logStartPos = File.Exists(LoggerFactory.LogFilePath) ? new FileInfo(LoggerFactory.LogFilePath).Length : 0L;

            await using (var session = new WorkerSession(new UnsandboxedProcessLauncher(), spec!))
            {
                await session.WaitForReadyAsync();

                var fileId = await session.OpenFileAsync(new LocalFileByteSource(mkvPath), "zlib_subtitle_track.mkv");

                var inspect = await session.InspectAsync(fileId);
                Assert.Equal(PreviewContentKind.Video, inspect.Kind);
                Assert.Equal(426, inspect.Width);
                Assert.Equal(240, inspect.Height);

                var frame = await session.ExtractVideoFrameAsync(fileId, 1000, 426, 240, exact: false);
                Assert.Equal(426, frame.Width);
                Assert.Equal(240, frame.Height);
                Assert.Equal(frame.Width * frame.Height * 4, frame.Bgra8888.Length);

                var thumb = await session.GenerateThumbnailAsync(fileId, "zlib_subtitle_track.mkv", mkvWithZlibTrack.LongLength, 160, encodeWebp: true);
                Assert.True(thumb.Supported);
                Assert.True(thumb.IsWebp);
                var thumbBytes = thumb.ImageBytes.ToByteArray();
                Assert.Equal("RIFF", Encoding.ASCII.GetString(thumbBytes, 0, 4));
                Assert.Equal("WEBP", Encoding.ASCII.GetString(thumbBytes, 8, 4));

                await session.CloseFileAsync(fileId, disposeSource: true);
            }

            if (File.Exists(LoggerFactory.LogFilePath))
            {
                using var fs = new FileStream(LoggerFactory.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.Seek(Math.Min(logStartPos, fs.Length), SeekOrigin.Begin);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                var newLog = await reader.ReadToEndAsync();
                Assert.DoesNotContain("Unsupported encoding type", newLog, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildMkvWithZlibCompressedSubtitleTrack(byte[] source)
    {
        static int ReadEbmlElementIdLength(byte first)
        {
            for (var n = 1; n <= 4; n++)
            {
                if ((first & (1 << (8 - n))) != 0)
                {
                    return n;
                }
            }
            throw new InvalidDataException("Invalid EBML element ID.");
        }

        static (long Value, int Length) ReadEbmlVint(byte[] data, int offset)
        {
            var first = data[offset];
            for (var n = 1; n <= 8; n++)
            {
                var marker = 1 << (8 - n);
                if ((first & marker) != 0)
                {
                    long value = first & (marker - 1);
                    for (var i = 1; i < n; i++)
                    {
                        value = (value << 8) | data[offset + i];
                    }
                    return (value, n);
                }
            }
            throw new InvalidDataException("Invalid EBML VINT.");
        }

        static byte[] EncodeVint8(long value)
        {
            var encoded = 0x0100_0000_0000_0000UL | (ulong)value;
            var buf = new byte[8];
            for (var i = 7; i >= 0; i--)
            {
                buf[i] = (byte)(encoded & 0xFF);
                encoded >>= 8;
            }
            return buf;
        }

        static byte[] EncodeVint4(long value)
        {
            var encoded = 0x1000_0000U | (uint)value;
            return
            [
                (byte)((encoded >> 24) & 0xFF),
                (byte)((encoded >> 16) & 0xFF),
                (byte)((encoded >> 8) & 0xFF),
                (byte)(encoded & 0xFF),
            ];
        }

        static byte[] WrapElement(byte[] id, byte[] payload)
        {
            var sizeBytes = payload.Length < 127
                ? new[] { (byte)(0x80 | payload.Length) }
                : EncodeVint4(payload.Length);
            var outBuf = new byte[id.Length + sizeBytes.Length + payload.Length];
            Buffer.BlockCopy(id, 0, outBuf, 0, id.Length);
            Buffer.BlockCopy(sizeBytes, 0, outBuf, id.Length, sizeBytes.Length);
            Buffer.BlockCopy(payload, 0, outBuf, id.Length + sizeBytes.Length, payload.Length);
            return outBuf;
        }

        static byte[] Concat(params byte[][] parts)
        {
            var total = 0;
            foreach (var p in parts) total += p.Length;
            var buf = new byte[total];
            var pos = 0;
            foreach (var p in parts)
            {
                Buffer.BlockCopy(p, 0, buf, pos, p.Length);
                pos += p.Length;
            }
            return buf;
        }

        byte[] compressedCodecPrivate;
        using (var zlibOut = new MemoryStream())
        {
            using (var zs = new ZLibStream(zlibOut, CompressionLevel.Optimal, leaveOpen: true))
            {
                var header = Encoding.UTF8.GetBytes("[Script Info]\nScriptType: v4.00+\n[Events]\n");
                zs.Write(header, 0, header.Length);
            }
            compressedCodecPrivate = zlibOut.ToArray();
        }

        // Subtitle TrackEntry with ContentEncodingType=0 (compression),
        // ContentEncodingScope=3 (frames + CodecPrivate), and ContentCompAlgo=0 (zlib).
        var contentCompression = WrapElement([0x50, 0x34], WrapElement([0x42, 0x54], [0x00]));
        var contentEncoding = WrapElement(
            [0x62, 0x40],
            Concat(
                WrapElement([0x50, 0x32], [0x03]),
                WrapElement([0x50, 0x33], [0x00]),
                contentCompression));
        var contentEncodings = WrapElement([0x6D, 0x80], contentEncoding);
        var extraTrackEntry = WrapElement(
            [0xAE],
            Concat(
                WrapElement([0xD7], [99]),
                WrapElement([0x73, 0xC5], [99]),
                WrapElement([0x83], [17]),
                WrapElement([0x86], Encoding.ASCII.GetBytes("S_TEXT/ASS")),
                WrapElement([0x63, 0xA2], compressedCodecPrivate),
                contentEncodings));

        // Walk EBML header to locate Segment (0x18 0x53 0x80 0x67).
        var pos = 0;
        var ebmlIdLen = ReadEbmlElementIdLength(source[pos]);
        var (ebmlSize, ebmlVintLen) = ReadEbmlVint(source, pos + ebmlIdLen);
        pos += ebmlIdLen + ebmlVintLen + (int)ebmlSize;

        Assert.Equal(0x18, source[pos]);
        Assert.Equal(0x53, source[pos + 1]);
        Assert.Equal(0x80, source[pos + 2]);
        Assert.Equal(0x67, source[pos + 3]);

        var segSizeOffset = pos + 4;
        var (_, segVintLen) = ReadEbmlVint(source, segSizeOffset);
        Assert.Equal(8, segVintLen);
        var segDataOffset = segSizeOffset + segVintLen;

        using var outStream = new MemoryStream();
        outStream.Write(source, 0, segDataOffset);

        var cur = segDataOffset;
        var tracksFound = false;
        while (cur < source.Length)
        {
            var idLen = ReadEbmlElementIdLength(source[cur]);
            var (elemSize, vintLen) = ReadEbmlVint(source, cur + idLen);
            var dataOff = cur + idLen + vintLen;
            var totalLen = idLen + vintLen + (int)elemSize;

            var isSeekHead = idLen == 4 && source[cur] == 0x11 && source[cur + 1] == 0x4D && source[cur + 2] == 0x9B && source[cur + 3] == 0x74;
            var isCues = idLen == 4 && source[cur] == 0x12 && source[cur + 1] == 0x54 && source[cur + 2] == 0xC3 && source[cur + 3] == 0x67;
            var isTracks = idLen == 4 && source[cur] == 0x16 && source[cur + 1] == 0x54 && source[cur + 2] == 0xAE && source[cur + 3] == 0x6B;

            if ((isSeekHead || isCues) && totalLen >= 5)
            {
                outStream.WriteByte(0xEC); // EBML Void preserves Segment layout offsets cleanly.
                outStream.Write(EncodeVint4(totalLen - 5));
                outStream.Write(new byte[totalLen - 5]);
            }
            else if (isTracks)
            {
                tracksFound = true;
                outStream.Write(source, cur, 4);
                outStream.Write(EncodeVint8(elemSize + extraTrackEntry.Length));
                outStream.Write(source, dataOff, (int)elemSize);
                outStream.Write(extraTrackEntry);
            }
            else
            {
                outStream.Write(source, cur, totalLen);
            }

            cur += totalLen;
        }

        Assert.True(tracksFound);
        var result = outStream.ToArray();
        var updatedSegmentSize = EncodeVint8(result.Length - segDataOffset);
        Buffer.BlockCopy(updatedSegmentSize, 0, result, segSizeOffset, 8);
        return result;
    }

    private sealed class FakeSandboxedLauncher : ISandboxLauncher
    {
        private readonly UnsandboxedProcessLauncher _inner = new();
        public string BackendName => "Simulated Sandbox";
        public bool IsSandboxed => true;
        public SandboxProbeResult Probe(WorkerLaunchSpec spec) => new(true, BackendName, "OK");
        public ISandboxedProcess Spawn(WorkerLaunchSpec spec) => _inner.Spawn(spec);
    }

    private sealed class RecordingOpener(Action<string> onOpen) : IShellFileOpener
    {
        public void Open(string path) => onOpen(path);
    }
}
