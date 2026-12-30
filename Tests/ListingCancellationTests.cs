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
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.UI.ViewModels;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CrabCommander.Tests;

public class ListingCancellationTests : IDisposable
{
    private readonly string _tempRoot;

    public ListingCancellationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CrabCommander.ListingCancel.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_tempRoot))
            {
                System.IO.Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task IFileProvider_DefaultOverloads_HonorPreCancelledTokenAndDelegateOtherwise()
    {
        IFileProvider provider = new RecordingDefaultInterfaceProvider();
        var recording = (RecordingDefaultInterfaceProvider)provider;

        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDirectoryListing("/some/dir", cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDefaultPath(cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDrives(cancelledCts.Token));

        Assert.Equal(0, recording.GetFilesCalls);
        Assert.Equal(0, recording.GetDefaultPathCalls);
        Assert.Equal(0, recording.GetDrivesCalls);

        var listing = await provider.GetDirectoryListing("/some/dir", CancellationToken.None);
        var defaultPath = await provider.GetDefaultPath(CancellationToken.None);
        var drives = await provider.GetDrives(CancellationToken.None);

        Assert.Equal(1, recording.GetFilesCalls);
        Assert.Equal(1, recording.GetDefaultPathCalls);
        Assert.Equal(1, recording.GetDrivesCalls);
        Assert.Equal("/some/dir", listing.FullPath);
        Assert.Single(listing.Entries);
        Assert.Equal("/default/dir", defaultPath);
        Assert.Single(drives);
    }

    [Fact]
    public async Task FakeFileProvider_CancellationOverloads_HonorCancellationAndKeepSubclassOverrides()
    {
        var provider = new RecordingFakeSubclass();

        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDirectoryListing("/work", cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDefaultPath(cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDrives(cancelledCts.Token));
        Assert.Equal(0, provider.GetFilesCalls);

        var listing = await provider.GetDirectoryListing("/work", CancellationToken.None);
        Assert.Equal(1, provider.GetFilesCalls);
        Assert.Equal("from-override.txt", Assert.Single(listing.Entries).Name);
    }

    [Fact]
    public async Task InMemoryFileProvider_PreCancelledTokens_ThrowOperationCanceledException()
    {
        var provider = new InMemoryFileProvider(yamlFilePath: Path.Combine(_tempRoot, "nonexistent.yaml"));
        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDirectoryListing("/", cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDefaultPath(cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDrives(cancelledCts.Token));
    }

    [Fact]
    public async Task LocalFileProvider_PreCancelledAndInFlightCancellation_CancelCleanly()
    {
        var dir = Path.Combine(_tempRoot, "local-dir");
        System.IO.Directory.CreateDirectory(dir);
        for (var i = 0; i < 200; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, $"file_{i:D3}.txt"), "x");
        }

        var provider = new LocalFileProvider();
        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDirectoryListing(dir, cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDefaultPath(cancelledCts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetDrives(cancelledCts.Token));

        var okListing = await provider.GetDirectoryListing(dir, CancellationToken.None);
        Assert.Equal(200, okListing.Entries.Count);

        // Concurrent in-flight cancellation: create a larger directory and cancel immediately.
        var largeDir = Path.Combine(_tempRoot, "large-local-dir");
        System.IO.Directory.CreateDirectory(largeDir);
        for (var i = 0; i < 2_500; i++)
        {
            using (File.Create(Path.Combine(largeDir, $"item_{i:D4}.dat"))) { }
        }

        using var inFlightCts = new CancellationTokenSource();
        var task = provider.GetDirectoryListing(largeDir, inFlightCts.Token);
        inFlightCts.Cancel();

        try
        {
            var result = await task;
            // If enumeration completed before the cancel signal was observed, the result must still be complete.
            Assert.Equal(2_500, result.Entries.Count);
        }
        catch (OperationCanceledException)
        {
            // Expected clean cancellation path.
        }
    }

    [ServerHostFact(Timeout = 30000)]
    public async Task FileGrpcClientAndServer_OverRealUdsMtls_CancelCleanlyWithoutHangingOrCrashingServer()
    {
        var socketDir = ChannelHelper.ChooseSocketDirectory(
            Path.GetTempPath(),
            OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp",
            $"cc-cancel-{Guid.NewGuid():N}"[..20]);
        System.IO.Directory.CreateDirectory(socketDir);
        var socketPath = Path.Combine(socketDir, "s.sock");
        var blockingProvider = new BlockingListingProvider();

        try
        {
            using var certs = EphemeralCertificateSet.Generate();
            await using var app = await StartInProcessUdsMtlsServerAsync(socketPath, certs, blockingProvider);
            using var channel = CreateUdsMtlsChannel(socketPath, certs);
            using var client = new FileGrpcClient(channel, $"in-process UDS '{socketPath}'");
            await client.Connect(TimeSpan.FromSeconds(10));

            // 1. Pre-cancelled tokens never invoke the server provider and throw OperationCanceledException.
            using (var preCancelled = new CancellationTokenSource())
            {
                await preCancelled.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => client.GetDirectoryListing("/blocked", preCancelled.Token));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => client.GetDefaultPath(preCancelled.Token));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => client.GetDrives(preCancelled.Token));
            }
            Assert.Equal(0, blockingProvider.ListingStartedCount);
            Assert.Equal(0, blockingProvider.DefaultPathStartedCount);
            Assert.Equal(0, blockingProvider.DrivesStartedCount);

            // 2. In-flight GetDirectoryListing cancellation propagates to server and throws OperationCanceledException.
            blockingProvider.HoldListing = true;
            using (var listCts = new CancellationTokenSource())
            {
                var listTask = client.GetDirectoryListing("/slow-dir", listCts.Token);
                await blockingProvider.ListingEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                listCts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listTask.WaitAsync(TimeSpan.FromSeconds(5)));
                await blockingProvider.ListingCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            blockingProvider.HoldListing = false;

            // 3. In-flight GetDefaultPath cancellation propagates to server and throws OperationCanceledException.
            blockingProvider.HoldDefaultPath = true;
            using (var defaultCts = new CancellationTokenSource())
            {
                var defaultTask = client.GetDefaultPath(defaultCts.Token);
                await blockingProvider.DefaultPathEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                defaultCts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => defaultTask.WaitAsync(TimeSpan.FromSeconds(5)));
                await blockingProvider.DefaultPathCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            blockingProvider.HoldDefaultPath = false;

            // 4. In-flight GetDrives cancellation propagates to server and throws OperationCanceledException.
            blockingProvider.HoldDrives = true;
            using (var drivesCts = new CancellationTokenSource())
            {
                var drivesTask = client.GetDrives(drivesCts.Token);
                await blockingProvider.DrivesEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                drivesCts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drivesTask.WaitAsync(TimeSpan.FromSeconds(5)));
                await blockingProvider.DrivesCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            blockingProvider.HoldDrives = false;

            // 5. Server and client remain healthy after all three cancellations.
            var okListing = await client.GetDirectoryListing("/healthy", CancellationToken.None);
            Assert.Equal("/healthy", okListing.FullPath);
            Assert.Equal("ok.txt", Assert.Single(okListing.Entries).Name);
            Assert.Equal("/healthy-default", await client.GetDefaultPath(CancellationToken.None));
            Assert.Single(await client.GetDrives(CancellationToken.None));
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
            catch
            {
            }
        }
    }

    [Fact]
    public async Task DrivePickerViewModel_CloseAndReopen_CancelInFlightGetDrivesAndIgnoreStaleResults()
    {
        var provider = new QueuedDrivesProvider();
        using var main = new MainViewModel(provider, System.Reactive.Disposables.Disposable.Empty, new DialogService(), null, null, alreadyConnected: true);
        var picker = new DrivePickerViewModel(() => provider);

        // First open starts GetDrives(ct1); Close() cancels ct1 and prevents late completion from populating items.
        var firstCall = provider.EnqueuePendingCall();
        var openTask1 = picker.OpenAsync(main.Left, "Left");
        await firstCall.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(picker.IsOpen);
        Assert.True(picker.IsLoading);

        picker.Close();
        Assert.False(picker.IsOpen);
        Assert.False(picker.IsLoading);
        Assert.True(firstCall.Token.IsCancellationRequested);

        // Even if the cancelled call tries to return stale drives, Close() keeps picker closed and empty.
        firstCall.Completion.TrySetResult([new DriveVolume("/", "/", "Stale", "Fixed", null, null, true)]);
        await openTask1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(picker.IsOpen);
        Assert.Empty(picker.Items);
        Assert.False(picker.HasError);

        // Re-opening while an earlier GetDrives(ct2) is pending cancels ct2 and keeps only the newer call's drives.
        var secondCall = provider.EnqueuePendingCall();
        var openTask2 = picker.OpenAsync(main.Left, "Left");
        await secondCall.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var thirdCall = provider.EnqueuePendingCall();
        var openTask3 = picker.OpenAsync(main.Right, "Right");
        await thirdCall.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(secondCall.Token.IsCancellationRequested);
        Assert.False(thirdCall.Token.IsCancellationRequested);
        Assert.True(picker.IsLoading);

        secondCall.Completion.TrySetResult([new DriveVolume("/old", "/old", "Old", "Fixed", null, null, true)]);
        await openTask2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(picker.IsLoading);
        Assert.Empty(picker.Items);

        thirdCall.Completion.TrySetResult([new DriveVolume("/fresh", "/fresh", "Fresh", "Fixed", null, null, true)]);
        await openTask3.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(picker.IsLoading);
        Assert.False(picker.HasError);
        var item = Assert.Single(picker.Items);
        Assert.Equal("/fresh", item.RootPath);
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

    private sealed class RecordingDefaultInterfaceProvider : IFileProvider
    {
        public int GetFilesCalls { get; private set; }
        public int GetDefaultPathCalls { get; private set; }
        public int GetDrivesCalls { get; private set; }

        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        {
            GetFilesCalls++;
            return Task.FromResult<IEnumerable<FileOrDirectory>>([
                new FileOrDirectory
                {
                    Name = "entry.txt",
                    FullPath = $"{fullPath.TrimEnd('/')}/entry.txt",
                    LastWriteTime = Timestamp.FromDateTime(DateTime.UnixEpoch),
                    File = new PlainFile { SizeBytes = 12 },
                },
            ]);
        }

        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public string GetDefaultPathSync() => "/default/dir";

        public Task<string> GetDefaultPath()
        {
            GetDefaultPathCalls++;
            return Task.FromResult("/default/dir");
        }

        public Task Connect() => Task.CompletedTask;

        public Task<IReadOnlyList<DriveVolume>> GetDrives()
        {
            GetDrivesCalls++;
            return Task.FromResult<IReadOnlyList<DriveVolume>>([
                new DriveVolume("/", "/", "Root", "Fixed", null, null, true),
            ]);
        }

        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingFakeSubclass : FakeFileProvider
    {
        public RecordingFakeSubclass() : base([]) { }
        public int GetFilesCalls { get; private set; }

        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        {
            GetFilesCalls++;
            return Task.FromResult<IEnumerable<FileOrDirectory>>([
                new FileOrDirectory
                {
                    Name = "from-override.txt",
                    FullPath = $"{fullPath.TrimEnd('/')}/from-override.txt",
                    LastWriteTime = Timestamp.FromDateTime(DateTime.UnixEpoch),
                    File = new PlainFile { SizeBytes = 1 },
                },
            ]);
        }
    }

    private sealed class BlockingListingProvider : FakeFileProvider
    {
        public BlockingListingProvider() : base([]) { }
        public bool HoldListing { get; set; }
        public bool HoldDefaultPath { get; set; }
        public bool HoldDrives { get; set; }

        public int ListingStartedCount;
        public int DefaultPathStartedCount;
        public int DrivesStartedCount;

        public TaskCompletionSource ListingEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ListingCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DefaultPathEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DefaultPathCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DrivesEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DrivesCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref ListingStartedCount);
            cancellationToken.ThrowIfCancellationRequested();

            if (HoldListing)
            {
                ListingEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    ListingCancelled.TrySetResult();
                    throw;
                }
            }

            return new DirectoryListing(
                fullPath,
                FileSystemPath.GetParentDirectory(fullPath),
                [
                    new FileOrDirectory
                    {
                        Name = "ok.txt",
                        FullPath = $"{fullPath.TrimEnd('/')}/ok.txt",
                        LastWriteTime = Timestamp.FromDateTime(DateTime.UnixEpoch),
                        File = new PlainFile { SizeBytes = 5 },
                    },
                ]);
        }

        public override async Task<string> GetDefaultPath(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref DefaultPathStartedCount);
            cancellationToken.ThrowIfCancellationRequested();

            if (HoldDefaultPath)
            {
                DefaultPathEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    DefaultPathCancelled.TrySetResult();
                    throw;
                }
            }

            return "/healthy-default";
        }

        public override async Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref DrivesStartedCount);
            cancellationToken.ThrowIfCancellationRequested();

            if (HoldDrives)
            {
                DrivesEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    DrivesCancelled.TrySetResult();
                    throw;
                }
            }

            return [new DriveVolume("/", "/", "Healthy", "Fixed", null, null, true)];
        }
    }

    private sealed class QueuedDrivesProvider : FakeFileProvider
    {
        public QueuedDrivesProvider() : base([]) { }
        public sealed class PendingCall
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<IReadOnlyList<DriveVolume>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token { get; set; }
        }

        private readonly Queue<PendingCall> _pending = new();

        public PendingCall EnqueuePendingCall()
        {
            var call = new PendingCall();
            _pending.Enqueue(call);
            return call;
        }

        public override Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_pending.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<DriveVolume>>([]);
            }

            var call = _pending.Dequeue();
            call.Token = cancellationToken;
            call.Entered.TrySetResult();
            return call.Completion.Task;
        }
    }
}

[Collection(UdsServerCollection.Name)]
public sealed class RealUdsServerListingCancellationTests : IDisposable
{
    private readonly string _dir;

    public RealUdsServerListingCancellationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"CrabCommander.RealUdsCancel.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "sample.txt"), "hello");
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_dir))
            {
                System.IO.Directory.Delete(_dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [ServerHostFact(Timeout = 60000)]
    public async Task RealLocalUdsServer_PreCancelledListingAndPostCancelHealthyRead()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates, server);
        await client.Connect();

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetDirectoryListing(_dir, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetDefaultPath(cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetDrives(cancelled.Token));

        var listing = await client.GetDirectoryListing(_dir, CancellationToken.None);
        Assert.Equal("sample.txt", Assert.Single(listing.Entries).Name);
    }
}
