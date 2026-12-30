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
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.Preview;
using CrabCommander.DecoderWorker;
using CrabCommander.UI.Preview;
using CrabCommander.UI.ViewModels;
using SkiaSharp;
using Xunit;

namespace CrabCommander.Tests.Integration;

public class MacSeatbeltPreviewIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _sampleMediaDir;

    public MacSeatbeltPreviewIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CrabSeatbeltTest.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
        _sampleMediaDir = Path.Combine(AppContext.BaseDirectory, "SampleMedia");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private string SamplePath(string fileName) => Path.Combine(_sampleMediaDir, fileName);

    private static WorkerLaunchSpec RequireWorkerSpec()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);
        return spec!;
    }

    private static string CreateSampleWebp(string path, int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(28, 126, 214));
            using var paint = new SKPaint { Color = new SKColor(250, 176, 5), IsAntialias = true };
            canvas.DrawRect(new SKRect(12, 12, width - 12, height - 12), paint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Webp, 85);
        Assert.NotNull(data);

        using var fs = File.Create(path);
        data!.SaveTo(fs);
        return path;
    }

    private static FileViewModel CreateFileViewModel(string fullPath) =>
        new(new FileOrDirectory
        {
            Name = Path.GetFileName(fullPath),
            FullPath = fullPath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(fullPath).Length },
        });

    private static string ResolveDotnetMuxerPath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            string.Equals(Path.GetFileName(processPath), "dotnet", StringComparison.Ordinal) &&
            File.Exists(processPath))
        {
            return processPath;
        }

        if (MacSeatbeltLauncher.ResolveMacDotnetRoot() is { } root)
        {
            var candidate = Path.Combine(root, "dotnet");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return "/usr/local/share/dotnet/dotnet";
    }

    [IntegrationFact(IntegrationRequirements.MacOsSeatbelt)]
    public void MacSeatbelt_ProbeAndFactory_SelectSeatbeltOnMacOS()
    {
        var launcher = SandboxLauncherFactory.CreateDefault();
        Assert.IsType<MacSeatbeltLauncher>(launcher);
        Assert.True(launcher.IsSandboxed);

        var spec = RequireWorkerSpec();
        var probe = launcher.Probe(spec);
        Assert.True(probe.IsSupported, probe.Detail);
    }

    [IntegrationFact(IntegrationRequirements.MacOsSeatbelt, Timeout = 30000)]
    public async Task MacSeatbelt_LaunchesWorker_AndDecodesTextBinaryImagesWebpAndArchive()
    {
        var spec = RequireWorkerSpec();
        var launcher = new MacSeatbeltLauncher();

        await using var session = new WorkerSession(launcher, spec);
        var ready = await session.WaitForReadyAsync();
        Assert.True(ready.ProtocolVersion >= 1);
        Assert.True(session.IsSandboxed);

        var hello = await session.HelloAsync();
        Assert.Contains("text", hello.Capabilities);
        Assert.Contains("hex", hello.Capabilities);
        Assert.Contains("image", hello.Capabilities);
        Assert.Contains("archive", hello.Capabilities);
        Assert.Contains("sandbox-probe", hello.Capabilities);

        var logDeadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < logDeadline && session.RecentLogs.Count == 0)
        {
            await Task.Delay(20);
        }
        Assert.Contains(session.RecentLogs, l => l.Contains("Decoder.Worker started", StringComparison.Ordinal));

        // 1. Source code file -> Text + syntax spans
        var csId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_code.cs")), "sample_code.cs");
        var csInspect = await session.InspectAsync(csId);
        Assert.Equal(PreviewContentKind.Text, csInspect.Kind);
        var csPage = await session.ReadTextPageAsync(csId, 0, highlightSyntax: true);
        Assert.Contains(csPage.Lines, l => l.Text.Contains("Greeter", StringComparison.Ordinal));
        Assert.Contains(csPage.Lines, l => l.Spans.Count > 0);
        await session.CloseFileAsync(csId, disposeSource: true);

        // 2. Binary file -> Hex fallback
        var binId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_binary.bin")), "sample_binary.bin");
        var binInspect = await session.InspectAsync(binId);
        Assert.Equal(PreviewContentKind.Hex, binInspect.Kind);
        var binPage = await session.ReadTextPageAsync(binId, 0, highlightSyntax: false);
        Assert.True(binPage.IsBinaryFallback);
        Assert.True(binPage.RawBytes.Length > 0);
        await session.CloseFileAsync(binId, disposeSource: true);

        // 3. PNG and JPG images + WebP thumbnail generation
        foreach (var imgName in new[] { "sample_diagram.png", "sample_photo.jpg" })
        {
            var imgPath = SamplePath(imgName);
            var imgId = await session.OpenFileAsync(new LocalFileByteSource(imgPath), imgName);
            var imgInspect = await session.InspectAsync(imgId);
            Assert.Equal(PreviewContentKind.Image, imgInspect.Kind);
            Assert.True(imgInspect.Width > 0 && imgInspect.Height > 0);

            var rendered = await session.RenderImageAsync(imgId, 200, 200);
            Assert.True(rendered.Width > 0 && rendered.Height > 0);
            Assert.Equal(rendered.Width * rendered.Height * 4, rendered.Bgra8888.Length);

            var thumb = await session.GenerateThumbnailAsync(imgId, imgName, new FileInfo(imgPath).Length, 128, encodeWebp: true);
            Assert.True(thumb.Supported);
            Assert.True(thumb.IsWebp);
            var webpBytes = thumb.ImageBytes.ToByteArray();
            Assert.True(webpBytes.Length > 12);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(webpBytes, 0, 4));
            Assert.Equal("WEBP", Encoding.ASCII.GetString(webpBytes, 8, 4));
            await session.CloseFileAsync(imgId, disposeSource: true);
        }

        // 4. Real .webp image decode & render
        var webpPath = CreateSampleWebp(Path.Combine(_tempDir, "ESP32-Pinout.webp"), 160, 120);
        var webpId = await session.OpenFileAsync(new LocalFileByteSource(webpPath), "ESP32-Pinout.webp");
        var webpInspect = await session.InspectAsync(webpId);
        Assert.Equal(PreviewContentKind.Image, webpInspect.Kind);
        Assert.Equal("WEBP", webpInspect.EncodingOrCodec);
        Assert.Equal(160, webpInspect.Width);
        Assert.Equal(120, webpInspect.Height);
        var webpRendered = await session.RenderImageAsync(webpId, 160, 120);
        Assert.Equal(160, webpRendered.Width);
        Assert.Equal(120, webpRendered.Height);
        Assert.Equal(160 * 120 * 4, webpRendered.Bgra8888.Length);
        await session.CloseFileAsync(webpId, disposeSource: true);

        // 5. ZIP archive listing
        var zipId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_archive.zip")), "sample_archive.zip");
        var zipInspect = await session.InspectAsync(zipId);
        Assert.Equal(PreviewContentKind.Archive, zipInspect.Kind);
        var zipList = await session.ListArchiveAsync(zipId);
        Assert.Equal("ZIP", zipList.FormatName);
        Assert.Contains(zipList.Entries, e => e.Path.EndsWith("readme.txt", StringComparison.OrdinalIgnoreCase));
        await session.CloseFileAsync(zipId, disposeSource: true);
    }

    [IntegrationFact(IntegrationRequirements.MacOsSeatbelt, Timeout = 30000)]
    public async Task MacSeatbelt_EnforcesSandboxIsolation_BlocksReadWriteNetworkAndExec()
    {
        var spec = RequireWorkerSpec();
        var launcher = new MacSeatbeltLauncher();

        var secretPath = Path.Combine(_tempDir, "secret.txt");
        await File.WriteAllTextAsync(secretPath, "do-not-read-from-sandbox");
        var escapeWritePath = Path.Combine(_tempDir, "escape-write.txt");
        var workerWritePath = Path.Combine(spec.WorkerDirectory, $"seatbelt-write-probe-{Guid.NewGuid():N}.txt");

        try
        {
            await using var session = new WorkerSession(launcher, spec);
            await session.WaitForReadyAsync();

            var readSecret = await session.SandboxProbeAsync(SandboxProbeAction.ReadPath, secretPath);
            Assert.True(readSecret.Blocked, $"Expected Seatbelt to block reading {secretPath}: {readSecret.Detail}");

            var readHosts = await session.SandboxProbeAsync(SandboxProbeAction.ReadPath, "/etc/hosts");
            Assert.True(readHosts.Blocked, $"Expected Seatbelt to block reading /etc/hosts: {readHosts.Detail}");

            var writeTemp = await session.SandboxProbeAsync(SandboxProbeAction.WritePath, escapeWritePath);
            Assert.True(writeTemp.Blocked, $"Expected Seatbelt to block writing {escapeWritePath}: {writeTemp.Detail}");
            Assert.False(File.Exists(escapeWritePath));

            var writeWorkerDir = await session.SandboxProbeAsync(SandboxProbeAction.WritePath, workerWritePath);
            Assert.True(writeWorkerDir.Blocked, $"Expected Seatbelt to block writing {workerWritePath}: {writeWorkerDir.Detail}");
            Assert.False(File.Exists(workerWritePath));

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var connectProbe = await session.SandboxProbeAsync(SandboxProbeAction.ConnectTcp, "127.0.0.1", port);
            Assert.True(connectProbe.Blocked, $"Expected Seatbelt to block TCP connect to 127.0.0.1:{port}: {connectProbe.Detail}");

            var spawnSh = await session.SandboxProbeAsync(SandboxProbeAction.SpawnChild, "/bin/sh");
            Assert.True(spawnSh.Blocked, $"Expected Seatbelt to block spawning /bin/sh: {spawnSh.Detail}");

            var spawnTrue = await session.SandboxProbeAsync(SandboxProbeAction.SpawnChild, "/usr/bin/true");
            Assert.True(spawnTrue.Blocked, $"Expected Seatbelt to block spawning /usr/bin/true: {spawnTrue.Detail}");
        }
        finally
        {
            try { File.Delete(workerWritePath); } catch { }
            try { File.Delete(escapeWritePath); } catch { }
        }
    }

    [IntegrationFact(IntegrationRequirements.MacOsSeatbelt, Timeout = 30000)]
    public async Task MacSeatbelt_DotnetMuxerLaunch_StartsDecodesAndIsolates()
    {
        var spec = RequireWorkerSpec();
        var dllPath = Path.Combine(spec.WorkerDirectory, "Decoder.Worker.dll");
        Assert.True(File.Exists(dllPath), $"Expected managed assembly at {dllPath}");

        var muxerPath = ResolveDotnetMuxerPath();
        Assert.True(File.Exists(muxerPath), $"Expected dotnet muxer at {muxerPath}");

        var muxerSpec = new WorkerLaunchSpec(dllPath, spec.WorkerDirectory, muxerPath);
        Assert.True(muxerSpec.UsesDotnetMuxer);

        var escapePath = Path.Combine(_tempDir, "muxer-escape.txt");
        try
        {
            await using var session = new WorkerSession(new MacSeatbeltLauncher(), muxerSpec);
            var ready = await session.WaitForReadyAsync();
            Assert.True(ready.ProtocolVersion >= 1);

            var hello = await session.HelloAsync();
            Assert.NotEmpty(hello.Capabilities);

            var csId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_code.cs")), "sample_code.cs");
            var csInspect = await session.InspectAsync(csId);
            Assert.Equal(PreviewContentKind.Text, csInspect.Kind);
            var csPage = await session.ReadTextPageAsync(csId, 0, highlightSyntax: true);
            Assert.Contains(csPage.Lines, l => l.Text.Contains("Greeter", StringComparison.Ordinal));
            await session.CloseFileAsync(csId, disposeSource: true);

            var writeProbe = await session.SandboxProbeAsync(SandboxProbeAction.WritePath, escapePath);
            Assert.True(writeProbe.Blocked, $"Expected Seatbelt to block writing {escapePath}: {writeProbe.Detail}");
            Assert.False(File.Exists(escapePath));
        }
        finally
        {
            try { File.Delete(escapePath); } catch { }
        }
    }

    [IntegrationFact(IntegrationRequirements.MacOsSeatbelt, Timeout = 30000)]
    public async Task MacSeatbelt_PreviewController_PreviewsWebpAndText_WithRealSeatbelt()
    {
        var spec = RequireWorkerSpec();
        var webpPath = CreateSampleWebp(Path.Combine(_tempDir, "ESP32-Pinout.webp"), 160, 120);
        var codePath = SamplePath("sample_code.cs");

        using var controller = new PreviewController(
            () => new FakeFileProvider([]),
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => true,
            ShellFileOpener.Default,
            settingsService: null,
            sandboxLauncher: new MacSeatbeltLauncher(),
            resolveSpec: () => spec);

        await controller.LoadItemAsync(CreateFileViewModel(webpPath));
        Assert.False(controller.ViewModel.HasError, controller.ViewModel.CopyableErrorText);
        Assert.True(controller.ViewModel.IsImageMode);
        Assert.False(controller.ViewModel.IsUnsandboxedWarningVisible);
        Assert.Contains("Sandboxed", controller.ViewModel.SandboxStatusText, StringComparison.Ordinal);
        Assert.Contains("Seatbelt", controller.ViewModel.SandboxStatusText, StringComparison.Ordinal);
        Assert.Equal(160, controller.ViewModel.SourceImageWidth);
        Assert.Equal(120, controller.ViewModel.SourceImageHeight);
        Assert.Contains("WEBP", controller.ViewModel.MetadataSummary, StringComparison.OrdinalIgnoreCase);

        await controller.LoadItemAsync(CreateFileViewModel(codePath));
        Assert.False(controller.ViewModel.HasError, controller.ViewModel.CopyableErrorText);
        Assert.True(controller.ViewModel.IsTextMode);
        Assert.Contains("Greeter", controller.ViewModel.DisplayText, StringComparison.Ordinal);
    }

    [IntegrationFact(IntegrationRequirements.MacOsSeatbelt, Timeout = 30000)]
    public async Task MacSeatbelt_QuarantinedFile_TriggersSingleWorkerIsolationAndPreviewsCleanly()
    {
        var spec = RequireWorkerSpec();
        var quarantinedPath = Path.Combine(_tempDir, "quarantined.txt");
        const string expectedContent = "Quarantined file content verified under Seatbelt.";
        await File.WriteAllTextAsync(quarantinedPath, expectedContent);

        var xattrPsi = new ProcessStartInfo("/usr/bin/xattr")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        xattrPsi.ArgumentList.Add("-w");
        xattrPsi.ArgumentList.Add("com.apple.quarantine");
        xattrPsi.ArgumentList.Add("0081;00000000;Safari;");
        xattrPsi.ArgumentList.Add(quarantinedPath);

        using (var xattrProc = Process.Start(xattrPsi))
        {
            Assert.NotNull(xattrProc);
            await xattrProc!.WaitForExitAsync();
            var xattrStderr = await xattrProc.StandardError.ReadToEndAsync();
            Assert.True(xattrProc.ExitCode == 0, $"xattr failed with exit code {xattrProc.ExitCode}: {xattrStderr}");
        }

        var trust = UntrustedFileDetector.Evaluate(quarantinedPath, "quarantined.txt");
        Assert.True(trust.IsolateSingleWorker);
        Assert.Contains("com.apple.quarantine", trust.Reason, StringComparison.Ordinal);

        using var controller = new PreviewController(
            () => new FakeFileProvider([]),
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => true,
            ShellFileOpener.Default,
            settingsService: null,
            sandboxLauncher: new MacSeatbeltLauncher(),
            resolveSpec: () => spec);

        await controller.LoadItemAsync(CreateFileViewModel(quarantinedPath));
        Assert.False(controller.ViewModel.HasError, controller.ViewModel.CopyableErrorText);
        Assert.True(controller.ViewModel.IsTextMode);
        Assert.Contains(expectedContent, controller.ViewModel.DisplayText, StringComparison.Ordinal);
        Assert.Contains("com.apple.quarantine", controller.ViewModel.IsolationReason, StringComparison.Ordinal);
    }

    [IntegrationFact(IntegrationRequirements.MacOsSeatbelt, Timeout = 60000)]
    public async Task MacSeatbelt_LoadsBundledPdfiumAndFfmpeg_AndDecodesChallengingPdfAndVideo()
    {
        var spec = RequireWorkerSpec();
        var launcher = new MacSeatbeltLauncher();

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

        await using (var session = new WorkerSession(launcher, spec))
        {
            await session.WaitForReadyAsync();
            Assert.True(session.IsSandboxed);

            var hello = await session.HelloAsync();
            Assert.Contains("pdf", hello.Capabilities);
            Assert.Contains("video", hello.Capabilities);

            // Challenging PDFs under real Seatbelt (libpdfium.dylib)
            var rotatedPath = SamplePath("pdf_rotated_cropbox.pdf");
            var rotatedId = await session.OpenFileAsync(new LocalFileByteSource(rotatedPath), "pdf_rotated_cropbox.pdf");
            var rotatedInspect = await session.InspectAsync(rotatedId);
            Assert.Equal(2, rotatedInspect.PageCount);
            Assert.True(rotatedInspect.Width > rotatedInspect.Height);
            var rotP0 = await session.RenderPdfPageAsync(rotatedId, 0, 800, 800, includeTextBoxes: true);
            Assert.True(rotP0.Width > rotP0.Height);
            Assert.Contains(rotP0.TextRuns, r => r.Text.Contains("Rotated CropBox Page One"));
            var rotP1 = await session.RenderPdfPageAsync(rotatedId, 1, 800, 800, includeTextBoxes: true);
            Assert.True(rotP1.Height > rotP1.Width);
            Assert.Contains(rotP1.TextRuns, r => r.Text.Contains("Mixed Size Portrait Page Two"));
            var rotThumb = await session.GenerateThumbnailAsync(rotatedId, "pdf_rotated_cropbox.pdf", new FileInfo(rotatedPath).Length, 160, encodeWebp: true);
            AssertValidWebpThumbnail(rotThumb);
            Assert.True(rotThumb.Width > rotThumb.Height);
            await session.CloseFileAsync(rotatedId, disposeSource: true);

            var unicodePath = SamplePath("pdf_unicode_embedded_font.pdf");
            var unicodeId = await session.OpenFileAsync(new LocalFileByteSource(unicodePath), "pdf_unicode_embedded_font.pdf");
            var unicodePage = await session.RenderPdfPageAsync(unicodeId, 0, 800, 600, includeTextBoxes: true);
            Assert.Contains(unicodePage.TextRuns, r => r.Text.Contains("Café"));
            Assert.Contains(unicodePage.TextRuns, r => r.Text.Contains("résumé"));
            await session.CloseFileAsync(unicodeId, disposeSource: true);

            foreach (var pdfName in new[] { "pdf_vector_dark_slide.pdf", "pdf_objstm_images_alpha.pdf" })
            {
                var pdfPath = SamplePath(pdfName);
                var pdfId = await session.OpenFileAsync(new LocalFileByteSource(pdfPath), pdfName);
                var page0 = await session.RenderPdfPageAsync(pdfId, 0, 640, 480, includeTextBoxes: true);
                Assert.True(page0.Width > 0 && page0.Height > 0);
                AssertValidWebpThumbnail(await session.GenerateThumbnailAsync(pdfId, pdfName, new FileInfo(pdfPath).Length, 160, encodeWebp: true));
                await session.CloseFileAsync(pdfId, disposeSource: true);
            }

            var encPath = SamplePath("pdf_encrypted.pdf");
            var encId = await session.OpenFileAsync(new LocalFileByteSource(encPath), "pdf_encrypted.pdf");
            var encEx = await Assert.ThrowsAnyAsync<Exception>(() => session.InspectAsync(encId));
            Assert.Contains("password", encEx.Message, StringComparison.OrdinalIgnoreCase);
            await session.CloseFileAsync(encId, disposeSource: true);

            // Challenging Videos under real Seatbelt (libavcodec.63.dylib / FFmpeg 9.0.2)
            var hevcPath = SamplePath("video_hevc_10bit_rotated.mp4");
            var hevcId = await session.OpenFileAsync(new LocalFileByteSource(hevcPath), "video_hevc_10bit_rotated.mp4");
            var hevcInspect = await session.InspectAsync(hevcId);
            Assert.Equal(320, hevcInspect.Width);
            Assert.Equal(240, hevcInspect.Height);
            var hevcFrame = await session.ExtractVideoFrameAsync(hevcId, 500, 320, 320, exact: false);
            Assert.True(hevcFrame.Width > hevcFrame.Height);
            var hevcThumb = await session.GenerateThumbnailAsync(hevcId, "video_hevc_10bit_rotated.mp4", new FileInfo(hevcPath).Length, 160, encodeWebp: true);
            AssertValidWebpThumbnail(hevcThumb);
            Assert.True(hevcThumb.Width > hevcThumb.Height);
            await session.CloseFileAsync(hevcId, disposeSource: true);

            var moovPath = SamplePath("video_moov_end_bframes.mp4");
            var moovId = await session.OpenFileAsync(new LocalFileByteSource(moovPath), "video_moov_end_bframes.mp4");
            var moovInspect = await session.InspectAsync(moovId);
            Assert.Equal(320, moovInspect.Width);
            Assert.Equal(240, moovInspect.Height);
            Assert.True(moovInspect.DurationMs >= 3500);
            var moovF0 = await session.ExtractVideoFrameAsync(moovId, 100, 320, 240, exact: true);
            var moovF1 = await session.ExtractVideoFrameAsync(moovId, 1500, 320, 240, exact: true);
            Assert.False(moovF0.Bgra8888.Span.SequenceEqual(moovF1.Bgra8888.Span));
            var moovSheet = await session.ExtractVideoContactSheetAsync(moovId, 4, 160, 120);
            Assert.Equal(4, moovSheet.Frames.Count);
            await session.CloseFileAsync(moovId, disposeSource: true);

            var vp9Path = SamplePath("video_vp9_odd_dims.mkv");
            var vp9Id = await session.OpenFileAsync(new LocalFileByteSource(vp9Path), "video_vp9_odd_dims.mkv");
            var vp9Inspect = await session.InspectAsync(vp9Id);
            Assert.Equal(426, vp9Inspect.Width);
            Assert.Equal(240, vp9Inspect.Height);
            Assert.True(vp9Inspect.DurationMs >= 2500);
            var vp9Frame = await session.ExtractVideoFrameAsync(vp9Id, 1000, 426, 240, exact: false);
            Assert.Equal(426, vp9Frame.Width);
            Assert.Equal(240, vp9Frame.Height);
            await session.CloseFileAsync(vp9Id, disposeSource: true);

            var av1Path = SamplePath("video_av1_short.webm");
            var av1Id = await session.OpenFileAsync(new LocalFileByteSource(av1Path), "video_av1_short.webm");
            var av1Inspect = await session.InspectAsync(av1Id);
            Assert.InRange(av1Inspect.DurationMs, 200, 1000);
            var av1Frame = await session.ExtractVideoFrameAsync(av1Id, 0, 320, 180, exact: false);
            Assert.True(av1Frame.Width > 0 && av1Frame.Height > 0);
            var av1Sheet = await session.ExtractVideoContactSheetAsync(av1Id, 4, 160, 90);
            Assert.NotEmpty(av1Sheet.Frames);
            AssertValidWebpThumbnail(await session.GenerateThumbnailAsync(av1Id, "video_av1_short.webm", new FileInfo(av1Path).Length, 160, encodeWebp: true));
            await session.CloseFileAsync(av1Id, disposeSource: true);

            var blackPath = SamplePath("video_black_intro.mp4");
            var blackId = await session.OpenFileAsync(new LocalFileByteSource(blackPath), "video_black_intro.mp4");
            var blackStart = await session.ExtractVideoFrameAsync(blackId, 0, 320, 240, exact: true);
            var blackMid = await session.ExtractVideoFrameAsync(blackId, 1500, 320, 240, exact: true);
            Assert.True(MeanLuma(blackStart.Bgra8888.Span) < 25.0);
            Assert.True(MeanLuma(blackMid.Bgra8888.Span) > 45.0);
            var blackThumb = await session.GenerateThumbnailAsync(blackId, "video_black_intro.mp4", new FileInfo(blackPath).Length, 160, encodeWebp: true);
            AssertValidWebpThumbnail(blackThumb);
            using (var decodedThumb = SKBitmap.Decode(blackThumb.ImageBytes.ToByteArray()))
            {
                Assert.NotNull(decodedThumb);
                Assert.True(MeanLuma(decodedThumb!.GetPixelSpan()) > 35.0);
            }
            await session.CloseFileAsync(blackId, disposeSource: true);
        }

        // Verify PreviewController with real MacSeatbeltLauncher (local files)
        using var localController = new PreviewController(
            () => new FakeFileProvider([]),
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => true,
            ShellFileOpener.Default,
            settingsService: null,
            sandboxLauncher: launcher,
            resolveSpec: () => spec);

        await localController.LoadItemAsync(CreateFileViewModel(SamplePath("pdf_encrypted.pdf")));
        Assert.True(localController.ViewModel.HasError);
        Assert.False(localController.ViewModel.CanEnableUnsandboxedOptIn);
        Assert.NotEqual("Preview sandbox unavailable", localController.ViewModel.ErrorPanel?.Title);
        Assert.Contains("Sandboxed", localController.ViewModel.SandboxStatusText, StringComparison.Ordinal);
        Assert.Contains("Seatbelt", localController.ViewModel.SandboxStatusText, StringComparison.Ordinal);

        await localController.LoadItemAsync(CreateFileViewModel(SamplePath("pdf_rotated_cropbox.pdf")));
        Assert.False(localController.ViewModel.HasError, localController.ViewModel.CopyableErrorText);
        Assert.True(localController.ViewModel.IsPdfMode);
        Assert.False(localController.ViewModel.IsUnsandboxedWarningVisible);
        Assert.Contains("Sandboxed", localController.ViewModel.SandboxStatusText, StringComparison.Ordinal);
        Assert.Contains("Seatbelt", localController.ViewModel.SandboxStatusText, StringComparison.Ordinal);

        await localController.LoadItemAsync(CreateFileViewModel(SamplePath("video_hevc_10bit_rotated.mp4")));
        Assert.False(localController.ViewModel.HasError, localController.ViewModel.CopyableErrorText);
        Assert.True(localController.ViewModel.IsVideoMode);
        Assert.False(localController.ViewModel.IsUnsandboxedWarningVisible);
        Assert.Contains("Sandboxed", localController.ViewModel.SandboxStatusText, StringComparison.Ordinal);
        Assert.Contains("Seatbelt", localController.ViewModel.SandboxStatusText, StringComparison.Ordinal);
        Assert.True(localController.ViewModel.CanOpenVideoExternally);
        Assert.False(localController.ViewModel.CanOpenNonVideoExternally);

        // Verify PreviewController with real MacSeatbeltLauncher against remote/MockServer InMemoryFileProvider
        var mockProvider = new InMemoryFileProvider();
        var mockSamples = await mockProvider.GetFiles("/Samples");
        var mockVideoItem = Assert.Single(mockSamples, f => f.Name == "video_hevc_10bit_rotated.mp4");

        using var remoteController = new PreviewController(
            () => mockProvider,
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => false,
            ShellFileOpener.Default,
            settingsService: null,
            sandboxLauncher: launcher,
            resolveSpec: () => spec);

        await remoteController.LoadItemAsync(new FileViewModel(mockVideoItem));
        Assert.False(remoteController.ViewModel.HasError, remoteController.ViewModel.CopyableErrorText);
        Assert.True(remoteController.ViewModel.IsVideoMode);
        Assert.False(remoteController.ViewModel.IsUnsandboxedWarningVisible);
        Assert.Contains("Sandboxed", remoteController.ViewModel.SandboxStatusText, StringComparison.Ordinal);
        Assert.Contains("Seatbelt", remoteController.ViewModel.SandboxStatusText, StringComparison.Ordinal);
        Assert.False(remoteController.ViewModel.CanOpenVideoExternally);
        Assert.False(remoteController.ViewModel.CanOpenNonVideoExternally);
    }
}
