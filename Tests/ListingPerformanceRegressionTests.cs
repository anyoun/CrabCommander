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
using System.IO.Enumeration;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Benchmarks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CrabCommander.Tests;

[Collection(UdsServerCollection.Name)]
public class ListingPerformanceRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public ListingPerformanceRegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrabCommander.PerfReg.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        DeleteDirectoryParallel(_tempRoot);
    }

    private static void DeleteDirectoryParallel(string root)
    {
        try
        {
            if (!System.IO.Directory.Exists(root))
            {
                return;
            }

            var files = System.IO.Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList();
            Parallel.ForEach(files, TryDeleteFile);
            System.IO.Directory.Delete(root, recursive: true);
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData("/etc", "hosts", "/etc/hosts")]
    [InlineData("/etc/", "hosts", "/etc/hosts")]
    [InlineData("/", "etc", "/etc")]
    [InlineData("/home/neo/dir", "report.pdf", "/home/neo/dir/report.pdf")]
    [InlineData(@"C:\Users", "neo", @"C:\Users\neo")]
    [InlineData(@"C:\Users\", "neo", @"C:\Users\neo")]
    [InlineData(@"C:\", "Users", @"C:\Users")]
    [InlineData("C:", "Users", @"C:\Users")]
    [InlineData("C:/Users", "neo", "C:/Users/neo")]
    [InlineData("C:/Users/", "neo", "C:/Users/neo")]
    [InlineData("C:/", "Users", "C:/Users")]
    [InlineData(@"\\server\share", "dir", @"\\server\share\dir")]
    [InlineData(@"\\server\share\", "dir", @"\\server\share\dir")]
    [InlineData("//server/share", "dir", "//server/share/dir")]
    [InlineData("", "file.txt", "file.txt")]
    [InlineData("/etc", "", "/etc")]
    public void FileSystemPathCombine_RespectsDirectoryOsSeparatorConventions(
        string directory,
        string name,
        string expected)
    {
        Assert.Equal(expected, FileSystemPath.Combine(directory, name));
    }

    [Fact]
    public void FileTypes_SpanOverloadsMatchStringOverloadsAcrossAllExtensions()
    {
        string[] samples =
        [
            ".png", ".PNG", ".jpg", ".mp4", ".flac", ".pdf", ".xlsx", ".pptx", ".tar", ".gz", ".7z",
            ".cs", ".PY", ".sh", ".SH", ".ps1", ".so", ".SO", ".dll", ".dylib", ".exe", ".EXE",
            ".bat", ".cmd", ".msi", ".unknown", "", ".",
        ];

        foreach (var ext in samples)
        {
            Assert.Equal(FileTypes.FromExtension(ext), FileTypes.FromExtension(ext.AsSpan()));
            Assert.Equal(FileTypes.IsLibraryExtension(ext), FileTypes.IsLibraryExtension(ext.AsSpan()));
            Assert.Equal(FileTypes.IsScriptExtension(ext), FileTypes.IsScriptExtension(ext.AsSpan()));
            Assert.Equal(FileTypes.IsWindowsExecutableExtension(ext), FileTypes.IsWindowsExecutableExtension(ext.AsSpan()));
        }
    }

    [Theory]
    [InlineData("photo.PNG", false, FileTypeCategory.Image)]
    [InlineData("clip.mp4", true, FileTypeCategory.Video)]
    [InlineData("song.FLAC", false, FileTypeCategory.Audio)]
    [InlineData("report.pdf", true, FileTypeCategory.Document)]
    [InlineData("budget.xlsx", false, FileTypeCategory.Spreadsheet)]
    [InlineData("deck.pptx", false, FileTypeCategory.Presentation)]
    [InlineData("release.tar.gz", true, FileTypeCategory.Archive)]
    [InlineData("Program.cs", false, FileTypeCategory.Code)]
    [InlineData("deploy.SH", false, FileTypeCategory.Code)]
    [InlineData("deploy.SH", true, FileTypeCategory.Executable)]
    [InlineData("libfoo.SO", true, FileTypeCategory.Library)]
    [InlineData("CrabCommander.DLL", false, FileTypeCategory.Library)]
    [InlineData("binary", true, FileTypeCategory.Executable)]
    [InlineData("README", false, FileTypeCategory.GenericFile)]
    public void FileTyper_SpanLookupMatchesExpectedCategory(
        string name,
        bool isExecutable,
        FileTypeCategory expected)
    {
        var entry = new FileOrDirectory
        {
            Name = name,
            FullPath = "/tmp/" + name,
            File = new PlainFile { SizeBytes = 128, IsExecutable = isExecutable },
        };

        Assert.Equal(expected, FileTyper.GetCategory(entry));
    }

    [ServerHostFact(Timeout = 30000)]
    public async Task FileGrpcServer_ElidesFullPathOnWireWithoutMutatingProviderEntries_AndReconstructsCrossOsPaths()
    {
        var originalEntries = new List<FileOrDirectory>
        {
            new()
            {
                Name = "report.pdf",
                FullPath = @"C:\Users\neo\report.pdf",
                LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc)),
                File = new PlainFile { SizeBytes = 4096, IsExecutable = false },
            },
            new()
            {
                Name = "Docs",
                FullPath = @"C:\Users\neo\Docs",
                LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 2, 2, 12, 0, 0, DateTimeKind.Utc)),
                Directory = new CrabCommander.Directory(),
            },
            new()
            {
                Name = "virtual-alias",
                FullPath = @"D:\Elsewhere\virtual-alias",
                LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 2, 3, 14, 0, 0, DateTimeKind.Utc)),
                File = new PlainFile { SizeBytes = 512, IsExecutable = true },
            },
        };

        var provider = new StaticListingProvider(@"C:\Users\neo", @"C:\", originalEntries);
        var socketDir = ChannelHelper.ChooseSocketDirectory(
            Path.GetTempPath(),
            OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
            $"cc-elide-{Guid.NewGuid():N}"[..20]);
        System.IO.Directory.CreateDirectory(socketDir);
        var socketPath = Path.Combine(socketDir, "s.sock");

        try
        {
            using var certs = EphemeralCertificateSet.Generate();
            await using var app = await StartInProcessUdsMtlsServerAsync(socketPath, certs, provider);
            using var channel = CreateUdsMtlsChannel(socketPath, certs);

            // Inspect raw gRPC responses first to assert wire FullPath elision.
            var rawClient = new FileProviderService.FileProviderServiceClient(channel);
            var unaryRaw = await rawClient.GetFilesAsync(new GetFilesRequest { FullPath = @"C:\Users\neo" });
            Assert.Equal(3, unaryRaw.Files.Count);
            Assert.False(unaryRaw.Files[0].HasFullPath);
            Assert.False(unaryRaw.Files[1].HasFullPath);
            Assert.True(unaryRaw.Files[2].HasFullPath);
            Assert.Equal(@"D:\Elsewhere\virtual-alias", unaryRaw.Files[2].FullPath);

            // Original provider entries must never be mutated by serialization.
            Assert.Equal(@"C:\Users\neo\report.pdf", originalEntries[0].FullPath);
            Assert.Equal(@"C:\Users\neo\Docs", originalEntries[1].FullPath);
            Assert.Equal(@"D:\Elsewhere\virtual-alias", originalEntries[2].FullPath);

            // FileGrpcClient reconstructs Windows paths accurately regardless of host OS.
            using var client = new FileGrpcClient(channel, "test");
            var listing = await client.GetDirectoryListing(@"C:\Users\neo");
            Assert.Equal(@"C:\Users\neo", listing.FullPath);
            Assert.Equal(@"C:\", listing.ParentPath);
            Assert.Equal(3, listing.Entries.Count);
            Assert.Equal(@"C:\Users\neo\report.pdf", listing.Entries[0].FullPath);
            Assert.Equal(@"C:\Users\neo\Docs", listing.Entries[1].FullPath);
            Assert.Equal(@"D:\Elsewhere\virtual-alias", listing.Entries[2].FullPath);
            Assert.True(listing.Entries[2].File.IsExecutable);
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(socketDir))
                {
                    System.IO.Directory.Delete(socketDir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [ServerHostFact(Timeout = 30000)]
    public async Task ScopedListingCompression_AlwaysUsesZstdForListingsOnly()
    {
        var dir = Path.Combine(_tempRoot, "compress-check");
        System.IO.Directory.CreateDirectory(dir);
        for (var i = 0; i < 1000; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, $"repetitive_benchmark_file_name_{i:D4}.txt"), $"payload-{i}");
        }

        using var server = ServerHandle.CreateTcpServer(0);
        await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        var port = Assert.IsType<int>(server.BoundTcpPort);

        await using var proxy = new SimulatedSlowLinkProxy(port, bandwidthMegabitsPerSecond: null, oneWayLatencyMs: 0);
        using var encodingHandler = new GrpcEncodingCapturingHandler(ChannelHelper.CreateTlsHandler(server.Certificates));
        using var channel = GrpcChannel.ForAddress(proxy.ListenUri, new GrpcChannelOptions
        {
            HttpHandler = encodingHandler,
            MaxReceiveMessageSize = ChannelHelper.DefaultMaxReceiveMessageSize,
            CompressionProviders = ChannelHelper.CreateCompressionProviders(),
        });
        using var client = new FileGrpcClient(channel, proxy.ListenUri.ToString(), server);
        var rawClient = new FileProviderService.FileProviderServiceClient(channel);
        await client.Connect();

        // Warm TLS/HTTP2 handshake.
        _ = await client.GetDefaultPath();

        // 1. Streaming GetFilesStream always negotiates zstd and shrinks wire bytes well below raw protobuf size.
        proxy.ResetCounters();
        var listing = await client.GetDirectoryListing(dir);
        var streamWireS2C = proxy.BytesServerToClient;
        Assert.Equal(1000, listing.Entries.Count);
        Assert.Equal(ZstdCompressionProvider.Name, encodingHandler.LastGrpcEncoding);
        var rawWirePayloadBytes = ListingBenchmarkHarness.WirePayloadBytes(listing.FullPath, listing.Entries);
        Assert.True(
            streamWireS2C < rawWirePayloadBytes / 2,
            $"Expected zstd GetFilesStream wire bytes ({streamWireS2C}) to be less than half of raw protobuf payload ({rawWirePayloadBytes}).");

        // 2. Unary GetFiles also uses zstd compression and shrinks wire bytes similarly.
        proxy.ResetCounters();
        var unaryResp = await rawClient.GetFilesAsync(new GetFilesRequest { FullPath = dir });
        var unaryWireS2C = proxy.BytesServerToClient;
        Assert.Equal(ZstdCompressionProvider.Name, encodingHandler.LastGrpcEncoding);
        Assert.Equal(1000, unaryResp.Files.Count);
        Assert.True(
            unaryWireS2C < rawWirePayloadBytes / 2,
            $"Expected zstd unary GetFiles wire bytes ({unaryWireS2C}) to be less than half of raw protobuf payload ({rawWirePayloadBytes}).");

        // 3. Non-listing RPC (ReadFileRange) with compressible data is NOT globally compressed.
        var sampleFile = Path.Combine(dir, "repetitive_benchmark_file_name_0000.txt");
        var repeatedContent = new string('A', 4096);
        await File.WriteAllTextAsync(sampleFile, repeatedContent);

        proxy.ResetCounters();
        var readResp = await client.ReadFileRange(sampleFile, 0, 4096);
        var readWireS2C = proxy.BytesServerToClient;
        Assert.Equal(4096, readResp.Data.Length);
        var readEncoding = encodingHandler.LastGrpcEncoding;
        Assert.True(
            readEncoding is null || string.Equals(readEncoding, "identity", StringComparison.OrdinalIgnoreCase),
            $"Expected ReadFileRange not to use zstd compression, but grpc-encoding was '{readEncoding}'.");
        Assert.True(
            readWireS2C >= 4096,
            $"Expected ReadFileRange not to be globally compressed (wire S->C was {readWireS2C} B for 4096 B of 'A').");
    }

    [ServerHostFact(Timeout = 30000)]
    public async Task GetDirectoryListing_FailsFastWithUnimplementedWhenChannelLacksZstdProvider()
    {
        var dir = Path.Combine(_tempRoot, "missing-zstd-check");
        System.IO.Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "alpha.txt"), "hello");

        using var server = ServerHandle.CreateTcpServer(0);
        await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        var port = Assert.IsType<int>(server.BoundTcpPort);

        // Intentionally construct a channel with default CompressionProviders (no zstd).
        using var rawChannel = GrpcChannel.ForAddress($"https://127.0.0.1:{port}", new GrpcChannelOptions
        {
            HttpHandler = ChannelHelper.CreateTlsHandler(server.Certificates),
            MaxReceiveMessageSize = ChannelHelper.DefaultMaxReceiveMessageSize,
        });
        using var client = new FileGrpcClient(rawChannel, "no-zstd-channel", server);
        await client.Connect();

        var ex = await Assert.ThrowsAsync<RpcException>(() => client.GetDirectoryListing(dir));
        Assert.Equal(StatusCode.Unimplemented, ex.StatusCode);
    }

    [Fact]
    public async Task ZstdCompressionProvider_RoundTripLevelsEmptyAndAsyncDisposalWorkCorrectly()
    {
        Assert.Equal(1, ZstdCompressionProvider.MapLevel(System.IO.Compression.CompressionLevel.Fastest));
        Assert.Equal(3, ZstdCompressionProvider.MapLevel(System.IO.Compression.CompressionLevel.Optimal));
        Assert.Equal(9, ZstdCompressionProvider.MapLevel(System.IO.Compression.CompressionLevel.SmallestSize));
        Assert.Equal(1, ZstdCompressionProvider.MapLevel(System.IO.Compression.CompressionLevel.NoCompression));

        var provider = new ZstdCompressionProvider(System.IO.Compression.CompressionLevel.Optimal);
        Assert.Equal("zstd", provider.EncodingName);

        var samplePayload = System.Text.Encoding.UTF8.GetBytes(
            string.Join("\n", Enumerable.Range(0, 500).Select(i => $"/home/neo/dir/file_entry_{i:D4}.txt")));

        System.IO.Compression.CompressionLevel?[] levels =
        [
            null,
            System.IO.Compression.CompressionLevel.Fastest,
            System.IO.Compression.CompressionLevel.Optimal,
            System.IO.Compression.CompressionLevel.SmallestSize,
            System.IO.Compression.CompressionLevel.NoCompression,
        ];

        foreach (var levelOverride in levels)
        {
            // Synchronous Dispose() with non-empty payload.
            using var compressed = new MemoryStream();
            using (var compressor = provider.CreateCompressionStream(compressed, levelOverride))
            {
                compressor.Write(samplePayload, 0, samplePayload.Length);
                compressor.Flush();
            }

            // Underlying stream must remain open after compressor disposal so gRPC can read/rewind it.
            Assert.True(compressed.CanRead);
            Assert.True(compressed.CanSeek);
            Assert.True(compressed.Length > 0);
            Assert.True(compressed.Length < samplePayload.Length / 2);

            compressed.Position = 0;
            using var decompressed = new MemoryStream();
            using (var decompressor = provider.CreateDecompressionStream(compressed))
            {
                decompressor.CopyTo(decompressed);
            }

            Assert.True(compressed.CanRead);
            Assert.Equal(samplePayload, decompressed.ToArray());

            // Asynchronous DisposeAsync() with non-empty and 0-byte payloads.
            foreach (var payload in new[] { samplePayload, Array.Empty<byte>() })
            {
                using var asyncCompressed = new MemoryStream();
                await using (var asyncCompressor = provider.CreateCompressionStream(asyncCompressed, levelOverride))
                {
                    if (payload.Length > 0)
                    {
                        await asyncCompressor.WriteAsync(payload);
                    }
                    await asyncCompressor.FlushAsync();
                }

                Assert.True(asyncCompressed.CanRead);
                Assert.True(asyncCompressed.CanSeek);

                asyncCompressed.Position = 0;
                using var asyncDecompressed = new MemoryStream();
                await using (var asyncDecompressor = provider.CreateDecompressionStream(asyncCompressed))
                {
                    await asyncDecompressor.CopyToAsync(asyncDecompressed);
                }

                Assert.True(asyncCompressed.CanRead);
                Assert.Equal(payload, asyncDecompressed.ToArray());
            }
        }
    }

    [ServerHostFact(Timeout = 60000)]
    [Trait("Category", "LargeListing")]
    public async Task GrpcRoundTrip_100kEntries_SucceedsOnDefaultChannelsWithExactMetadata()
    {
        const int entryCount = 100_000;
        var expectedParent = _tempRoot;
        var expectedDir = Path.Combine(expectedParent, "virtual-100k");
        var expectedEntries = BuildDeterministicListingEntries(expectedDir, entryCount);
        Assert.Equal(entryCount, expectedEntries.Count);

        var provider = new StaticListingProvider(expectedDir, expectedParent, expectedEntries);
        var originalFirstFullPath = expectedEntries[0].FullPath;
        int[] fileIndices = [0, 1, 1499, 1500, 1501, 50_000, 99_999];
        const int directoryIndex = 250;

        using var certs = EphemeralCertificateSet.Generate();

        // 1. Test over in-process Kestrel UDS with HTTP/2 + mTLS + zstd listing compression.
        var socketDir = ChannelHelper.ChooseSocketDirectory(
            Path.GetTempPath(),
            OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
            $"cc-100k-{Guid.NewGuid():N}"[..20]);
        System.IO.Directory.CreateDirectory(socketDir);
        var socketPath = Path.Combine(socketDir, "s.sock");

        try
        {
            await using var udsApp = await StartInProcessUdsMtlsServerAsync(socketPath, certs, provider);
            using var udsChannel = CreateUdsMtlsChannel(socketPath, certs);
            using var udsClient = new FileGrpcClient(udsChannel, $"in-process UDS '{socketPath}'");
            await udsClient.Connect();

            var udsListing = await udsClient.GetDirectoryListing(expectedDir);
            AssertListingMetadataMatches(expectedDir, expectedParent, expectedEntries, udsListing, fileIndices, directoryIndex);
            Assert.Equal(originalFirstFullPath, expectedEntries[0].FullPath);
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(socketDir))
                {
                    System.IO.Directory.Delete(socketDir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }

        // 2. Test over in-process Kestrel TCP using default FileGrpcClient.CreateRemoteClient.
        var (tcpApp, port) = await StartInProcessTcpMtlsServerAsync(certs, provider);
        await using (tcpApp)
        {
            using var tcpClient = FileGrpcClient.CreateRemoteClient(
                new Uri($"https://127.0.0.1:{port}"),
                certs);
            await tcpClient.Connect();

            var tcpListing = await tcpClient.GetDirectoryListing(expectedDir);
            AssertListingMetadataMatches(expectedDir, expectedParent, expectedEntries, tcpListing, fileIndices, directoryIndex);
            Assert.Equal(originalFirstFullPath, expectedEntries[0].FullPath);
        }
    }

    [ServerHostFact(Timeout = 60000)]
    [Trait("Category", "LargeListing")]
    public async Task GrpcRoundTrip_MultiChunkRealDiskCorpus_MatchesLocalFileProviderOverOutOfProcessUdsAndTcp()
    {
        const int fileCount = 5_000;
        var dir = Path.Combine(_tempRoot, "corpus-5k");
        var corpus = DirectoryTreeGenerator.Generate(dir, fileCount, seed: 20261024);
        Assert.Equal(fileCount, corpus.Files);

        var localProvider = new LocalFileProvider();
        var expectedListing = await localProvider.GetDirectoryListing(dir);
        Assert.Equal(fileCount, expectedListing.Entries.Count);

        int[] indices = [0, 1, 1499, 1500, 1501, 4_999];

        // Test over local UDS using real out-of-process ServerHandle + default FileGrpcClient.CreateLocalClient.
        using var udsServer = ServerHandle.CreateLocalServer();
        using var udsClient = FileGrpcClient.CreateLocalClient(udsServer.Certificates, udsServer);
        await udsClient.Connect();

        var udsListing = await udsClient.GetDirectoryListing(dir);
        Assert.Equal(expectedListing.FullPath, udsListing.FullPath);
        Assert.Equal(expectedListing.ParentPath, udsListing.ParentPath);
        Assert.Equal(fileCount, udsListing.Entries.Count);
        AssertDiskEntriesMatch(expectedListing.Entries, udsListing.Entries, indices);

        // Test over TCP using real out-of-process ServerHandle + default FileGrpcClient.CreateRemoteClient.
        using var tcpServer = ServerHandle.CreateTcpServer(0);
        await tcpServer.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        var port = Assert.IsType<int>(tcpServer.BoundTcpPort);
        using var tcpClient = FileGrpcClient.CreateRemoteClient(
            new Uri($"https://127.0.0.1:{port}"),
            tcpServer.Certificates,
            tcpServer);
        await tcpClient.Connect();

        var tcpListing = await tcpClient.GetDirectoryListing(dir);
        Assert.Equal(expectedListing.FullPath, tcpListing.FullPath);
        Assert.Equal(expectedListing.ParentPath, tcpListing.ParentPath);
        Assert.Equal(fileCount, tcpListing.Entries.Count);
        AssertDiskEntriesMatch(expectedListing.Entries, tcpListing.Entries, indices);
    }

    private static List<FileOrDirectory> BuildDeterministicListingEntries(string directory, int count)
    {
        string[] asciiStems = ["report", "budget", "invoice", "screenshot", "notes", "roadmap", "backup", "export"];
        string[] unicodeStems = ["résumé", "отчёт", "報告書", "café-menu"];
        string[] extensions = [".txt", ".cs", ".log", ".png", ".bin", ".json", ".md", ".pdf"];
        long[] sizes = [0, 128, 512, 1024, 4096, 16 * 1024, 1_048_576];
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var entries = new List<FileOrDirectory>(count);
        for (var i = 0; i < count; i++)
        {
            string name;
            if (i % 500 == 250)
            {
                name = $"dir_{i:D6}";
                entries.Add(new FileOrDirectory
                {
                    Name = name,
                    FullPath = FileSystemPath.Combine(directory, name),
                    LastWriteTime = Timestamp.FromDateTime(baseTime.AddSeconds(i)),
                    Directory = new CrabCommander.Directory(),
                });
                continue;
            }

            var ext = extensions[i % extensions.Length];
            if (i % 11 == 0)
            {
                name = $"{unicodeStems[(i / 11) % unicodeStems.Length]}-{i:D6}{ext}";
            }
            else if (i % 7 == 0)
            {
                name = $"{asciiStems[(i / 7) % asciiStems.Length]}-{i:D6}-{new string('x', 24)}{ext}";
            }
            else
            {
                name = $"{asciiStems[i % asciiStems.Length]}_{i:D6}{ext}";
            }

            entries.Add(new FileOrDirectory
            {
                Name = name,
                FullPath = FileSystemPath.Combine(directory, name),
                LastWriteTime = Timestamp.FromDateTime(baseTime.AddSeconds(i)),
                File = new PlainFile
                {
                    SizeBytes = sizes[i % sizes.Length],
                    IsExecutable = i % 13 == 0,
                },
            });
        }

        return entries;
    }

    private static void AssertListingMetadataMatches(
        string expectedDir,
        string expectedParent,
        IReadOnlyList<FileOrDirectory> expectedEntries,
        DirectoryListing actualListing,
        int[] fileIndices,
        int directoryIndex)
    {
        Assert.Equal(expectedDir, actualListing.FullPath);
        Assert.Equal(expectedParent, actualListing.ParentPath);
        Assert.Equal(expectedEntries.Count, actualListing.Entries.Count);

        foreach (var idx in fileIndices)
        {
            var expected = expectedEntries[idx];
            var actual = actualListing.Entries[idx];
            Assert.Equal(FileOrDirectory.FSTypeOneofCase.File, actual.FSTypeCase);
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.FullPath, actual.FullPath);
            Assert.Equal(expected.LastWriteTime, actual.LastWriteTime);
            Assert.Equal(expected.File.SizeBytes, actual.File.SizeBytes);
            Assert.Equal(expected.File.IsExecutable, actual.File.IsExecutable);
        }

        var expectedDirEntry = expectedEntries[directoryIndex];
        var actualDirEntry = actualListing.Entries[directoryIndex];
        Assert.Equal(FileOrDirectory.FSTypeOneofCase.Directory, actualDirEntry.FSTypeCase);
        Assert.Equal(expectedDirEntry.Name, actualDirEntry.Name);
        Assert.Equal(expectedDirEntry.FullPath, actualDirEntry.FullPath);
        Assert.Equal(expectedDirEntry.LastWriteTime, actualDirEntry.LastWriteTime);
    }

    private static void AssertDiskEntriesMatch(
        IReadOnlyList<FileOrDirectory> expectedEntries,
        IReadOnlyList<FileOrDirectory> actualEntries,
        int[] indices)
    {
        foreach (var idx in indices)
        {
            var expected = expectedEntries[idx];
            var actual = actualEntries[idx];
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.FullPath, actual.FullPath);
            Assert.Equal(expected.LastWriteTime, actual.LastWriteTime);
            Assert.Equal(expected.File.SizeBytes, actual.File.SizeBytes);
            Assert.Equal(expected.File.IsExecutable, actual.File.IsExecutable);
        }
    }

    [Fact]
    public void FileViewModel_LazyFormattingAndFileColumnSorter_PreserveExactOrderingAndValues()
    {
        var t1 = Timestamp.FromDateTime(new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc));
        var t2 = Timestamp.FromDateTime(new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc));
        var t3 = Timestamp.FromDateTime(new DateTime(2026, 11, 1, 9, 30, 0, DateTimeKind.Utc));

        var parent = new ParentDirectoryFileViewModel(new FileOrDirectory
        {
            Name = "..",
            FullPath = "/",
            LastWriteTime = t1,
            Directory = new CrabCommander.Directory(),
        });

        var entries = new List<FileViewModel>
        {
            new(new FileOrDirectory { Name = "zebra.md", FullPath = "/w/zebra.md", LastWriteTime = t1, File = new PlainFile { SizeBytes = 500 } }),
            parent,
            new(new FileOrDirectory { Name = "src", FullPath = "/w/src", LastWriteTime = t2, Directory = new CrabCommander.Directory() }),
            new(new FileOrDirectory { Name = "docs", FullPath = "/w/docs", LastWriteTime = t3, Directory = new CrabCommander.Directory() }),
            new(new FileOrDirectory { Name = "alpha.CS", FullPath = "/w/alpha.CS", LastWriteTime = t3, File = new PlainFile { SizeBytes = 2_048 } }),
            new(new FileOrDirectory { Name = "beta.png", FullPath = "/w/beta.png", LastWriteTime = t2, File = new PlainFile { SizeBytes = 12_000 } }),
        };

        // Repeated reads of lazily cached properties return identical strings.
        var alpha = entries[4];
        Assert.Equal("CS", alpha.Extension);
        Assert.Same(alpha.Extension, alpha.Extension);
        Assert.Equal("2 KB", alpha.Size);
        Assert.Same(alpha.Size, alpha.Size);
        Assert.Equal("500 B", entries[0].Size);
        Assert.Equal("11.7 KB", entries[5].Size);
        Assert.Same(alpha.LastWriteTime, alpha.LastWriteTime);
        Assert.Equal("Code", alpha.TypeName);
        Assert.Equal("<DIR>", entries[2].Size);
        Assert.Equal(string.Empty, entries[2].Extension);
        Assert.Equal("Folder", entries[2].TypeName);

        // Sort by Name Ascending -> parent first, then dirs, then files.
        var byNameAsc = FileColumnSorter.Sort(entries, new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending), FileColumns.AllBuiltIn);
        Assert.Equal(["..", "docs", "src", "alpha.CS", "beta.png", "zebra.md"], byNameAsc.Select(e => e.Name));

        // Sort by Size Descending -> parent first, dirs first (alpha tie-break), then largest file first.
        var bySizeDesc = FileColumnSorter.Sort(entries, new TabSortSpec(FileColumnIds.Size, SortDirection.Descending), FileColumns.AllBuiltIn);
        Assert.Equal(["..", "docs", "src", "beta.png", "alpha.CS", "zebra.md"], bySizeDesc.Select(e => e.Name));

        // Sort by Modified Descending -> parent first, dirs first, then newest file first.
        var byModDesc = FileColumnSorter.Sort(entries, new TabSortSpec(FileColumnIds.Modified, SortDirection.Descending), FileColumns.AllBuiltIn);
        Assert.Equal(["..", "docs", "src", "alpha.CS", "beta.png", "zebra.md"], byModDesc.Select(e => e.Name));

        // Sort by Extension Ascending -> cs, md, png.
        var byExtAsc = FileColumnSorter.Sort(entries, new TabSortSpec(FileColumnIds.Extension, SortDirection.Ascending), FileColumns.AllBuiltIn);
        Assert.Equal(["..", "docs", "src", "alpha.CS", "zebra.md", "beta.png"], byExtAsc.Select(e => e.Name));

        // Sort by Type Ascending -> Code, Document, Image.
        var byTypeAsc = FileColumnSorter.Sort(entries, new TabSortSpec(FileColumnIds.Type, SortDirection.Ascending), FileColumns.AllBuiltIn);
        Assert.Equal(["..", "docs", "src", "alpha.CS", "zebra.md", "beta.png"], byTypeAsc.Select(e => e.Name));
    }

    [Fact]
    public void LocalFileProvider_ConvertFileSystemEntryAndSafeMetadata_GuardCorruptAndInaccessibleValues()
    {
        var dir = Path.Combine(_tempRoot, "win-entry-check");
        var subDir = Path.Combine(dir, "subdir");
        System.IO.Directory.CreateDirectory(subDir);
        var exeFile = Path.Combine(dir, "tool.EXE");
        var txtFile = Path.Combine(dir, "notes.txt");
        File.WriteAllBytes(exeFile, new byte[128]);
        File.WriteAllBytes(txtFile, new byte[256]);

        var enumerable = new FileSystemEnumerable<FileOrDirectory>(
            dir,
            (ref FileSystemEntry entry) => LocalFileProvider.ConvertFileSystemEntry(ref entry),
            new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });

        var entries = enumerable.ToDictionary(e => e.Name, StringComparer.Ordinal);
        Assert.Equal(3, entries.Count);
        Assert.Equal(FileOrDirectory.FSTypeOneofCase.Directory, entries["subdir"].FSTypeCase);
        Assert.Equal(subDir, entries["subdir"].FullPath);
        Assert.Equal(128, entries["tool.EXE"].File.SizeBytes);
        Assert.True(entries["tool.EXE"].File.IsExecutable);
        Assert.Equal(256, entries["notes.txt"].File.SizeBytes);
        Assert.False(entries["notes.txt"].File.IsExecutable);
        Assert.True(entries["notes.txt"].LastWriteTime.Seconds > 0);

        // DateTime / DateTimeOffset normalization and fallback guards.
        var epoch = Timestamp.FromDateTime(DateTime.UnixEpoch);
        Assert.Equal(Timestamp.FromDateTime(new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc)),
            LocalFileProvider.ToSafeTimestamp(new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Unspecified)));
        Assert.Equal(Timestamp.FromDateTime(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc)),
            LocalFileProvider.ToSafeTimestamp(DateTime.MinValue));
        Assert.Equal(Timestamp.FromDateTime(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)),
            LocalFileProvider.ToSafeTimestamp(DateTime.MaxValue));
        Assert.Equal(Timestamp.FromDateTimeOffset(DateTimeOffset.MinValue),
            LocalFileProvider.ToSafeTimestamp(DateTimeOffset.MinValue));

        Assert.Equal(epoch, LocalFileProvider.ReadSafeLastWriteTimestamp(() => throw new ArgumentOutOfRangeException("mtime")));
        Assert.Equal(epoch, LocalFileProvider.ReadSafeLastWriteTimestamp(() => throw new ArgumentException("kind")));
        Assert.Equal(epoch, LocalFileProvider.ReadSafeLastWriteTimestamp(() => throw new IOException("io")));
        Assert.Equal(epoch, LocalFileProvider.ReadSafeLastWriteTimestamp(() => throw new UnauthorizedAccessException("denied")));

        // Verify fallback timestamps are distinct instances rather than a shared mutable static.
        var fallbackA = LocalFileProvider.ReadSafeLastWriteTimestamp(() => throw new IOException("io"));
        var fallbackB = LocalFileProvider.ReadSafeLastWriteTimestamp(() => throw new IOException("io"));
        Assert.NotSame(fallbackA, fallbackB);

        Assert.Equal(0, LocalFileProvider.ReadSafeFileLength(() => -42));
        Assert.Equal(0, LocalFileProvider.ReadSafeFileLength(() => throw new IOException("io")));
        Assert.Equal(0, LocalFileProvider.ReadSafeFileLength(() => throw new UnauthorizedAccessException("denied")));
        Assert.Equal(4096, LocalFileProvider.ReadSafeFileLength(() => 4096));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static Task<WebApplication> StartInProcessUdsMtlsServerAsync(
        string socketPath,
        EphemeralCertificateSet certs,
        IFileProvider provider)
    {
        return StartMtlsCoreAsync(
            certs,
            (options, configureHttps) => options.ListenUnixSocket(socketPath, listenOptions =>
            {
                listenOptions.Protocols = HttpProtocols.Http2;
                listenOptions.UseHttps(configureHttps);
            }),
            services => services.AddSingleton(provider),
            app => app.MapGrpcService<FileGrpcServer>());
    }

    private static async Task<(WebApplication App, int Port)> StartInProcessTcpMtlsServerAsync(
        EphemeralCertificateSet certs,
        IFileProvider provider)
    {
        var app = await StartMtlsCoreAsync(
            certs,
            (options, configureHttps) => options.Listen(IPAddress.Loopback, 0, listenOptions =>
            {
                listenOptions.Protocols = HttpProtocols.Http2;
                listenOptions.UseHttps(configureHttps);
            }),
            services => services.AddSingleton(provider),
            webApp => webApp.MapGrpcService<FileGrpcServer>());

        try
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            var listenAddress = addresses.Single();
            return (app, new Uri(listenAddress).Port);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static async Task<WebApplication> StartMtlsCoreAsync(
        EphemeralCertificateSet certs,
        Action<KestrelServerOptions, Action<HttpsConnectionAdapterOptions>> configureListener,
        Action<IServiceCollection> configureServices,
        Action<WebApplication> mapEndpoints)
    {
        using var clientCert = EphemeralCertificateSet.LoadCertificate(certs.ClientCertificatePem);
        var expectedClientPin = PeerCertificateValidation.ComputeSubjectPublicKeyInfoPin(clientCert);
        var serverCert = EphemeralCertificateSet.LoadServerCertificate(certs.ServerCertificatePem, certs.ServerPrivateKeyPem);
        var registeredForDisposal = false;

        try
        {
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
            configureServices(builder.Services);
            builder.Logging.ClearProviders();

            builder.WebHost.ConfigureKestrel(options =>
            {
                configureListener(options, httpsOptions =>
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

            var app = builder.Build();
            try
            {
                mapEndpoints(app);
                await app.StartAsync();
                app.Lifetime.ApplicationStopped.Register(serverCert.Dispose);
                registeredForDisposal = true;
                return app;
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }
        catch
        {
            if (!registeredForDisposal)
            {
                serverCert.Dispose();
            }

            throw;
        }
    }

    private static GrpcChannel CreateUdsMtlsChannel(string socketPath, EphemeralCertificateSet certs)
    {
        var factory = new UnixDomainSocketsConnectionFactory(new UnixDomainSocketEndPoint(socketPath));
        var handler = ChannelHelper.CreateTlsHandler(certs);
        handler.ConnectCallback = factory.ConnectAsync;
        return GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions
        {
            HttpHandler = handler,
            MaxReceiveMessageSize = ChannelHelper.DefaultMaxReceiveMessageSize,
            CompressionProviders = ChannelHelper.CreateCompressionProviders(),
        });
    }

    private sealed class StaticListingProvider(string fullPath, string? parentPath, List<FileOrDirectory> entries)
        : FakeFileProvider([])
    {
        public override Task<DirectoryListing> GetDirectoryListing(string requestedPath)
            => Task.FromResult(new DirectoryListing(fullPath, parentPath, entries));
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
