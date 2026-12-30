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
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Preview;
using CrabCommander.DecoderWorker;
using CrabCommander.DecoderWorkerHost;
using Xunit;

namespace CrabCommander.Tests;

public sealed class WindowsSandboxFactAttribute : FactAttribute
{
    public WindowsSandboxFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows AppContainer sandbox integration tests only run on Windows.";
            return;
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            Skip = "Windows AppContainer + hardened Job Object sandbox requires Windows 10 1809+ (build 17763+).";
        }
    }
}

public sealed class MacOsSandboxFactAttribute : FactAttribute
{
    public MacOsSandboxFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "macOS Seatbelt sandbox-exec integration tests only run on macOS.";
            return;
        }

        if (!File.Exists("/usr/bin/sandbox-exec"))
        {
            Skip = "/usr/bin/sandbox-exec is required for macOS Seatbelt integration tests.";
        }
    }
}

public sealed class LinuxBwrapSandboxFactAttribute : FactAttribute
{
    private readonly static Lazy<SandboxProbeResult> CachedProbe = new(() =>
        new LinuxBwrapLauncher().Probe(new WorkerLaunchSpec("/usr/bin/true", "/tmp", null)));

    public LinuxBwrapSandboxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux Bubblewrap integration tests only run on Linux.";
            return;
        }

        if (!CachedProbe.Value.IsSupported)
        {
            Skip = $"Linux Bubblewrap unavailable on this host: {CachedProbe.Value.Detail}";
        }
    }
}

/// <summary>
/// Cross-platform unit tests covering Windows/macOS/Linux sandbox specs, MotW rules,
/// FFmpeg native library naming, and cache key sanitization — plus OS-gated live sandbox
/// integration suites ready to execute on Windows, macOS, and unprivileged Linux hosts.
/// </summary>
public class PreviewerPlatformSandboxTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _sampleDir;

    public PreviewerPlatformSandboxTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"CrabPlatTest.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
        _sampleDir = Path.Combine(AppContext.BaseDirectory, "SampleMedia");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempDir, true); } catch { }
    }

    private string SamplePath(string name) => Path.Combine(_sampleDir, name);

    // -------------------------------------------------------------------------
    // Cross-platform unit tests (always execute on Linux, Windows, and macOS)
    // -------------------------------------------------------------------------

    [Fact]
    public void WindowsAppContainer_CommandLineAndFlags_MatchHardeningSpec()
    {
        var selfContainedSpec = new WorkerLaunchSpec(
            @"C:\Program Files\CrabCommander\Decoder.Worker.exe",
            @"C:\Program Files\CrabCommander",
            HostMuxerPath: null,
            BelowNormalPriority: false);

        Assert.Equal(
            "\"C:\\Program Files\\CrabCommander\\Decoder.Worker.exe\"",
            WindowsAppContainerLauncher.BuildCommandLine(selfContainedSpec));

        var muxedSpec = new WorkerLaunchSpec(
            @"C:\Users\dev\Decoder.Worker.dll",
            @"C:\Users\dev",
            HostMuxerPath: @"C:\Program Files\dotnet\dotnet.exe",
            BelowNormalPriority: true);

        Assert.Equal(
            "\"C:\\Program Files\\dotnet\\dotnet.exe\" \"C:\\Users\\dev\\Decoder.Worker.dll\"",
            WindowsAppContainerLauncher.BuildCommandLine(muxedSpec));

        var normalFlags = WindowsAppContainerLauncher.BuildCreationFlags(selfContainedSpec);
        Assert.Equal(0x00000004u | 0x00000400u | 0x08000000u | 0x00080000u, normalFlags);

        var batchFlags = WindowsAppContainerLauncher.BuildCreationFlags(muxedSpec);
        Assert.True((batchFlags & 0x00004000u) != 0, "BELOW_NORMAL_PRIORITY_CLASS must be set for batch workers.");

        Assert.NotEqual(0UL, WindowsAppContainerLauncher.ProcessMitigationPolicy);
        Assert.Equal(0UL, WindowsAppContainerLauncher.ProcessMitigationPolicy & (1UL << 28));
    }

    [Fact]
    public void MacSeatbelt_Profile_DeniesDefaultAndNetworkAndAllowsCustomMuxer()
    {
        var defaultProfile = MacSeatbeltLauncher.BuildSeatbeltProfile("/Applications/CrabCommander.app/Contents/MacOS");
        Assert.Contains("(version 1)", defaultProfile);
        Assert.Contains("(deny default)", defaultProfile);
        Assert.Contains("(deny network*)", defaultProfile);
        Assert.Contains("(literal \"/Applications/CrabCommander.app/Contents/MacOS/Decoder.Worker\")", defaultProfile);
        Assert.Contains("(literal \"/usr/local/share/dotnet/dotnet\")", defaultProfile);
        Assert.DoesNotContain("file-write*", defaultProfile);
        Assert.DoesNotContain("/Users/", defaultProfile);

        var brewProfile = MacSeatbeltLauncher.BuildSeatbeltProfile(
            "/opt/crab/worker",
            "/opt/homebrew/Cellar/dotnet/10.0.0/libexec/dotnet");
        Assert.Contains("(literal \"/opt/homebrew/Cellar/dotnet/10.0.0/libexec/dotnet\")", brewProfile);
        Assert.Contains("(subpath \"/opt/homebrew/Cellar/dotnet/10.0.0/libexec\")", brewProfile);
    }

    [Fact]
    public void LinuxBwrap_Arguments_EnforceNamespacesReadOnlyMountsAndMuxer()
    {
        var muxedSpec = new WorkerLaunchSpec("/app/worker/Decoder.Worker.dll", "/app/worker", "/opt/dotnet/dotnet");
        var muxArgs = LinuxBwrapLauncher.BuildArguments(muxedSpec);

        Assert.Contains("--unshare-all", muxArgs);
        Assert.Contains("--clearenv", muxArgs);
        Assert.Contains("--die-with-parent", muxArgs);
        Assert.Contains("--new-session", muxArgs);
        Assert.Contains("--tmpfs", muxArgs);

        var roIndex = -1;
        for (var i = 0; i < muxArgs.Count - 2; i++)
        {
            if (muxArgs[i] == "--ro-bind" && muxArgs[i + 1] == "/app/worker" && muxArgs[i + 2] == "/app/worker")
            {
                roIndex = i;
                break;
            }
        }
        Assert.True(roIndex >= 0, "Worker directory must be mounted read-only.");

        var dashIndex = muxArgs.ToList().IndexOf("--");
        var remountRoIndex = -1;
        for (var i = roIndex + 3; i < muxArgs.Count - 1; i++)
        {
            if (muxArgs[i] == "--remount-ro" && muxArgs[i + 1] == "/")
            {
                remountRoIndex = i;
                break;
            }
        }
        Assert.True(remountRoIndex >= 0 && remountRoIndex < dashIndex, "Ephemeral root tmpfs must be remounted read-only after binds and before '--'.");

        Assert.True(dashIndex > 0 && dashIndex + 2 < muxArgs.Count);
        Assert.Equal("/opt/dotnet/dotnet", muxArgs[dashIndex + 1]);
        Assert.Equal("/app/worker/Decoder.Worker.dll", muxArgs[dashIndex + 2]);
    }

    [Fact]
    public void UntrustedFileDetector_ZoneIdentifierParsing_ClassifiesZonesCorrectly()
    {
        // Local computer (Zone 0) and Local Intranet (Zone 1) are trusted.
        Assert.False(UntrustedFileDetector.IsUntrustedZoneIdentifierContent(null));
        Assert.False(UntrustedFileDetector.IsUntrustedZoneIdentifierContent(""));
        Assert.False(UntrustedFileDetector.IsUntrustedZoneIdentifierContent("[ZoneTransfer]\r\nZoneId=0\r\n"));
        Assert.False(UntrustedFileDetector.IsUntrustedZoneIdentifierContent("[ZoneTransfer]\nZoneId = 1\n"));
        Assert.False(UntrustedFileDetector.IsUntrustedZoneIdentifierContent("[ZoneTransfer]\nZoneId=30\n"));

        // Trusted sites / Internet / Restricted sites (Zones 2, 3, 4) force isolation.
        Assert.True(UntrustedFileDetector.IsUntrustedZoneIdentifierContent("[ZoneTransfer]\r\nZoneId=2\r\n"));
        Assert.True(UntrustedFileDetector.IsUntrustedZoneIdentifierContent("[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://example.com/\r\n"));
        Assert.True(UntrustedFileDetector.IsUntrustedZoneIdentifierContent("[ZoneTransfer]\nzoneid = 4\n"));

        // High-risk extension matching is case-insensitive.
        Assert.True(UntrustedFileDetector.Evaluate(null, "INVOICE.PDF").IsolateSingleWorker);
        Assert.True(UntrustedFileDetector.Evaluate(null, "diagram.SVGZ").IsolateSingleWorker);
        Assert.True(UntrustedFileDetector.Evaluate(null, "page.XHTML").IsolateSingleWorker);
    }

    [Fact]
    public void VideoDecoder_LibraryResolution_MatchesWindowsMacOsAndLinuxNaming()
    {
        var hashedDir = Path.Combine(_tempDir, "hashed");
        var standardDir = Path.Combine(_tempDir, "standard");
        System.IO.Directory.CreateDirectory(hashedDir);
        System.IO.Directory.CreateDirectory(standardDir);

        var winHashed = Path.Combine(hashedDir, "avformat-63-e8c4f8fc30664f2b7e85dcc683bd4b0d.dll");
        var macHashed = Path.Combine(hashedDir, "libavcodec.63.1.102.dylib");
        var linuxHashed = Path.Combine(hashedDir, "libswscale-cd7831fd.so.10.1.102");
        File.WriteAllBytes(winHashed, []);
        File.WriteAllBytes(macHashed, []);
        File.WriteAllBytes(linuxHashed, []);

        Assert.Equal(winHashed, VideoDecoder.FindLibraryPathInDirectory(hashedDir, "avformat", 63, OSPlatform.Windows));
        Assert.Equal(macHashed, VideoDecoder.FindLibraryPathInDirectory(hashedDir, "avcodec", 63, OSPlatform.OSX));
        Assert.Equal(linuxHashed, VideoDecoder.FindLibraryPathInDirectory(hashedDir, "swscale", 10, OSPlatform.Linux));

        var winStd = Path.Combine(standardDir, "avformat-63.dll");
        var macStd = Path.Combine(standardDir, "libavcodec.63.dylib");
        var linuxStd = Path.Combine(standardDir, "libswscale.so.10");
        File.WriteAllBytes(winStd, []);
        File.WriteAllBytes(macStd, []);
        File.WriteAllBytes(linuxStd, []);

        Assert.Equal(winStd, VideoDecoder.FindLibraryPathInDirectory(standardDir, "avformat", 63, OSPlatform.Windows));
        Assert.Equal(macStd, VideoDecoder.FindLibraryPathInDirectory(standardDir, "avcodec", 63, OSPlatform.OSX));
        Assert.Equal(linuxStd, VideoDecoder.FindLibraryPathInDirectory(standardDir, "swscale", 10, OSPlatform.Linux));
    }

    [Fact]
    public void ThumbnailCache_SanitizeServerKey_ProducesWindowsAndMacSafeNames()
    {
        var keys = new[]
        {
            "local",
            "ssh://alice@prod-nas.internal:2222",
            @"\\fileserver\share\team:data",
            "C:\\Users\\Alice\\Docs?*",
            "mac:/Volumes/Studio Drive/Media<1>",
        };

        char[] crossPlatformForbidden = [':', '*', '?', '"', '<', '>', '|', '\\', '/', '\0'];
        var sanitized = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in keys)
        {
            var s = ThumbnailCache.SanitizeServerKey(k);
            Assert.False(string.IsNullOrWhiteSpace(s));
            Assert.DoesNotContain(s, ch => crossPlatformForbidden.Contains(ch));
            Assert.True(sanitized.Add(s), $"Sanitized key collision for '{k}' -> '{s}'.");
        }
    }

    [Fact]
    public void SandboxLauncherFactory_NonCurrentOsLaunchers_FailProbeCleanly()
    {
        var spec = new WorkerLaunchSpec("/app/Decoder.Worker", "/app", null);

        if (!OperatingSystem.IsWindows())
        {
            var win = new WindowsAppContainerLauncher();
            Assert.False(win.Probe(spec).IsSupported);
            Assert.Throws<PlatformNotSupportedException>(() => win.Spawn(spec));
        }

        if (!OperatingSystem.IsMacOS())
        {
            var mac = new MacSeatbeltLauncher();
            Assert.False(mac.Probe(spec).IsSupported);
        }

        if (!OperatingSystem.IsLinux())
        {
            var linux = new LinuxBwrapLauncher();
            Assert.False(linux.Probe(spec).IsSupported);
        }
    }

    // -------------------------------------------------------------------------
    // Windows AppContainer + hardened Job Object integration tests
    // -------------------------------------------------------------------------

    [WindowsSandboxFact]
    public async Task WindowsAppContainer_WorkerDecodesSampleMedia()
    {
        var launcher = new WindowsAppContainerLauncher();
        await AssertSandboxedDecodeWorksAsync(launcher);
    }

    [WindowsSandboxFact]
    public async Task WindowsAppContainer_SandboxProbesBlockReadWriteNetworkAndChildSpawn()
    {
        await AssertSandboxEscapesBlockedAsync(
            new WindowsAppContainerLauncher(),
            childTarget: "cmd.exe",
            hostWritableProbeTarget: Path.Combine(_tempDir, "win_escape_write.txt"));
    }

    [WindowsSandboxFact]
    public async Task WindowsAppContainer_BatchThumbnailPipeline_GeneratesWebpThumbnails()
    {
        await AssertBatchThumbnailsWorkAsync(new WindowsAppContainerLauncher());
    }

    [WindowsSandboxFact]
    public void WindowsMotW_ZoneIdentifierAds_TriggersSingleWorkerIsolation()
    {
        var benignPath = Path.Combine(_tempDir, "downloaded.txt");
        File.WriteAllText(benignPath, "safe text payload");
        Assert.False(UntrustedFileDetector.Evaluate(benignPath, "downloaded.txt").IsolateSingleWorker);

        // Attach Zone.Identifier alternate data stream (Internet ZoneId=3)
        File.WriteAllText(benignPath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

        var eval = UntrustedFileDetector.Evaluate(benignPath, "downloaded.txt");
        Assert.True(eval.IsolateSingleWorker);
        Assert.Contains("Zone.Identifier", eval.Reason);
    }

    // -------------------------------------------------------------------------
    // macOS Seatbelt (sandbox-exec) + com.apple.quarantine integration tests
    // -------------------------------------------------------------------------

    [MacOsSandboxFact]
    public async Task MacSeatbelt_WorkerDecodesSampleMedia()
    {
        var launcher = new MacSeatbeltLauncher();
        await AssertSandboxedDecodeWorksAsync(launcher);
    }

    [MacOsSandboxFact]
    public async Task MacSeatbelt_SandboxProbesBlockReadWriteNetworkAndChildSpawn()
    {
        await AssertSandboxEscapesBlockedAsync(
            new MacSeatbeltLauncher(),
            childTarget: "/bin/sh",
            hostWritableProbeTarget: Path.Combine(_tempDir, "mac_escape_write.txt"));
    }

    [MacOsSandboxFact]
    public async Task MacSeatbelt_BatchThumbnailPipeline_GeneratesWebpThumbnails()
    {
        await AssertBatchThumbnailsWorkAsync(new MacSeatbeltLauncher());
    }

    [MacOsSandboxFact]
    public void MacQuarantine_ComAppleQuarantineXattr_TriggersSingleWorkerIsolation()
    {
        var benignPath = Path.Combine(_tempDir, "quarantined.txt");
        File.WriteAllText(benignPath, "safe text payload");
        Assert.False(UntrustedFileDetector.Evaluate(benignPath, "quarantined.txt").IsolateSingleWorker);

        using var proc = Process.Start(new ProcessStartInfo("/usr/bin/xattr")
        {
            ArgumentList = { "-w", "com.apple.quarantine", "0081;00000000;CrabTest;", benignPath },
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(proc);
        proc!.WaitForExit();
        Assert.Equal(0, proc.ExitCode);

        var eval = UntrustedFileDetector.Evaluate(benignPath, "quarantined.txt");
        Assert.True(eval.IsolateSingleWorker);
        Assert.Contains("com.apple.quarantine", eval.Reason);
    }

    // -------------------------------------------------------------------------
    // Linux Bubblewrap (bwrap) integration tests
    // -------------------------------------------------------------------------

    [LinuxBwrapSandboxFact]
    public async Task LinuxBwrap_WorkerDecodesSampleMedia()
    {
        var launcher = new LinuxBwrapLauncher();
        await AssertSandboxedDecodeWorksAsync(launcher);
    }

    [LinuxBwrapSandboxFact]
    public async Task LinuxBwrap_SandboxProbesBlockHostReadWriteAndNetwork()
    {
        await AssertSandboxEscapesBlockedAsync(
            new LinuxBwrapLauncher(),
            childTarget: null,
            hostWritableProbeTarget: Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                $".crab_probe_{Guid.NewGuid():N}"));
    }

    [LinuxBwrapSandboxFact]
    public async Task LinuxBwrap_BatchThumbnailPipeline_GeneratesWebpThumbnails()
    {
        await AssertBatchThumbnailsWorkAsync(new LinuxBwrapLauncher());
    }

    [LinuxBwrapSandboxFact]
    public async Task LinuxBwrap_SpawnFromEphemeralThread_SurvivesCallerThreadExit()
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);
        var launcher = new LinuxBwrapLauncher();
        Assert.True(launcher.Probe(spec!).IsSupported);

        WorkerSession? session = null;
        Exception? spawnError = null;
        var callerThread = new Thread(() =>
        {
            try
            {
                session = new WorkerSession(launcher, spec!);
            }
            catch (Exception ex)
            {
                spawnError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "Ephemeral-Bwrap-Caller",
        };
        callerThread.Start();
        callerThread.Join();

        Assert.Null(spawnError);
        Assert.NotNull(session);

        await using (session!)
        {
            // Give the kernel time to deliver PR_SET_PDEATHSIG(SIGKILL) if bound to callerThread.
            await Task.Delay(150);
            await session.WaitForReadyAsync();
            var hello = await session.HelloAsync();
            Assert.Contains("text", hello.Capabilities);
        }
    }

    // -------------------------------------------------------------------------
    // Shared OS-agnostic sandboxed verification helpers
    // -------------------------------------------------------------------------

    private async Task AssertSandboxedDecodeWorksAsync(ISandboxLauncher launcher)
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);
        Assert.True(launcher.Probe(spec!).IsSupported);

        await using var session = new WorkerSession(launcher, spec!);
        await session.WaitForReadyAsync();
        var hello = await session.HelloAsync();
        Assert.Contains("text", hello.Capabilities);
        Assert.Contains("image", hello.Capabilities);

        // Text
        var csId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_code.cs")), "sample_code.cs");
        var csPage = await session.ReadTextPageAsync(csId, 0, highlightSyntax: true);
        Assert.Contains(csPage.Lines, l => l.Text.Contains("Greeter"));
        await session.CloseFileAsync(csId, disposeSource: true);

        // Image
        var pngId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_diagram.png")), "sample_diagram.png");
        var pngRender = await session.RenderImageAsync(pngId, 128, 128);
        Assert.True(pngRender.Width > 0 && pngRender.Height > 0);
        await session.CloseFileAsync(pngId, disposeSource: true);

        // PDF
        var pdfId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_doc.pdf")), "sample_doc.pdf");
        var pdfPage = await session.RenderPdfPageAsync(pdfId, 0, 600, 800, includeTextBoxes: true);
        Assert.Contains(pdfPage.TextRuns, r => r.Text.Contains("CrabCommander"));
        await session.CloseFileAsync(pdfId, disposeSource: true);

        // Archive
        var zipId = await session.OpenFileAsync(new LocalFileByteSource(SamplePath("sample_archive.zip")), "sample_archive.zip");
        var zipList = await session.ListArchiveAsync(zipId);
        Assert.Contains(zipList.Entries, e => e.Path.EndsWith("readme.txt", StringComparison.OrdinalIgnoreCase));
        await session.CloseFileAsync(zipId, disposeSource: true);
    }

    private async Task AssertSandboxEscapesBlockedAsync(
        ISandboxLauncher launcher,
        string? childTarget,
        string hostWritableProbeTarget)
    {
        var spec = SandboxLauncherFactory.ResolveWorkerSpec();
        Assert.NotNull(spec);

        var secretFile = Path.Combine(_tempDir, "host_secret.txt");
        await File.WriteAllTextAsync(secretFile, "TOP_SECRET_HOST_DATA");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        await using var session = new WorkerSession(launcher, spec!);
        await session.WaitForReadyAsync();

        var readProbe = await session.SandboxProbeAsync(SandboxProbeAction.ReadPath, secretFile);
        Assert.True(readProbe.Blocked, $"Expected host secret read to be blocked: {readProbe.Detail}");

        var writeProbe = await session.SandboxProbeAsync(SandboxProbeAction.WritePath, hostWritableProbeTarget);
        Assert.True(writeProbe.Blocked, $"Expected host write to be blocked: {writeProbe.Detail}");
        Assert.False(File.Exists(hostWritableProbeTarget));

        var netProbe = await session.SandboxProbeAsync(SandboxProbeAction.ConnectTcp, "127.0.0.1", port);
        Assert.True(netProbe.Blocked, $"Expected loopback TCP connect to be blocked: {netProbe.Detail}");

        if (!string.IsNullOrEmpty(childTarget))
        {
            var spawnProbe = await session.SandboxProbeAsync(SandboxProbeAction.SpawnChild, childTarget);
            Assert.True(spawnProbe.Blocked, $"Expected child process spawn ({childTarget}) to be blocked: {spawnProbe.Detail}");
        }
    }

    private async Task AssertBatchThumbnailsWorkAsync(ISandboxLauncher launcher)
    {
        var cacheRoot = Path.Combine(_tempDir, "os-sandbox-thumb-cache");
        using var cache = new ThumbnailCache("local", 32 * 1024 * 1024, cacheRoot);

        var pngPath = SamplePath("sample_diagram.png");
        var pdfPath = SamplePath("sample_doc.pdf");
        var requests = new[]
        {
            new ThumbnailRequest(pngPath, "sample_diagram.png", new FileInfo(pngPath).Length, new FileInfo(pngPath).LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport),
            new ThumbnailRequest(pdfPath, "sample_doc.pdf", new FileInfo(pdfPath).Length, new FileInfo(pdfPath).LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Prefetch),
        };

        await using var pipeline = new ThumbnailPipeline(cache, () => null, isRemoteProvider: false, launcher: launcher);
        var results = await pipeline.ProcessBatchAsync(requests);
        Assert.Equal(2, results.Count);
        Assert.All(results, r =>
        {
            Assert.True(r.Supported, r.ErrorMessage);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(r.WebpBytes, 0, 4));
            Assert.Equal("WEBP", Encoding.ASCII.GetString(r.WebpBytes, 8, 4));
        });
    }
}
