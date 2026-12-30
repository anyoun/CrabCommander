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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.DecoderWorker;
using CrabCommander.UI.Preview;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

public class PreviewerCoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _sampleMediaDir;

    public PreviewerCoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CrabPreviewTest.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
        _sampleMediaDir = Path.Combine(AppContext.BaseDirectory, "SampleMedia");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempDir, true); } catch { }
    }

    private string SamplePath(string fileName) => Path.Combine(_sampleMediaDir, fileName);

    [Fact]
    public async Task WireFraming_RoundTripsHelloAndRejectsOversizedFrames()
    {
        using var ms = new MemoryStream();
        var original = new HostMessage { Hello = new HelloRequest { RequestId = 42 } };
        await WireFraming.WriteMessageAsync(ms, original);

        ms.Position = 0;
        var decoded = await WireFraming.ReadMessageAsync(ms, HostMessage.Parser);
        Assert.NotNull(decoded);
        Assert.Equal(HostMessage.KindOneofCase.Hello, decoded!.KindCase);
        Assert.Equal(42UL, decoded.Hello.RequestId);

        // Clean EOF returns null.
        Assert.Null(await WireFraming.ReadMessageAsync(ms, HostMessage.Parser));

        // Oversized length prefix throws InvalidDataException.
        using var badStream = new MemoryStream(BitConverter.GetBytes((uint)(WireFraming.MaxFrameBytes + 1)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            WireFraming.ReadMessageAsync(badStream, HostMessage.Parser));
    }

    [Fact]
    public async Task ReadFileRange_LocalAndInMemorySampleMediaWork()
    {
        var local = new LocalFileProvider();
        var logPath = SamplePath("sample_log.log");
        Assert.True(File.Exists(logPath));

        var slice = await local.ReadFileRange(logPath, 0, 64);
        Assert.True(slice.Data.Length == 64);
        Assert.True(slice.TotalSize > 1000);
        Assert.False(slice.Eof);

        var tail = await local.ReadFileRange(logPath, slice.TotalSize - 10, 1024);
        Assert.Equal(10, tail.Data.Length);
        Assert.True(tail.Eof);

        // InMemoryFileProvider mounts SampleMedia at /Samples
        var mem = new InMemoryFileProvider();
        var samples = await mem.GetFiles("/Samples");
        Assert.Contains(samples, s => s.Name == "sample_code.cs");
        Assert.Contains(samples, s => s.Name == "sample_clip.mp4");
        Assert.Contains(samples, s => s.Name == "sample_doc.pdf");

        var memSlice = await mem.ReadFileRange("/Samples/sample_code.cs", 0, 256);
        var text = Encoding.UTF8.GetString(memSlice.Data);
        Assert.Contains("Greeter", text);
    }

    [Fact]
    public async Task BlockCachedByteSource_CachesBlocksAndClampsEof()
    {
        var readCalls = 0;
        var provider = new CountingFileProvider(Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ"), () => readCalls++);
        using var source = new BlockCachedByteSource(new ProviderFileByteSource(provider, "/virtual/test.txt", "test.txt", 36), maxBlocks: 4);

        var first = await source.ReadRangeAsync(2, 6);
        Assert.Equal("234567", Encoding.UTF8.GetString(first));
        Assert.Equal(1, readCalls);

        // Second read inside the same 16-byte block hits the cache.
        var second = await source.ReadRangeAsync(4, 8);
        Assert.Equal("456789AB", Encoding.UTF8.GetString(second));
        Assert.Equal(1, readCalls);

        // Read past EOF returns empty.
        var eof = await source.ReadRangeAsync(100, 16);
        Assert.Empty(eof);
    }

    [Fact]
    public void UntrustedFileDetector_FlagsHighRiskExtensionsAndSettings()
    {
        Assert.True(UntrustedFileDetector.Evaluate(null, "report.pdf").IsolateSingleWorker);
        Assert.True(UntrustedFileDetector.Evaluate(null, "page.html").IsolateSingleWorker);
        Assert.True(UntrustedFileDetector.Evaluate(null, "vector.svg").IsolateSingleWorker);
        Assert.False(UntrustedFileDetector.Evaluate(null, "readme.txt").IsolateSingleWorker);
        Assert.True(UntrustedFileDetector.Evaluate(null, "readme.txt", forceStrictSetting: true).IsolateSingleWorker);
    }

    [Fact]
    public void SandboxLauncherArgumentsAndProfiles_EnforceIsolationBoundaries()
    {
        var spec = new WorkerLaunchSpec("/app/Decoder.Worker", "/app", null, 512L * 1024 * 1024);

        var bwrapArgs = LinuxBwrapLauncher.BuildArguments(spec);
        Assert.Contains("--unshare-all", bwrapArgs);
        Assert.Contains("--die-with-parent", bwrapArgs);
        Assert.Contains("/tmp", bwrapArgs);
        Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), bwrapArgs);

        var seatbelt = MacSeatbeltLauncher.BuildSeatbeltProfile("/app");
        Assert.Contains("(deny default)", seatbelt);
        Assert.Contains("(deny network*)", seatbelt);

        if (!OperatingSystem.IsWindows())
        {
            Assert.False(new WindowsAppContainerLauncher().Probe(spec).IsSupported);
        }
        if (!OperatingSystem.IsMacOS())
        {
            Assert.False(new MacSeatbeltLauncher().Probe(spec).IsSupported);
        }
    }

    [Fact]
    public async Task DecoderWorker_DecodesSampleTextLogBinaryImageAndArchiveEndToEnd()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);

        await using var session = new WorkerSession(new UnsandboxedProcessLauncher(), spec!);
        var ready = await session.WaitForReadyAsync();
        Assert.True(ready.ProtocolVersion >= 1);

        var hello = await session.HelloAsync();
        Assert.NotEmpty(hello.Capabilities);

        // 1. Source code file -> Text + syntax spans
        var csId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_code.cs")), "sample_code.cs");
        var csInspect = await session.InspectAsync(csId);
        Assert.Equal(PreviewContentKind.Text, csInspect.Kind);
        var csPage = await session.ReadTextPageAsync(csId, 0, highlightSyntax: true);
        Assert.NotEmpty(csPage.Lines);
        Assert.Contains(csPage.Lines, l => l.Text.Contains("Greeter"));
        Assert.Contains(csPage.Lines, l => l.Spans.Count > 0);
        await session.CloseFileAsync(csId, disposeSource: true);

        // 2. Large log file -> paged byte reads with HasMore
        var logId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_log.log")), "sample_log.log");
        var logPage1 = await session.ReadTextPageAsync(logId, 0, maxBytes: 1024, maxLines: 20, highlightSyntax: false);
        Assert.True(logPage1.HasMore);
        Assert.True(logPage1.NextTextOffsetSafe() > 0);
        var logPage2 = await session.ReadTextPageAsync(logId, logPage1.NextOffset, maxBytes: 1024, maxLines: 20, highlightSyntax: false);
        Assert.NotEqual(logPage1.Lines[0].Text, logPage2.Lines[0].Text);
        await session.CloseFileAsync(logId, disposeSource: true);

        // 3. Binary file -> Hex fallback
        var binId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_binary.bin")), "sample_binary.bin");
        var binInspect = await session.InspectAsync(binId);
        Assert.Equal(PreviewContentKind.Hex, binInspect.Kind);
        var binPage = await session.ReadTextPageAsync(binId, 0, highlightSyntax: false);
        Assert.True(binPage.IsBinaryFallback);
        Assert.True(binPage.RawBytes.Length > 0);
        await session.CloseFileAsync(binId, disposeSource: true);

        // 4. Image PNG + JPG -> RenderImage BGRA + GenerateThumbnail WebP
        foreach (var imgName in new[] { "sample_diagram.png", "sample_photo.jpg" })
        {
            var path = SamplePath(imgName);
            var imgId = await session.OpenFileAsync(new LocalFileByteSource(path), imgName);
            var imgInspect = await session.InspectAsync(imgId);
            Assert.Equal(PreviewContentKind.Image, imgInspect.Kind);
            Assert.True(imgInspect.Width > 0 && imgInspect.Height > 0);

            var rendered = await session.RenderImageAsync(imgId, 200, 200);
            Assert.True(rendered.Width > 0 && rendered.Height > 0);
            Assert.Equal(rendered.Width * rendered.Height * 4, rendered.Bgra8888.Length);

            var thumb = await session.GenerateThumbnailAsync(imgId, imgName, new FileInfo(path).Length, 128, encodeWebp: true);
            Assert.True(thumb.Supported);
            Assert.True(thumb.IsWebp);
            var webpBytes = thumb.ImageBytes.ToByteArray();
            Assert.True(webpBytes.Length > 12);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(webpBytes, 0, 4));
            Assert.Equal("WEBP", Encoding.ASCII.GetString(webpBytes, 8, 4));
            await session.CloseFileAsync(imgId, disposeSource: true);
        }

        // 5. ZIP archive -> entries listed
        var zipId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_archive.zip")), "sample_archive.zip");
        var zipInspect = await session.InspectAsync(zipId);
        Assert.Equal(PreviewContentKind.Archive, zipInspect.Kind);
        var zipList = await session.ListArchiveAsync(zipId);
        Assert.Equal("ZIP", zipList.FormatName);
        Assert.Contains(zipList.Entries, e => e.Path.EndsWith("readme.txt", StringComparison.OrdinalIgnoreCase));
        await session.CloseFileAsync(zipId, disposeSource: true);

        // 6. Sandbox probe runs cleanly and returns structured reply
        var probe = await session.SandboxProbeAsync(SandboxProbeAction.ReadPath, "/nonexistent/crabcommander/probe");
        Assert.NotNull(probe);
    }

    [Fact]
    public void SettingsSchema_MigratesV7ToV8PreservingExistingRows()
    {
        var dbPath = Path.Combine(_tempDir, "v7settings.db");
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
                    "ThemeName" TEXT NOT NULL DEFAULT 'Solarized'
                );
                INSERT INTO "UserSettings" ("Id", "SshHost", "ThemeName") VALUES (1, 'nas.local', 'Solarized');
                PRAGMA user_version = 7;
                """;
            cmd.ExecuteNonQuery();
        }

        var service = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        service.Load();

        Assert.Equal("nas.local", service.Current.SshHost);
        Assert.Equal("Solarized", service.Current.ThemeName);
        Assert.False(service.Current.AllowUnsandboxedPreview);
        Assert.False(service.Current.IsolateEveryPreviewedFile);
        Assert.Null(service.Current.PreviewWindowWidth);

        service.Current.AllowUnsandboxedPreview = true;
        service.Current.IsolateEveryPreviewedFile = true;
        service.Current.PreviewWindowWidth = 900;
        service.Save();

        var reloaded = new SettingsService(() =>
            new SettingsDbContext(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
        reloaded.Load();
        Assert.True(reloaded.Current.AllowUnsandboxedPreview);
        Assert.True(reloaded.Current.IsolateEveryPreviewedFile);
        Assert.Equal(900, reloaded.Current.PreviewWindowWidth);
    }

    [Fact]
    public async Task PreviewController_FailsClosedWhenSandboxUnavailable_AndAllowsExplicitOptIn()
    {
        var codePath = SamplePath("sample_code.cs");
        var file = new FileOrDirectory
        {
            Name = "sample_code.cs",
            FullPath = codePath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(codePath).Length },
        };

        var failingLauncher = new AlwaysUnsupportedLauncher();
        using var vm = new MainViewModel(
            new FakeFileProvider([]),
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: null,
            serverKey: ServerScopeKey.Local,
            previewSandboxLauncher: failingLauncher);

        vm.Left.CursorItem = new FileViewModel(file);
        vm.ViewFileCommand.Execute(null);
        await Task.Delay(150);

        Assert.True(vm.Preview.IsFloatingPreviewOpen);
        Assert.True(vm.Preview.ViewModel.HasError);
        Assert.True(vm.Preview.ViewModel.CanEnableUnsandboxedOptIn);

        // Opt in explicitly -> now decodes successfully
        vm.Preview.ViewModel.EnableUnsandboxedPreviewCommand.Execute(null);
        for (var i = 0; i < 40 && (vm.Preview.ViewModel.IsLoading || string.IsNullOrEmpty(vm.Preview.ViewModel.DisplayText)); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(vm.Preview.ViewModel.IsUnsandboxedWarningVisible);
        Assert.True(vm.Preview.ViewModel.IsTextMode);
        Assert.Contains("Greeter", vm.Preview.ViewModel.DisplayText);
    }

    [Fact]
    public async Task PreviewController_QuickViewUsesOppositePaneAndSupportsSearch()
    {
        var codePath = SamplePath("sample_code.cs");
        var notesPath = SamplePath("sample_notes.md");

        var codeVm = new FileViewModel(new FileOrDirectory
        {
            Name = "sample_code.cs",
            FullPath = codePath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(codePath).Length },
        });
        var notesVm = new FileViewModel(new FileOrDirectory
        {
            Name = "sample_notes.md",
            FullPath = notesPath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(notesPath).Length },
        });

        using var vm = new MainViewModel(
            new FakeFileProvider([]),
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: null,
            serverKey: ServerScopeKey.Local,
            previewSandboxLauncher: new UnsandboxedProcessLauncher());

        // Left pane focused -> Quick View opens on Right pane
        vm.Left.HasFocus = true;
        vm.Left.CursorItem = codeVm;
        vm.ToggleQuickViewCommand.Execute(null);

        Assert.True(vm.Preview.IsQuickViewOpen);
        Assert.True(vm.Preview.IsQuickViewOnRight);
        Assert.False(vm.Preview.IsQuickViewOnLeft);

        for (var i = 0; i < 40 && string.IsNullOrEmpty(vm.Preview.ViewModel.DisplayText); i++)
        {
            await Task.Delay(50);
        }
        Assert.Contains("Greeter", vm.Preview.ViewModel.DisplayText);

        // Search inside text
        vm.Preview.ViewModel.ToggleFindCommand.Execute(null);
        vm.Preview.ViewModel.SearchQuery = "Greeter";
        Assert.True(vm.Preview.ViewModel.SearchMatchCount >= 1);

        // Focus moves to Right pane -> Quick View moves to Left pane
        vm.Left.HasFocus = false;
        vm.Right.HasFocus = true;
        vm.Right.CursorItem = notesVm;
        Assert.True(vm.Preview.IsQuickViewOnLeft);
        Assert.False(vm.Preview.IsQuickViewOnRight);

        // Toggle off -> closes cleanly
        vm.ToggleQuickViewCommand.Execute(null);
        Assert.False(vm.Preview.IsQuickViewOpen);
    }

    [Fact]
    public async Task PreviewController_FloatingPreview_DoesNotFollowSelectionAfterOpening()
    {
        var codePath = SamplePath("sample_code.cs");
        var notesPath = SamplePath("sample_notes.md");

        var codeVm = new FileViewModel(new FileOrDirectory
        {
            Name = "sample_code.cs",
            FullPath = codePath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(codePath).Length },
        });
        var notesVm = new FileViewModel(new FileOrDirectory
        {
            Name = "sample_notes.md",
            FullPath = notesPath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(notesPath).Length },
        });

        using var vm = new MainViewModel(
            new FakeFileProvider([]),
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: null,
            serverKey: ServerScopeKey.Local,
            previewSandboxLauncher: new UnsandboxedProcessLauncher());

        vm.Left.HasFocus = true;
        vm.Left.CursorItem = codeVm;
        vm.ViewFileCommand.Execute(null);

        for (var i = 0; i < 40 && (vm.Preview.ViewModel.FileName != "sample_code.cs" || !vm.Preview.ViewModel.DisplayText.Contains("Greeter", StringComparison.Ordinal)); i++)
        {
            await Task.Delay(50);
        }
        Assert.True(vm.Preview.IsFloatingPreviewOpen);
        Assert.Equal("sample_code.cs", vm.Preview.ViewModel.FileName);
        Assert.Contains("Greeter", vm.Preview.ViewModel.DisplayText);

        // Moving cursor or switching active pane does not reload the floating preview window.
        vm.Left.CursorItem = notesVm;
        vm.Left.HasFocus = false;
        vm.Right.HasFocus = true;
        vm.Right.CursorItem = notesVm;

        await Task.Delay(250);

        Assert.True(vm.Preview.IsFloatingPreviewOpen);
        Assert.Equal("sample_code.cs", vm.Preview.ViewModel.FileName);
        Assert.Contains("Greeter", vm.Preview.ViewModel.DisplayText);
    }

    [Fact]
    public void WindowsAppContainerLauncher_SpecHelpersAndMitigationPolicyAreValid()
    {
        const ulong expectedMitigation =
            (1UL << 12) | (1UL << 16) | (1UL << 20) | (1UL << 24) | (1UL << 32) | (1UL << 56);
        Assert.Equal(expectedMitigation, WindowsAppContainerLauncher.ProcessMitigationPolicy);
        Assert.Equal(0UL, WindowsAppContainerLauncher.ProcessMitigationPolicy & (1UL << 28));

        var spec = new WorkerLaunchSpec(
            @"C:\Crab\Decoder.Worker.dll",
            @"C:\Crab",
            @"C:\Program Files\dotnet\dotnet.exe",
            BelowNormalPriority: true);
        Assert.Equal("\"C:\\Program Files\\dotnet\\dotnet.exe\" \"C:\\Crab\\Decoder.Worker.dll\"", WindowsAppContainerLauncher.BuildCommandLine(spec));
        var flags = WindowsAppContainerLauncher.BuildCreationFlags(spec);
        Assert.True((flags & 0x00004000u) != 0); // BELOW_NORMAL_PRIORITY_CLASS
        Assert.True((flags & 0x00000400u) != 0); // CREATE_UNICODE_ENVIRONMENT

        var envBytes = WindowsAppContainerLauncher.BuildUnicodeEnvironmentBlock(
            new Dictionary<string, string> { ["DOTNET_EnableDiagnostics"] = "1", ["PATH"] = @"C:\Windows\System32" });
        var envText = Encoding.Unicode.GetString(envBytes);
        Assert.Contains("DOTNET_EnableDiagnostics=0\0", envText, StringComparison.Ordinal);
        Assert.Contains("COMPlus_EnableDiagnostics=0\0", envText, StringComparison.Ordinal);
        Assert.Contains("DOTNET_TieredPGO=0\0", envText, StringComparison.Ordinal);
        Assert.EndsWith("\0\0", envText, StringComparison.Ordinal);
    }

    [Fact(Timeout = 10000)]
    public async Task ThumbnailPipeline_SpawnFailure_ReturnsUnavailableWithoutHanging()
    {
        var cacheDir = Path.Combine(_tempDir, "thumb-spawn-fail-cache");
        using var cache = new ThumbnailCache("local", 4 * 1024 * 1024, cacheDir);
        var pngPath = SamplePath("sample_diagram.png");
        var fi = new FileInfo(pngPath);
        var spawnAttempts = 0;
        var launcher = new FlakySpawnLauncher(() => Interlocked.Increment(ref spawnAttempts), alwaysFail: true);

        await using var pipeline = new ThumbnailPipeline(
            cache,
            () => null,
            isRemoteProvider: false,
            launcher: launcher,
            options: new ThumbnailPipelineOptions(MaxWorkers: 1));

        var results = await pipeline.ProcessBatchAsync(
        [
            new ThumbnailRequest(pngPath, "sample_diagram.png", fi.Length, fi.LastWriteTimeUtc.Ticks, 64, ThumbnailPriority.Viewport),
            new ThumbnailRequest(pngPath, "sample_diagram.png", fi.Length, fi.LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport),
            new ThumbnailRequest(pngPath, "sample_diagram.png", fi.Length, fi.LastWriteTimeUtc.Ticks, 256, ThumbnailPriority.Prefetch),
            new ThumbnailRequest(pngPath, "sample_diagram.png", fi.Length, fi.LastWriteTimeUtc.Ticks, 512, ThumbnailPriority.Background),
        ]);

        Assert.Equal(4, results.Count);
        Assert.Equal(1, Volatile.Read(ref spawnAttempts));
        Assert.All(results, result =>
        {
            Assert.False(result.Supported);
            Assert.True(result.IsUnavailable);
            Assert.Contains("CreateProcessW simulated error", result.ErrorMessage);
        });
    }

    [Fact(Timeout = 10000)]
    public async Task ThumbnailPipeline_UnsupportedProbe_FailsQueuedBatchWithSingleProbeCall()
    {
        var cacheDir = Path.Combine(_tempDir, "thumb-probe-fail-cache");
        using var cache = new ThumbnailCache("local", 4 * 1024 * 1024, cacheDir);
        var pngPath = SamplePath("sample_diagram.png");
        var fi = new FileInfo(pngPath);
        var probeCalls = 0;
        var launcher = new CountingUnsupportedLauncher(() => Interlocked.Increment(ref probeCalls));

        await using var pipeline = new ThumbnailPipeline(
            cache,
            () => null,
            isRemoteProvider: false,
            launcher: launcher,
            options: new ThumbnailPipelineOptions(MaxWorkers: 1));

        var results = await pipeline.ProcessBatchAsync(
        [
            new ThumbnailRequest(pngPath, "sample_diagram.png", fi.Length, fi.LastWriteTimeUtc.Ticks, 64, ThumbnailPriority.Viewport),
            new ThumbnailRequest(pngPath, "sample_diagram.png", fi.Length, fi.LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport),
            new ThumbnailRequest(pngPath, "sample_diagram.png", fi.Length, fi.LastWriteTimeUtc.Ticks, 256, ThumbnailPriority.Prefetch),
            new ThumbnailRequest(pngPath, "sample_diagram.png", fi.Length, fi.LastWriteTimeUtc.Ticks, 512, ThumbnailPriority.Background),
        ]);

        Assert.Equal(4, results.Count);
        Assert.Equal(1, Volatile.Read(ref probeCalls));
        Assert.All(results, result =>
        {
            Assert.False(result.Supported);
            Assert.True(result.IsUnavailable);
            Assert.Contains("sandbox unsupported", result.ErrorMessage);
        });
    }

    [Fact]
    public async Task PreviewController_SpawnFailure_LogsFullDetailShowsStandardDialogAndSupportsRetry()
    {
        var codePath = SamplePath("sample_code.cs");
        var item = new FileViewModel(new FileOrDirectory
        {
            Name = "sample_code.cs",
            FullPath = codePath,
            LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
            File = new PlainFile { SizeBytes = new FileInfo(codePath).Length },
        });

        var spawnAttempts = 0;
        var dialogCalls = 0;

        var flakyLauncher = new FlakySpawnLauncher(() => spawnAttempts++);
        var controller = new PreviewController(
            () => new FakeFileProvider([]),
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => throw new InvalidOperationException("Not used"),
            () => true,
            ShellFileOpener.Default,
            settingsService: null,
            sandboxLauncher: flakyLauncher,
            showFailureDialog: (_, _, _, _, _) =>
            {
                dialogCalls++;
                return Task.FromResult(ErrorDialogChoice.Dismiss);
            });

        await controller.LoadItemAsync(item);
        // Inline ErrorPanelView is shown inside preview instead of popping a second modal dialog.
        Assert.Equal(0, dialogCalls);
        Assert.Equal(1, spawnAttempts);
        Assert.True(controller.ViewModel.HasError);
        Assert.NotNull(controller.ViewModel.ErrorPanel);
        Assert.False(controller.ViewModel.ErrorPanel!.ShowOk);
        Assert.True(controller.ViewModel.ErrorPanel.CanRetry);
        Assert.True(controller.ViewModel.ErrorPanel.CanAllowUnsandboxed);
        Assert.Contains("CreateProcessW simulated error", controller.ViewModel.ErrorPanel.CopyAllText);
        Assert.Contains(LoggerFactory.LogFilePath, controller.ViewModel.ErrorPanel.CopyAllText);

        // Verify the failure landed in the log file
        using (var fs = new FileStream(LoggerFactory.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var sr = new StreamReader(fs))
        {
            var logText = await sr.ReadToEndAsync();
            Assert.Contains("CreateProcessW simulated error", logText);
        }

        // Clicking Retry inside the embedded ErrorPanelView retries and succeeds.
        ((System.Windows.Input.ICommand)controller.ViewModel.ErrorPanel.RetryCommand).Execute(null);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !controller.ViewModel.IsTextMode)
        {
            await Task.Delay(20);
        }

        Assert.Equal(2, spawnAttempts);
        Assert.Equal(0, dialogCalls);
        Assert.True(controller.ViewModel.IsTextMode);
        Assert.False(controller.ViewModel.HasError);
        Assert.Null(controller.ViewModel.ErrorPanel);
        Assert.Contains("Greeter", controller.ViewModel.DisplayText);
    }

    [Fact]
    public async Task InMemoryFileProvider_ServesPreCannedValidMediaBytes_ForMockFilesByExtension()
    {
        var yamlPath = Path.Combine(AppContext.BaseDirectory, "SampleMedia", "..", "filesystem.yaml");
        var provider = new InMemoryFileProvider(File.Exists(yamlPath) ? yamlPath : "nonexistent.yaml");
        // Verify a YAML-style PNG entry (or dynamically created mock entry) gets valid PNG bytes via ReadFileRange.
        var tempYaml = Path.Combine(Path.GetTempPath(), $"mock-preview-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(tempYaml, """
                - Name: Users
                  IsDirectory: true
                  Children:
                    - Name: neo
                      IsDirectory: true
                      Children:
                        - Name: Desktop
                          IsDirectory: true
                          Children:
                            - Name: "Screenshot 2026-04-03 at 10.30.22 AM.png"
                              IsDirectory: false
                              Size: 2457600
                            - Name: "backup.zip"
                              IsDirectory: false
                              Size: 987654
                """);

            var custom = new InMemoryFileProvider(tempYaml);
            var pngRange = await custom.ReadFileRange("/Users/neo/Desktop/Screenshot 2026-04-03 at 10.30.22 AM.png", 0, 16);
            Assert.True(pngRange.Data.Length >= 8);
            // PNG magic bytes: 89 50 4E 47
            Assert.Equal((byte)0x89, pngRange.Data[0]);
            Assert.Equal((byte)'P', pngRange.Data[1]);
            Assert.Equal((byte)'N', pngRange.Data[2]);
            Assert.Equal((byte)'G', pngRange.Data[3]);

            var zipRange = await custom.ReadFileRange("/Users/neo/Desktop/backup.zip", 0, 16);
            Assert.True(zipRange.Data.Length >= 4);
            Assert.Equal((byte)'P', zipRange.Data[0]);
            Assert.Equal((byte)'K', zipRange.Data[1]);

            // End-to-end preview of the mock screenshot decodes to an actual image rather than failing.
            var spec = SandboxLauncherFactory.ResolveWorkerSpec();
            Assert.NotNull(spec);
            using var controller = new PreviewController(
                () => custom,
                () => throw new InvalidOperationException("Not used"),
                () => throw new InvalidOperationException("Not used"),
                () => throw new InvalidOperationException("Not used"),
                () => false,
                ShellFileOpener.Default,
                settingsService: null,
                sandboxLauncher: new UnsandboxedProcessLauncher(),
                resolveSpec: () => spec);

            var mockItem = new FileViewModel(new FileOrDirectory
            {
                Name = "Screenshot 2026-04-03 at 10.30.22 AM.png",
                FullPath = "/Users/neo/Desktop/Screenshot 2026-04-03 at 10.30.22 AM.png",
                LastWriteTime = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
                File = new PlainFile { SizeBytes = 2457600 },
            });
            await controller.LoadItemAsync(mockItem);
            Assert.False(controller.ViewModel.HasError);
            Assert.True(controller.ViewModel.IsImageMode);
            Assert.True(controller.ViewModel.SourceImageWidth > 0);
            Assert.True(controller.ViewModel.SourceImageHeight > 0);
        }
        finally
        {
            try { File.Delete(tempYaml); } catch { }
        }
    }

    [Fact]
    public async Task WorkerSession_ForwardsLogEventsAndStderr_AndFormatsExitCodeDiagnostics()
    {
        var formatted = WorkerSession.FormatExitCode(unchecked((int)0xC0000142));
        Assert.Contains("0xC0000142", formatted);
        Assert.Contains("STATUS_DLL_INIT_FAILED", formatted);

        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);
        await using var session = new WorkerSession(new UnsandboxedProcessLauncher(), spec!);
        await session.WaitForReadyAsync();
        await session.HelloAsync();

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && session.RecentLogs.Count == 0)
        {
            await Task.Delay(20);
        }

        Assert.Contains(session.RecentLogs, l => l.Contains("Decoder.Worker started", StringComparison.Ordinal));
    }

    [Fact]
    public void MacSeatbeltLauncher_Profile_IncludesRequiredDotnetRuntimeOperationsAndDeniesWritesAndNetwork()
    {
        static void AssertBalancedParentheses(string text)
        {
            var depth = 0;
            var topLevelForms = 0;
            var inString = false;
            var escaped = false;

            foreach (var ch in text)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (inString)
                {
                    if (ch == '\\')
                    {
                        escaped = true;
                    }
                    else if (ch == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (ch == '"')
                {
                    inString = true;
                }
                else if (ch == '(')
                {
                    if (depth == 0)
                    {
                        topLevelForms++;
                    }
                    depth++;
                }
                else if (ch == ')')
                {
                    depth--;
                    Assert.True(depth >= 0, $"Unmatched closing ')' in Seatbelt profile:\n{text}");
                }
            }

            Assert.False(inString, $"Unterminated string literal in Seatbelt profile:\n{text}");
            Assert.Equal(0, depth);
            Assert.True(topLevelForms > 0);
        }

        var profile = MacSeatbeltLauncher.BuildSeatbeltProfile("/Applications/CrabCommander.app/Contents/MacOS");
        AssertBalancedParentheses(profile);
        Assert.Contains("(version 1)", profile);
        Assert.Contains("(deny default)", profile);
        Assert.Contains("(deny network*)", profile);
        Assert.Contains("(allow process-info* (target self))", profile);
        Assert.Contains("(allow signal (target self))", profile);
        Assert.Contains("(allow sysctl-read)", profile);
        Assert.Contains("(allow file-read-metadata)", profile);
        Assert.Contains("(allow file-map-executable", profile);
        Assert.Contains("(allow file-ioctl (literal \"/dev/dtracehelper\"))", profile);
        Assert.Contains("com.apple.system.notification_center", profile);
        Assert.Contains("(literal \"/\")", profile);
        Assert.Contains("/System/Volumes/Preboot/Cryptexes", profile);
        Assert.Contains("/private/etc/dotnet", profile);
        Assert.DoesNotContain("file-write*", profile);
        Assert.DoesNotContain("/Users/", profile);

        var brewProfile = MacSeatbeltLauncher.BuildSeatbeltProfile(
            "/opt/crab/worker",
            "/opt/homebrew/Cellar/dotnet/10.0.0/libexec/dotnet");
        AssertBalancedParentheses(brewProfile);
        Assert.Contains("(allow process-exec", brewProfile);
        Assert.Contains("(allow file-map-executable", brewProfile);
        Assert.Contains("(literal \"/opt/homebrew/Cellar/dotnet/10.0.0/libexec/dotnet\")", brewProfile);
        Assert.Contains("(subpath \"/opt/homebrew/Cellar/dotnet/10.0.0/libexec\")", brewProfile);

        var multiMuxerProfile = MacSeatbeltLauncher.BuildSeatbeltProfile(
            "/opt/crab/worker",
            "/opt/homebrew/Cellar/dotnet/10.0.0/libexec/dotnet",
            "/usr/local/share/dotnet");
        AssertBalancedParentheses(multiMuxerProfile);
        Assert.Contains("(literal \"/opt/homebrew/Cellar/dotnet/10.0.0/libexec/dotnet\")", multiMuxerProfile);
        Assert.Contains("(literal \"/usr/local/share/dotnet/dotnet\")", multiMuxerProfile);

        var sigAbrt = WorkerSession.FormatExitCode(134);
        Assert.Contains("SIGABRT", sigAbrt);
    }

    [Fact]
    public void MacSeatbeltLauncher_Profile_EscapesSpecialCharactersAndMirrorsPrivateRoots()
    {
        var profile = MacSeatbeltLauncher.BuildSeatbeltProfile(
            "/tmp/my \"quoted\"\\worker",
            "/var/custom/dotnet",
            "/etc/dotnet");

        Assert.Contains("/tmp/my \\\"quoted\\\"\\\\worker", profile, StringComparison.Ordinal);
        Assert.Contains("/private/tmp/my \\\"quoted\\\"\\\\worker", profile, StringComparison.Ordinal);
        Assert.Contains("/var/custom/dotnet", profile, StringComparison.Ordinal);
        Assert.Contains("/private/var/custom/dotnet", profile, StringComparison.Ordinal);
        Assert.Contains("/etc/dotnet", profile, StringComparison.Ordinal);
        Assert.Contains("/private/etc/dotnet", profile, StringComparison.Ordinal);
    }

    [Fact]
    public void PreviewViewModel_ImageZoom_ScalesUniformlyAndNotifiesDimensions()
    {
        using var vm = new PreviewViewModel(
            closeAction: () => { },
            openExternallyAction: () => { },
            loadMoreTextAction: () => { },
            toggleHexModeAction: () => { },
            enableUnsandboxedAction: () => { });

        vm.SetImage(new RenderImageReply
        {
            Width = 1600,
            Height = 1200,
            SourceWidth = 1600,
            SourceHeight = 1200,
        });

        Assert.True(vm.IsImageMode);
        Assert.True(vm.IsFitToWindow);
        Assert.Equal(Avalonia.Media.Stretch.Uniform, vm.ImageStretchMode);
        Assert.Equal(Avalonia.Media.StretchDirection.DownOnly, vm.ImageStretchDirection);
        Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, vm.ImageScrollBarVisibility);
        Assert.True(double.IsNaN(vm.ImageRenderWidth));
        Assert.True(double.IsNaN(vm.ImageRenderHeight));
        Assert.Equal("Fit", vm.ZoomLabel);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.ActualSizeCommand.Execute(null);
        Assert.False(vm.IsFitToWindow);
        Assert.Equal(Avalonia.Media.Stretch.Uniform, vm.ImageStretchMode);
        Assert.Equal(Avalonia.Media.StretchDirection.Both, vm.ImageStretchDirection);
        Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, vm.ImageScrollBarVisibility);
        Assert.Equal(1600d, vm.ImageRenderWidth);
        Assert.Equal(1200d, vm.ImageRenderHeight);
        Assert.Equal("100%", vm.ZoomLabel);
        Assert.Contains(nameof(PreviewViewModel.ImageRenderWidth), changed);
        Assert.Contains(nameof(PreviewViewModel.ImageRenderHeight), changed);

        vm.ZoomInCommand.Execute(null);
        Assert.Equal(2000d, vm.ImageRenderWidth);
        Assert.Equal(1500d, vm.ImageRenderHeight);
        Assert.Equal(Avalonia.Media.Stretch.Uniform, vm.ImageStretchMode);
        Assert.Equal("125%", vm.ZoomLabel);

        vm.ZoomOutCommand.Execute(null);
        vm.ZoomOutCommand.Execute(null);
        Assert.Equal(1280d, vm.ImageRenderWidth);
        Assert.Equal(960d, vm.ImageRenderHeight);
        Assert.Equal("80%", vm.ZoomLabel);

        changed.Clear();
        vm.FitToWindowCommand.Execute(null);
        Assert.True(vm.IsFitToWindow);
        Assert.True(double.IsNaN(vm.ImageRenderWidth));
        Assert.True(double.IsNaN(vm.ImageRenderHeight));
        Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, vm.ImageScrollBarVisibility);
        Assert.Contains(nameof(PreviewViewModel.ImageRenderWidth), changed);
        Assert.Contains(nameof(PreviewViewModel.ImageRenderHeight), changed);

        // Zooming from Fit mode starts from the fitted scale (0.5 in an 816x616 viewport).
        vm.UpdateImageViewportSize(816, 616);
        vm.ZoomOutCommand.Execute(null);
        Assert.False(vm.IsFitToWindow);
        Assert.True(vm.ZoomFactor < 0.5);

        vm.FitToWindowCommand.Execute(null);
        vm.ZoomInCommand.Execute(null);
        Assert.False(vm.IsFitToWindow);
        Assert.True(vm.ZoomFactor > 0.5 && vm.ZoomFactor < 1.0);

        // Switching to a new image resets back to Fit.
        vm.SetImage(new RenderImageReply
        {
            Width = 800,
            Height = 600,
            SourceWidth = 800,
            SourceHeight = 600,
        });
        Assert.True(vm.IsFitToWindow);
        Assert.Equal(1.0, vm.ZoomFactor);
    }

    private sealed class FlakySpawnLauncher(Action onSpawn, bool alwaysFail = false) : ISandboxLauncher
    {
        private int _calls;
        public string BackendName => "SimulatedAppContainer";
        public bool IsSandboxed => true;
        public SandboxProbeResult Probe(WorkerLaunchSpec spec) => new(true, BackendName, "OK");
        public ISandboxedProcess Spawn(WorkerLaunchSpec spec)
        {
            onSpawn();
            if (alwaysFail || Interlocked.Increment(ref _calls) == 1)
            {
                throw new InvalidOperationException("CreateProcessW simulated error (Win32 0x00000005 / 5: Access is denied).");
            }

            return new UnsandboxedProcessLauncher().Spawn(spec);
        }
    }

    private sealed class AlwaysUnsupportedLauncher : ISandboxLauncher
    {
        public string BackendName => "StubSandbox";
        public bool IsSandboxed => true;
        public SandboxProbeResult Probe(WorkerLaunchSpec spec) => new(false, BackendName, "Disabled in test");
        public ISandboxedProcess Spawn(WorkerLaunchSpec spec) => throw new NotSupportedException();
    }

    private sealed class CountingUnsupportedLauncher(Action onProbe) : ISandboxLauncher
    {
        public string BackendName => "CountingStubSandbox";
        public bool IsSandboxed => true;
        public SandboxProbeResult Probe(WorkerLaunchSpec spec)
        {
            onProbe();
            return new(false, BackendName, "sandbox unsupported");
        }
        public ISandboxedProcess Spawn(WorkerLaunchSpec spec) => throw new NotSupportedException();
    }

    private sealed class CountingFileProvider(byte[] payload, Action onRead) : FakeFileProvider([])
    {
        public override Task<FileRangeResult> ReadFileRange(string fullPath, long offset, int length, CancellationToken cancellationToken = default)
        {
            onRead();
            if (offset >= payload.Length || length <= 0)
            {
                return Task.FromResult(new FileRangeResult([], payload.Length, offset >= payload.Length, 0));
            }
            var count = (int)Math.Min(length, payload.Length - offset);
            var buf = new byte[count];
            Buffer.BlockCopy(payload, (int)offset, buf, 0, count);
            return Task.FromResult(new FileRangeResult(buf, payload.Length, offset + count >= payload.Length, 0));
        }
    }
}

[Collection(UdsServerCollection.Name)]
public class PreviewerGrpcTests
{
    [ServerHostFact(Timeout = 60000)]
    public async Task Grpc_ReadFileRange_StreamsBytesOverMtlsTcp()
    {
        using var server = ServerHandle.CreateRemoteServer();
        var address = new UriBuilder("https", "localhost", ChannelHelper.TCP_PORT).Uri;
        using var channel = ChannelHelper.CreateRemoteChannel(address, server.Certificates);
        var client = new FileGrpcClient(channel);
        await client.Connect(TimeSpan.FromSeconds(30));

        var logPath = Path.Combine(AppContext.BaseDirectory, "SampleMedia", "sample_log.log");
        var first = await client.ReadFileRange(logPath, 0, 50);
        Assert.Equal(50, first.Data.Length);
        Assert.False(first.Eof);
        Assert.Equal(new FileInfo(logPath).Length, first.TotalSize);
    }
}

internal static class PreviewTestExtensions
{
    public static long NextTextOffsetSafe(this ReadTextPageReply reply) => reply.NextOffset;
}
