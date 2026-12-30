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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CrabCommander.Tests;

public class ServerThumbnailTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sampleDir;

    public ServerThumbnailTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrabServerThumbTest.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempRoot);
        _sampleDir = Path.Combine(AppContext.BaseDirectory, "SampleMedia");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_tempRoot, true); } catch { }
    }

    private string SamplePath(string name) => Path.Combine(_sampleDir, name);

    private static void AssertValidWebp(byte[] bytes)
    {
        Assert.True(bytes.Length >= 16);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal("WEBP", Encoding.ASCII.GetString(bytes, 8, 4));
    }

    [Fact]
    public async Task ServerThumbnailService_GeneratesWebpLocally_ClampsBucket_AndIsolatesPdfSingleWorker()
    {
        using var service = new ServerThumbnailService(
            launcher: new UnsandboxedProcessLauncher(),
            workerSpec: SandboxLauncherFactory.ResolveWorkerSpec());
        Assert.True(service.IsAvailable);
        Assert.Equal(0, service.WorkerSpawnCount);

        var png = await service.GenerateThumbnailAsync(SamplePath("sample_diagram.png"), 10);
        Assert.Equal(ServerThumbnailStatus.Ok, png.Status);
        Assert.Equal(32, Math.Max(png.Width, png.Height)); // Clamped up to MinBucketSize (32)
        AssertValidWebp(png.WebpBytes);
        Assert.Equal(1, service.WorkerSpawnCount);
        Assert.Equal(0, service.SingleWorkerIsolationCount);

        var jpg = await service.GenerateThumbnailAsync(SamplePath("sample_photo.jpg"), 2000);
        Assert.Equal(ServerThumbnailStatus.Ok, jpg.Status);
        AssertValidWebp(jpg.WebpBytes);
        // Safe images reuse the pooled worker rather than spawning another.
        Assert.Equal(1, service.WorkerSpawnCount);
        Assert.Equal(0, service.SingleWorkerIsolationCount);

        var pdf = await service.GenerateThumbnailAsync(SamplePath("sample_doc.pdf"), 128);
        Assert.Equal(ServerThumbnailStatus.Ok, pdf.Status);
        AssertValidWebp(pdf.WebpBytes);
        // High-risk PDF always gets a fresh single-file isolated worker.
        Assert.Equal(1, service.SingleWorkerIsolationCount);
        Assert.Equal(2, service.WorkerSpawnCount);

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => service.GenerateThumbnailAsync(Path.Combine(_tempRoot, "missing.png"), 128));
    }

    [Fact]
    public async Task ServerThumbnailService_WhenSandboxUnsupported_ReportsUnavailableAndSpawnsNoWorkers()
    {
        using var service = new ServerThumbnailService(
            launcher: new AlwaysUnsupportedLauncher(),
            workerSpec: SandboxLauncherFactory.ResolveWorkerSpec());

        Assert.False(service.IsAvailable);
        Assert.Equal("StubUnsupportedSandbox", service.BackendName);

        var res = await service.GenerateThumbnailAsync(SamplePath("sample_diagram.png"), 128);
        Assert.Equal(ServerThumbnailStatus.Unavailable, res.Status);
        Assert.Equal(0, service.WorkerSpawnCount);
    }

    [ServerHostFact(Timeout = 60000)]
    public async Task Grpc_HeartbeatAndGenerateThumbnail_EndToEndOverMtlsTcp()
    {
        using var server = ServerHandle.CreateTcpServer(port: 0, allowUnsandboxedThumbnails: true);
        using var readyCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await ((IServerReadiness)server).WaitForReadyAsync(readyCts.Token);
        Assert.NotNull(server.BoundTcpPort);

        var address = new UriBuilder("https", "localhost", server.BoundTcpPort!.Value).Uri;
        using var channel = ChannelHelper.CreateRemoteChannel(address, server.Certificates);
        using var client = new FileGrpcClient(channel, address.ToString(), server);
        await client.Connect(TimeSpan.FromSeconds(20));

        var pngPath = SamplePath("sample_diagram.png");
        var pdfPath = SamplePath("sample_doc.pdf");
        var direct = await client.GenerateThumbnail(pngPath, 128);
        Assert.Equal(ServerThumbnailStatus.Ok, direct.Status);
        AssertValidWebp(direct.WebpBytes);

        var cacheRoot = Path.Combine(_tempRoot, "grpc-cache");
        using var cache = new ThumbnailCache($"ssh://localhost:{server.BoundTcpPort}", 32 * 1024 * 1024, cacheRoot);
        await using var pipeline = new ThumbnailPipeline(
            cache,
            () => client,
            isRemoteProvider: true,
            launcher: new AlwaysUnsupportedLauncher());

        var pngInfo = new FileInfo(pngPath);
        var pdfInfo = new FileInfo(pdfPath);
        var results = await pipeline.ProcessBatchAsync([
            new ThumbnailRequest(pngPath, pngInfo.Name, pngInfo.Length, pngInfo.LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport, IsLocal: false),
            new ThumbnailRequest(pdfPath, pdfInfo.Name, pdfInfo.Length, pdfInfo.LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport, IsLocal: false),
        ]);

        Assert.All(results, r =>
        {
            Assert.True(r.Supported);
            Assert.True(r.GeneratedOnServer);
            Assert.False(r.FromCache);
            AssertValidWebp(r.WebpBytes);
        });
        Assert.Equal(2, pipeline.ServerGeneratedCount);
        Assert.Equal(0, pipeline.ClientGeneratedCount);
        Assert.Equal(0, pipeline.WorkerSpawnCount);

        // Repeat requests hit the client-side L2 cache without spawning local workers or calling the server again.
        var cached = await pipeline.EnqueueAsync(
            new ThumbnailRequest(pngPath, pngInfo.Name, pngInfo.Length, pngInfo.LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport, IsLocal: false));
        Assert.True(cached.FromCache);
        Assert.Equal(2, pipeline.ServerGeneratedCount);
        Assert.Equal(0, pipeline.WorkerSpawnCount);
    }

    [Fact]
    public async Task ThumbnailPipeline_RemoteProvider_FailsWithoutClientFallback_WhenServerUnavailableUnsupportedOrErrors()
    {
        var pngPath = SamplePath("sample_diagram.png");
        var jpgPath = SamplePath("sample_photo.jpg");
        var pngBytes = await File.ReadAllBytesAsync(pngPath);
        var jpgBytes = await File.ReadAllBytesAsync(jpgPath);
        var pngInfo = new FileInfo(pngPath);
        var jpgInfo = new FileInfo(jpgPath);

        // Sub-case A: Server returns Unavailable -> fails cleanly without calling ReadFileRange or spawning local workers,
        // and does not poison-pill the entry.
        var cacheRootA = Path.Combine(_tempRoot, "nofallback-a");
        using (var cacheA = new ThumbnailCache("ssh://case-a", 32 * 1024 * 1024, cacheRootA))
        {
            var providerA = new HybridTestProvider(
                new Dictionary<string, byte[]> { [pngPath] = pngBytes },
                serverHandler: (_, _) => new ServerThumbnailResult(ServerThumbnailStatus.Unavailable, 0, 0, [], 0, 0, "Sandbox unavailable"));
            await using var pipelineA = new ThumbnailPipeline(
                cacheA,
                () => providerA,
                isRemoteProvider: true,
                launcher: new UnsandboxedProcessLauncher());

            var resA = await pipelineA.EnqueueAsync(
                new ThumbnailRequest(pngPath, pngInfo.Name, pngInfo.Length, pngInfo.LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport, IsLocal: false));
            Assert.False(resA.Supported);
            Assert.False(resA.GeneratedOnServer);
            Assert.Equal("Sandbox unavailable", resA.ErrorMessage);
            Assert.Equal(0, providerA.ReadRangeCount);
            Assert.Equal(1, providerA.GenerateThumbnailCalls);
            Assert.Equal(0, pipelineA.WorkerSpawnCount);
            Assert.Equal(0, pipelineA.ClientGeneratedCount);
            Assert.Equal(0, pipelineA.ServerGeneratedCount);
            Assert.False(cacheA.IsPoisonPill(pngPath, pngInfo.Length, pngInfo.LastWriteTimeUtc.Ticks, 128));
        }

        // Sub-case B: Server returns Unsupported for png, Ok for jpg -> png fails and is poison-pilled, jpg succeeds and is cached,
        // with zero client ReadFileRange calls or local worker spawns.
        var cacheRootB = Path.Combine(_tempRoot, "nofallback-b");
        using (var cacheB = new ThumbnailCache("ssh://case-b", 32 * 1024 * 1024, cacheRootB))
        {
            var smallWebp = new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P', 1, 2, 3, 4 };
            var providerB = new HybridTestProvider(
                new Dictionary<string, byte[]> { [pngPath] = pngBytes, [jpgPath] = jpgBytes },
                serverHandler: (path, _) =>
                {
                    if (string.Equals(path, pngPath, StringComparison.Ordinal))
                    {
                        return new ServerThumbnailResult(ServerThumbnailStatus.Unsupported, 0, 0, [], pngInfo.Length, pngInfo.LastWriteTimeUtc.Ticks, "Codec unavailable");
                    }
                    return new ServerThumbnailResult(ServerThumbnailStatus.Ok, 96, 72, smallWebp, jpgInfo.Length, jpgInfo.LastWriteTimeUtc.Ticks);
                });
            await using var pipelineB = new ThumbnailPipeline(
                cacheB,
                () => providerB,
                isRemoteProvider: true,
                launcher: new UnsandboxedProcessLauncher());

            var r1 = await pipelineB.EnqueueAsync(
                new ThumbnailRequest(pngPath, pngInfo.Name, pngInfo.Length, pngInfo.LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport, IsLocal: false));
            var r2 = await pipelineB.EnqueueAsync(
                new ThumbnailRequest(jpgPath, jpgInfo.Name, jpgInfo.Length, jpgInfo.LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport, IsLocal: false));

            Assert.False(r1.Supported);
            Assert.False(r1.GeneratedOnServer);
            Assert.Equal("Codec unavailable", r1.ErrorMessage);
            Assert.True(cacheB.IsPoisonPill(pngPath, pngInfo.Length, pngInfo.LastWriteTimeUtc.Ticks, 128));

            Assert.True(r2.Supported);
            Assert.True(r2.GeneratedOnServer);
            Assert.Equal(1, pipelineB.ServerGeneratedCount);
            Assert.Equal(0, pipelineB.ClientGeneratedCount);
            Assert.Equal(0, pipelineB.WorkerSpawnCount);
            Assert.Equal(0, providerB.ReadRangeCount);
        }

        // Sub-case C: Server throws a transient/RPC exception -> fails cleanly without falling back to ReadFileRange or spawning local workers.
        var cacheRootC = Path.Combine(_tempRoot, "nofallback-c");
        using (var cacheC = new ThumbnailCache("ssh://case-c", 32 * 1024 * 1024, cacheRootC))
        {
            var providerC = new HybridTestProvider(
                new Dictionary<string, byte[]> { [pngPath] = pngBytes },
                serverHandler: (_, _) => throw new InvalidOperationException("Simulated server thumbnail RPC failure"));
            await using var pipelineC = new ThumbnailPipeline(
                cacheC,
                () => providerC,
                isRemoteProvider: true,
                launcher: new UnsandboxedProcessLauncher());

            var r3 = await pipelineC.EnqueueAsync(
                new ThumbnailRequest(pngPath, pngInfo.Name, pngInfo.Length, pngInfo.LastWriteTimeUtc.Ticks, 128, ThumbnailPriority.Viewport, IsLocal: false));
            Assert.False(r3.Supported);
            Assert.False(r3.GeneratedOnServer);
            Assert.Contains("Simulated server thumbnail RPC failure", r3.ErrorMessage, StringComparison.Ordinal);
            Assert.Equal(1, providerC.GenerateThumbnailCalls);
            Assert.Equal(0, providerC.ReadRangeCount);
            Assert.Equal(0, pipelineC.ClientGeneratedCount);
            Assert.Equal(0, pipelineC.WorkerSpawnCount);
        }
    }

    [ServerHostFact(Timeout = 30000)]
    public async Task FileGrpcClient_FailedPrecondition_ReturnsUnavailable()
    {
        using var certs = EphemeralCertificateSet.Generate();
        using var certStream = new MemoryStream();
        CertificateFrame.Write(certStream, certs.ServerCertificatePem, certs.ServerPrivateKeyPem, certs.ClientCertificatePem);
        certStream.Position = 0;

        var builder = new ServerBuilder
        {
            TcpPort = 0,
            WatchStdinForExit = false,
            InputStream = certStream,
            ThumbnailSandboxLauncher = new AlwaysUnsupportedLauncher(),
        };
        await using var app = builder.Build();
        await app.StartAsync();

        try
        {
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var uri = new Uri(addr);
            using var channel = ChannelHelper.CreateRemoteChannel(uri, certs);
            using var client = new FileGrpcClient(channel, uri.ToString());
            await client.Connect(TimeSpan.FromSeconds(10));

            var res = await client.GenerateThumbnail(SamplePath("sample_diagram.png"), 128);
            Assert.Equal(ServerThumbnailStatus.Unavailable, res.Status);
            Assert.False(string.IsNullOrWhiteSpace(res.ErrorMessage));
            Assert.Contains("Disabled in test", res.ErrorMessage);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public void LinuxBwrapLauncher_SetsDotnetBundleExtractBaseDirInTmp_AndServerGrpcHostParsesUnsandboxedFlag()
    {
        var args = LinuxBwrapLauncher.BuildArguments(new WorkerLaunchSpec("/opt/cc/Decoder.Worker", "/opt/cc", null));
        for (var i = 0; i < args.Count - 2; i++)
        {
            if (args[i] == "--setenv" && args[i + 1] == "DOTNET_BUNDLE_EXTRACT_BASE_DIR" && args[i + 2] == "/tmp/cc-extract")
            {
                goto FoundEnv;
            }
        }
        Assert.Fail("DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/cc-extract was not set in bwrap arguments.");

    FoundEnv:
        var parsed = global::Server.Grpc.GrpcServerHost.TryParseArgs(
            ["--tcp_port", "0", "--allow-unsandboxed-thumbnails"],
            out var tcpPort,
            out var udsPath,
            out var allowUnsandboxed,
            out var showHelp,
            out var err);
        Assert.True(parsed);
        Assert.Equal(0, tcpPort);
        Assert.Null(udsPath);
        Assert.True(allowUnsandboxed);
        Assert.False(showHelp);
        Assert.Null(err);
    }

    [WindowsSandboxFact]
    public async Task ServerThumbnailService_WindowsAppContainer_GeneratesWebp()
    {
        using var service = new ServerThumbnailService(
            new WindowsAppContainerLauncher(),
            SandboxLauncherFactory.ResolveWorkerSpec());
        Assert.True(service.IsAvailable, service.ProbeResult.Detail);

        var res = await service.GenerateThumbnailAsync(SamplePath("sample_diagram.png"), 128);
        Assert.Equal(ServerThumbnailStatus.Ok, res.Status);
        AssertValidWebp(res.WebpBytes);
    }

    [MacOsSandboxFact]
    public async Task ServerThumbnailService_MacSeatbelt_GeneratesWebp()
    {
        using var service = new ServerThumbnailService(
            new MacSeatbeltLauncher(),
            SandboxLauncherFactory.ResolveWorkerSpec());
        Assert.True(service.IsAvailable, service.ProbeResult.Detail);

        var res = await service.GenerateThumbnailAsync(SamplePath("sample_diagram.png"), 128);
        Assert.Equal(ServerThumbnailStatus.Ok, res.Status);
        AssertValidWebp(res.WebpBytes);
    }

    [LinuxBwrapSandboxFact]
    public async Task ServerThumbnailService_LinuxBwrap_GeneratesWebp()
    {
        using var service = new ServerThumbnailService(
            new LinuxBwrapLauncher(),
            SandboxLauncherFactory.ResolveWorkerSpec());
        Assert.True(service.IsAvailable, service.ProbeResult.Detail);

        var res = await service.GenerateThumbnailAsync(SamplePath("sample_diagram.png"), 128);
        Assert.Equal(ServerThumbnailStatus.Ok, res.Status);
        AssertValidWebp(res.WebpBytes);
    }

    private sealed class AlwaysUnsupportedLauncher : ISandboxLauncher
    {
        public string BackendName => "StubUnsupportedSandbox";
        public bool IsSandboxed => true;
        public SandboxProbeResult Probe(WorkerLaunchSpec spec) => new(false, BackendName, "Disabled in test");
        public ISandboxedProcess Spawn(WorkerLaunchSpec spec) => throw new NotSupportedException();
    }

    private sealed class HybridTestProvider(
        IReadOnlyDictionary<string, byte[]> files,
        Func<string, int, ServerThumbnailResult> serverHandler) : FakeFileProvider([]), IFileProvider
    {
        private int _readRangeCount;
        private int _generateThumbnailCalls;

        public int ReadRangeCount => Volatile.Read(ref _readRangeCount);
        public int GenerateThumbnailCalls => Volatile.Read(ref _generateThumbnailCalls);

        public Task<ServerThumbnailResult> GenerateThumbnail(string fullPath, int bucketSize, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _generateThumbnailCalls);
            return Task.FromResult(serverHandler(fullPath, bucketSize));
        }

        public override Task<FileRangeResult> ReadFileRange(string fullPath, long offset, int length, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _readRangeCount);
            if (!files.TryGetValue(fullPath, out var payload) || offset >= payload.Length || length <= 0)
            {
                return Task.FromResult(new FileRangeResult([], 0, true, 0));
            }

            var count = (int)Math.Min(length, payload.Length - offset);
            var buf = new byte[count];
            Buffer.BlockCopy(payload, (int)offset, buf, 0, count);
            return Task.FromResult(new FileRangeResult(buf, payload.Length, offset + count >= payload.Length, 0));
        }
    }
}
