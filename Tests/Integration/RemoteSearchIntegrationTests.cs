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
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Search;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests.Integration;

using Directory = System.IO.Directory;

/// <summary>
/// Local UDS mTLS streaming search RPC tests (<see cref="FileGrpcServer"/> &lt;-&gt; <see cref="FileGrpcClient"/>)
/// and <see cref="InMemoryFileProvider"/> search parity tests.
/// </summary>
public class LocalSearchGrpcAndInMemoryTests : IDisposable
{
    private readonly string _root;

    public LocalSearchGrpcAndInMemoryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.LocalSearchGrpc.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [ServerHostFact(Timeout = 60000)]
    public async Task InProcessUdsMtls_GetSearchCapabilities_SearchFiles_And_SearchContent_StreamWithZstdAndParity()
    {
        var corpusDir = Path.Combine(_root, "corpus");
        var srcDir = Path.Combine(corpusDir, "src");
        var binDir = Path.Combine(corpusDir, "bin");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(binDir);

        File.WriteAllText(Path.Combine(srcDir, "WidgetService.cs"), "line 1\n// TODO: wire search\nline 3\n");
        File.WriteAllText(Path.Combine(srcDir, "WidgetService.g.cs"), "// TODO: generated\n");
        File.WriteAllText(Path.Combine(srcDir, "readme.md"), "// TODO: wrong extension\n");
        File.WriteAllText(Path.Combine(binDir, "Compiled.cs"), "// TODO: excluded dir\n");

        var localProvider = new LocalFileProvider();
        var socketDir = ChannelHelper.ChooseSocketDirectory(
            Path.GetTempPath(),
            OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
            $"cc-srch-{Guid.NewGuid():N}"[..20]);
        Directory.CreateDirectory(socketDir);
        var socketPath = Path.Combine(socketDir, "s.sock");

        try
        {
            using var certs = EphemeralCertificateSet.Generate();
            await using var app = await StartInProcessUdsMtlsServerAsync(socketPath, certs, localProvider);
            using var encodingHandler = new GrpcEncodingCapturingHandler(ChannelHelper.CreateTlsHandler(certs));
            using var channel = CreateUdsMtlsChannel(socketPath, encodingHandler);
            using var client = new FileGrpcClient(channel, $"in-process UDS '{socketPath}'");
            await client.Connect(TimeSpan.FromSeconds(10));

            // 1. GetSearchCapabilities
            var grpcCaps = await client.GetSearchCapabilities();
            var localCaps = await localProvider.GetSearchCapabilities();
            Assert.Equal(localCaps.HostOs, grpcCaps.HostOs);
            Assert.Equal(localCaps.IndexedSearch.ToolName, grpcCaps.IndexedSearch.ToolName);
            var expectedTools = OperatingSystem.IsWindows()
                ? new[] { "everything3" }
                : OperatingSystem.IsMacOS()
                    ? new[] { "mdfind" }
                    : new[] { "plocate", "mlocate" };
            Assert.Contains(grpcCaps.IndexedSearch.ToolName, expectedTools);
            Assert.Equal("internal", grpcCaps.FullTextSearch.ToolName);

            // 2. SearchFiles streaming + scoped zstd + parity with LocalFileProvider
            var filesQuery = SearchQueryParser.Parse("Widget ext:cs path:src -path:bin -name:*.g.cs size:>5")
                .ToSearchFilesQuery([corpusDir]);

            var grpcFileBatches = await CollectAllAsync(client.SearchFiles(filesQuery));
            Assert.Equal(ZstdCompressionProvider.Name, encodingHandler.LastGrpcEncoding);
            Assert.True(grpcFileBatches[^1].IsFinal);
            Assert.Equal("internal", grpcFileBatches[^1].Progress.EngineUsed);

            var localFileBatches = await CollectAllAsync(localProvider.SearchFiles(filesQuery));
            var grpcPaths = grpcFileBatches.SelectMany(b => b.Hits).Select(h => h.Entry.FullPath).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            var localPaths = localFileBatches.SelectMany(b => b.Hits).Select(h => h.Entry.FullPath).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            Assert.Equal([Path.Combine(srcDir, "WidgetService.cs")], grpcPaths);
            Assert.Equal(localPaths, grpcPaths);

            // 3. SearchContent streaming + scoped zstd + MaxSizeBytes vs MaxFileSizeBytes + parity
            var contentQuery = SearchQueryParser.Parse("ext:cs path:src -path:bin -name:*.g.cs size:<=500 content:TODO")
                .ToSearchContentQuery([corpusDir], contextLines: 1);

            var grpcContentBatches = await CollectAllAsync(client.SearchContent(contentQuery));
            Assert.Equal(ZstdCompressionProvider.Name, encodingHandler.LastGrpcEncoding);
            Assert.True(grpcContentBatches[^1].IsFinal);

            var localContentBatches = await CollectAllAsync(localProvider.SearchContent(contentQuery));
            var grpcFile = Assert.Single(grpcContentBatches.SelectMany(b => b.Files));
            var localFile = Assert.Single(localContentBatches.SelectMany(b => b.Files));

            Assert.Equal(localFile.File.FullPath, grpcFile.File.FullPath);
            Assert.Equal(localFile.TotalMatchesInFile, grpcFile.TotalMatchesInFile);
            Assert.Equal(
                localFile.Lines.Select(l => (l.LineNumber, l.AbsoluteByteOffset, l.LineText, l.IsContext)).ToArray(),
                grpcFile.Lines.Select(l => (l.LineNumber, l.AbsoluteByteOffset, l.LineText, l.IsContext)).ToArray());

            var matchLine = grpcFile.Lines.Single(l => !l.IsContext);
            Assert.Equal(2, matchLine.LineNumber);
            var span = Assert.Single(matchLine.Submatches);
            Assert.Equal("TODO", matchLine.LineText.Substring(span.CharStart, span.CharLength));

            // 4. Missing root path propagates as IOException / FileNotFoundException
            var missingRoot = Path.Combine(_root, "missing-root");
            await Assert.ThrowsAnyAsync<IOException>(async () =>
            {
                await foreach (var _ in client.SearchFiles(new SearchFilesQuery { RootPaths = [missingRoot] }))
                {
                }
            });
            await Assert.ThrowsAnyAsync<IOException>(async () =>
            {
                await foreach (var _ in client.SearchContent(new SearchContentQuery { RootPaths = [missingRoot], Query = "TODO" }))
                {
                }
            });
        }
        finally
        {
            try { if (Directory.Exists(socketDir)) Directory.Delete(socketDir, recursive: true); } catch { }
        }
    }

    [ServerHostFact(Timeout = 60000)]
    public async Task InProcessUdsMtls_SearchCancellation_PreCancelledAndInFlight_CancelCleanly()
    {
        var corpusDir = Path.Combine(_root, "cancel-corpus");
        Directory.CreateDirectory(corpusDir);
        for (var i = 0; i < 200; i++)
        {
            File.WriteAllText(Path.Combine(corpusDir, $"item_{i:D3}.txt"), $"line {i} needle\n");
        }

        var localProvider = new LocalFileProvider();
        var socketDir = ChannelHelper.ChooseSocketDirectory(
            Path.GetTempPath(),
            OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
            $"cc-srchc-{Guid.NewGuid():N}"[..20]);
        Directory.CreateDirectory(socketDir);
        var socketPath = Path.Combine(socketDir, "s.sock");

        try
        {
            using var certs = EphemeralCertificateSet.Generate();
            await using var app = await StartInProcessUdsMtlsServerAsync(socketPath, certs, localProvider);
            using var channel = CreateUdsMtlsChannel(socketPath, ChannelHelper.CreateTlsHandler(certs));
            using var client = new FileGrpcClient(channel, $"in-process UDS '{socketPath}'");
            await client.Connect(TimeSpan.FromSeconds(10));

            using (var preCancelled = new CancellationTokenSource())
            {
                await preCancelled.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => client.GetSearchCapabilities(preCancelled.Token));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await foreach (var _ in client.SearchFiles(new SearchFilesQuery { RootPaths = [corpusDir] }, preCancelled.Token))
                    {
                    }
                });
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await foreach (var _ in client.SearchContent(new SearchContentQuery { RootPaths = [corpusDir], Query = "needle" }, preCancelled.Token))
                    {
                    }
                });
            }

            using (var filesCts = new CancellationTokenSource())
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await foreach (var _ in client.SearchFiles(new SearchFilesQuery { RootPaths = [corpusDir] }, filesCts.Token))
                    {
                        filesCts.Cancel();
                    }
                });
            }

            using (var contentCts = new CancellationTokenSource())
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await foreach (var _ in client.SearchContent(new SearchContentQuery { RootPaths = [corpusDir], Query = "needle" }, contentCts.Token))
                    {
                        contentCts.Cancel();
                    }
                });
            }

            // Server and client remain healthy after cancellations
            var healthy = await CollectAllAsync(client.SearchFiles(new SearchFilesQuery
            {
                RootPaths = [corpusDir],
                Query = "item_000.txt",
            }));
            Assert.Single(healthy.SelectMany(b => b.Hits));
        }
        finally
        {
            try { if (Directory.Exists(socketDir)) Directory.Delete(socketDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task InMemoryFileProvider_SearchParity_MatchesSemanticsAndGuardsSymlinkLoops()
    {
        var yamlPath = Path.Combine(_root, "mock.yaml");
        File.WriteAllText(yamlPath, """
            - Name: workspace
              IsDirectory: true
              Children:
                - Name: src
                  IsDirectory: true
                  Children:
                    - Name: Engine.cs
                      IsDirectory: false
                      Size: 40
                    - Name: Engine.g.cs
                      IsDirectory: false
                      Size: 40
                    - Name: payload.bin
                      IsDirectory: false
                      Size: 20
                    - Name: run.sh
                      IsDirectory: false
                      Executable: true
                      Size: 25
                    - Name: helper.sh
                      IsDirectory: false
                      Executable: false
                      Size: 25
                - Name: loop_a
                  IsDirectory: true
                  Children:
                    - Name: a.txt
                      IsDirectory: false
                      Size: 12
                - Name: loop_b
                  IsDirectory: true
                  Children:
                    - Name: b.txt
                      IsDirectory: false
                      Size: 12
            """);

        var provider = new InMemoryFileProvider(yamlPath);
        Assert.True(provider.TryGetNode("/workspace/src/Engine.cs", out var csNode) && csNode is not null);
        csNode!.BackingBytes = Encoding.UTF8.GetBytes("header\nTODO: in memory search\nfooter\n");
        csNode.Size = csNode.BackingBytes.LongLength;

        Assert.True(provider.TryGetNode("/workspace/src/Engine.g.cs", out var genNode) && genNode is not null);
        genNode!.BackingBytes = Encoding.UTF8.GetBytes("// TODO: generated\n");
        genNode.Size = genNode.BackingBytes.LongLength;

        Assert.True(provider.TryGetNode("/workspace/src/payload.bin", out var binNode) && binNode is not null);
        binNode!.BackingBytes = Encoding.UTF8.GetBytes("bin\0TODO\n");
        binNode.Size = binNode.BackingBytes.LongLength;

        // Symlink cycle: /workspace/loop_a/to_b <-> /workspace/loop_b/to_a
        provider.AddSymlink("/workspace/loop_a/to_b", "/workspace/loop_b", isDirectory: true);
        provider.AddSymlink("/workspace/loop_b/to_a", "/workspace/loop_a", isDirectory: true);

        var caps = await provider.GetSearchCapabilities();
        Assert.Equal("internal", caps.IndexedSearch.ToolName);
        Assert.Equal("internal", caps.FullTextSearch.ToolName);

        // SearchFiles with FollowSymlinks = true terminates cleanly despite cycle and finds b.txt
        var walkBatches = await CollectAllAsync(provider.SearchFiles(new SearchFilesQuery
        {
            RootPaths = ["/workspace/loop_a"],
            FollowSymlinks = true,
            Query = "*.txt",
            MatchMode = PatternMatchMode.Glob,
        }));
        var walkedNames = walkBatches.SelectMany(b => b.Hits).Select(h => h.Entry.Name).ToList();
        Assert.Contains("a.txt", walkedNames);
        Assert.Contains("b.txt", walkedNames);
        Assert.True(walkBatches[^1].IsFinal);

        // SearchFiles with facet filtering
        var filteredBatches = await CollectAllAsync(provider.SearchFiles(
            SearchQueryParser.Parse("Engine ext:cs -name:*.g.cs").ToSearchFilesQuery(["/workspace"])));
        var filteredHit = Assert.Single(filteredBatches.SelectMany(b => b.Hits));
        Assert.Equal("/workspace/src/Engine.cs", filteredHit.Entry.FullPath);

        // type:executable uses in-memory FileNode.IsExecutable (not local disk permissions)
        var execBatches = await CollectAllAsync(provider.SearchFiles(
            SearchQueryParser.Parse("type:executable").ToSearchFilesQuery(["/workspace"])));
        var execHit = Assert.Single(execBatches.SelectMany(b => b.Hits));
        Assert.Equal("/workspace/src/run.sh", execHit.Entry.FullPath);
        Assert.True(execHit.Entry.File.IsExecutable);

        // SearchContent skips binary by default and finds exact offset/submatch in BackingBytes
        var contentBatches = await CollectAllAsync(provider.SearchContent(new SearchContentQuery
        {
            RootPaths = ["/workspace/src"],
            Query = "TODO",
            ExcludeNameGlobs = ["*.g.cs"],
            ContextLines = 1,
            IncludeBinary = false,
        }));
        var resultFile = Assert.Single(contentBatches.SelectMany(b => b.Files));
        Assert.Equal("/workspace/src/Engine.cs", resultFile.File.FullPath);
        Assert.Equal([1, 2, 3], resultFile.Lines.Select(l => l.LineNumber).ToArray());
        Assert.Equal(7L, resultFile.Lines[1].AbsoluteByteOffset);

        // IncludeBinary = true finds the NUL-containing binary file too
        var binaryBatches = await CollectAllAsync(provider.SearchContent(new SearchContentQuery
        {
            RootPaths = ["/workspace/src"],
            Query = "TODO",
            IncludeGlobs = ["*.bin"],
            IncludeBinary = true,
        }));
        var binResult = Assert.Single(binaryBatches.SelectMany(b => b.Files));
        Assert.Equal("/workspace/src/payload.bin", binResult.File.FullPath);
        Assert.Equal(3L, binResult.BinaryOffset);

        // Missing root throws DirectoryNotFoundException
        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () =>
        {
            await foreach (var _ in provider.SearchFiles(new SearchFilesQuery { RootPaths = ["/does-not-exist"] }))
            {
            }
        });
    }

    [ServerHostFact(Timeout = 60000)]
    public async Task FileGrpcClient_SearchRpcs_PropagateUnavailableRpcExceptionAndMapNotFound()
    {
        var socketDir = ChannelHelper.ChooseSocketDirectory(
            Path.GetTempPath(),
            OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
            $"cc-srche-{Guid.NewGuid():N}"[..20]);
        Directory.CreateDirectory(socketDir);
        var socketPath = Path.Combine(socketDir, "s.sock");
        try
        {
            using var certs = EphemeralCertificateSet.Generate();
            await using var app = await StartInProcessUdsMtlsServerAsync(socketPath, certs, new LocalFileProvider());
            using var channel = CreateUdsMtlsChannel(socketPath, ChannelHelper.CreateTlsHandler(certs));
            using var client = new FileGrpcClient(channel, $"in-process UDS '{socketPath}'");

            // Path refusal maps to FileNotFoundException
            var missingDir = Path.Combine(_root, "does-not-exist");
            await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            {
                await foreach (var _ in client.SearchFiles(new SearchFilesQuery { RootPaths = [missingDir], Query = "*" }))
                {
                }
            });
            await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            {
                await foreach (var _ in client.SearchContent(new SearchContentQuery { RootPaths = [missingDir], Query = "needle" }))
                {
                }
            });

            // Stop server so transport fails with RpcException(Unavailable) rather than IOException
            await app.StopAsync();

            var capsRpc = await Assert.ThrowsAsync<RpcException>(() => client.GetSearchCapabilities());
            Assert.NotEqual(StatusCode.OK, capsRpc.StatusCode);

            await Assert.ThrowsAsync<RpcException>(async () =>
            {
                await foreach (var _ in client.SearchFiles(new SearchFilesQuery { RootPaths = [_root], Query = "*" }))
                {
                }
            });

            await Assert.ThrowsAsync<RpcException>(async () =>
            {
                await foreach (var _ in client.SearchContent(new SearchContentQuery { RootPaths = [_root], Query = "needle" }))
                {
                }
            });
        }
        finally
        {
            try
            {
                if (Directory.Exists(socketDir))
                {
                    Directory.Delete(socketDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task<List<T>> CollectAllAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source)
        {
            list.Add(item);
        }

        return list;
    }

    private static async Task<WebApplication> StartInProcessUdsMtlsServerAsync(
        string socketPath,
        EphemeralCertificateSet certs,
        IFileProvider provider)
    {
        using var clientCert = EphemeralCertificateSet.LoadCertificate(certs.ClientCertificatePem);
        var expectedClientPin = PeerCertificateValidation.ComputeSubjectPublicKeyInfoPin(clientCert);
        var serverCert = EphemeralCertificateSet.LoadServerCertificate(certs.ServerCertificatePem, certs.ServerPrivateKeyPem);

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.Services.AddRoutingCore();
        builder.Services.AddGrpc(o =>
        {
            o.CompressionProviders.Clear();
            foreach (var p in ChannelHelper.CreateCompressionProviders())
            {
                o.CompressionProviders.Add(p);
            }
        });
        builder.Services.AddSingleton(provider);
        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenUnixSocket(socketPath, listenOptions =>
            {
                listenOptions.Protocols = HttpProtocols.Http2;
                listenOptions.UseHttps(httpsOptions =>
                {
                    httpsOptions.ServerCertificate = serverCert;
                    httpsOptions.SslProtocols = TlsSecurityPolicy.AllowedProtocols;
                    httpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    httpsOptions.ClientCertificateValidation = (certificate, _, _) =>
                        PeerCertificateValidation.IsExpectedPeer(
                            certificate,
                            expectedClientPin,
                            PeerCertificateValidation.ClientAuthenticationEku,
                            DateTime.UtcNow);
                });
            });
        });

        var app = builder.Build();
        app.MapGrpcService<FileGrpcServer>();
        app.Lifetime.ApplicationStopped.Register(serverCert.Dispose);
        await app.StartAsync();
        return app;
    }

    private static GrpcChannel CreateUdsMtlsChannel(string socketPath, HttpMessageHandler handler)
    {
        var factory = new UnixDomainSocketsConnectionFactory(new UnixDomainSocketEndPoint(socketPath));
        if (handler is SocketsHttpHandler socketsHandler)
        {
            socketsHandler.ConnectCallback = factory.ConnectAsync;
        }
        else if (handler is DelegatingHandler { InnerHandler: SocketsHttpHandler innerSockets })
        {
            innerSockets.ConnectCallback = factory.ConnectAsync;
        }

        return GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions
        {
            HttpHandler = handler,
            MaxReceiveMessageSize = ChannelHelper.DefaultMaxReceiveMessageSize,
            CompressionProviders = ChannelHelper.CreateCompressionProviders(),
        });
    }

    private sealed class GrpcEncodingCapturingHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        public string? LastGrpcEncoding { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            LastGrpcEncoding = response.Headers.TryGetValues("grpc-encoding", out var values)
                ? values.FirstOrDefault()
                : null;
            return response;
        }
    }
}

/// <summary>
/// End-to-end Dropbear SSH deployment integration tests for streaming search RPCs
/// (<see cref="IFileProvider.GetSearchCapabilities"/>, <see cref="IFileProvider.SearchFiles"/>,
/// <see cref="IFileProvider.SearchContent"/>, and cancellation).
/// </summary>
[Collection(DropbearServerFixture.CollectionName)]
public class RemoteSearchIntegrationTests
{
    private readonly DropbearServerFixture _server;
    private readonly ITestOutputHelper _output;

    public RemoteSearchIntegrationTests(DropbearServerFixture server, ITestOutputHelper output)
    {
        _server = server;
        _output = output;
        _server.EnsureAvailable();
    }

    [IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
    public async Task DropbearSsh_RemoteServer_StreamsSearchCapabilitiesFilesAndContentAndCancelsCleanly()
    {
        _output.WriteLine($"artifact under test: {ServerBinary.DescribeArtifact()}");

        using var remoteDirectory = _server.NewRemoteDirectory();
        var corpusDir = Path.Combine(remoteDirectory.Path, "search-corpus");
        var srcDir = Path.Combine(corpusDir, "src");
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(corpusDir, ".gitignore"), "*.ignored\n");
        File.WriteAllText(Path.Combine(srcDir, "RemoteWidget.cs"), "alpha\n// SEARCH_ME: remote hit\nomega\n");
        File.WriteAllText(Path.Combine(srcDir, "skip.ignored"), "// SEARCH_ME: ignored\n");

        using var handle = RemoteServerHandle.CreateRemoteServer(
            _server.Host,
            _server.Port,
            _server.Username,
            password: null,
            privateKeyPath: _server.PrivateKeyPath,
            remoteDirectory: remoteDirectory.Path,
            remotePort: GetFreePort(),
            hostKeyVerifier: _server.CreatePinnedHostKeyVerifier());

        using var client = FileGrpcClient.CreateRemoteClient(new Uri(handle.ConnectionUri), handle.Certificates, handle);
        await client.Connect();

        var caps = await client.GetSearchCapabilities();
        Assert.Equal("linux", caps.HostOs);
        Assert.Contains(caps.IndexedSearch.ToolName, new[] { "plocate", "mlocate" });
        Assert.Equal("internal", caps.FullTextSearch.ToolName);

        var fileBatches = new List<SearchFilesBatch>();
        await foreach (var batch in client.SearchFiles(new SearchFilesQuery
        {
            RootPaths = [corpusDir],
            Query = "*.cs",
            RespectIgnoreFiles = true,
        }))
        {
            fileBatches.Add(batch);
        }

        Assert.True(fileBatches[^1].IsFinal);
        var fileHit = Assert.Single(fileBatches.SelectMany(b => b.Hits));
        Assert.Equal("RemoteWidget.cs", fileHit.Entry.Name);

        var contentBatches = new List<SearchContentBatch>();
        await foreach (var batch in client.SearchContent(new SearchContentQuery
        {
            RootPaths = [corpusDir],
            Query = "SEARCH_ME",
            RespectIgnoreFiles = true,
            ContextLines = 1,
        }))
        {
            contentBatches.Add(batch);
        }

        Assert.True(contentBatches[^1].IsFinal);
        var contentResult = Assert.Single(contentBatches.SelectMany(b => b.Files));
        Assert.Equal("RemoteWidget.cs", contentResult.File.Name);
        Assert.Equal([1, 2, 3], contentResult.Lines.Select(l => l.LineNumber).ToArray());
        Assert.Equal(6L, contentResult.Lines[1].AbsoluteByteOffset);

        // Pre-cancelled search throws OperationCanceledException and keeps tunnel healthy
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in client.SearchContent(new SearchContentQuery { RootPaths = [corpusDir], Query = "SEARCH_ME" }, cancelled.Token))
            {
            }
        });
        Assert.False(string.IsNullOrWhiteSpace(await client.GetDefaultPath()));
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
