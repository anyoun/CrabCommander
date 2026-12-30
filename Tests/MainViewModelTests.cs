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

using System.Reactive.Disposables;
using CrabCommander.Common;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.UI.ViewModels;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;

namespace CrabCommander.Tests;

/// <summary>
/// The F5/F6 plumbing: which pane's items go where, and what reaches the provider. The dialog is
/// not raised here (that needs a running Avalonia application), so only the no-selection path and
/// the batch call itself are covered.
/// </summary>
public class MainViewModelTests
{
    /// <summary>No settings database and no theme directory in tests: the built-in theme is used.</summary>
    private static MainViewModel CreateViewModel(FakeFileProvider provider)
        => new(provider, Disposable.Empty, new DialogService(), settingsService: null, themeCatalog: null);

    [Fact]
    public void CopyFiles_NoSelection_DoesNotCallTheProvider()
    {
        var provider = new FakeFileProvider([]);
        using var vm = CreateViewModel(provider);
        vm.Left.Initialize();
        vm.Right.Initialize();

        vm.CopyFiles();

        Assert.Empty(provider.Transfers);
    }

    [Fact]
    public void MoveFiles_NoSelection_DoesNotCallTheProvider()
    {
        var provider = new FakeFileProvider([]);
        using var vm = CreateViewModel(provider);
        vm.Left.Initialize();
        vm.Right.Initialize();

        vm.MoveFiles();

        Assert.Empty(provider.Transfers);
    }

    [Fact]
    public void F5AndF6_AreBoundToTheirCommands()
    {
        var provider = new FakeFileProvider([]);
        using var vm = CreateViewModel(provider);

        Assert.NotNull(vm.CopyFilesCommand);
        Assert.NotNull(vm.MoveFilesCommand);
        Assert.NotSame(vm.CopyFilesCommand, vm.MoveFilesCommand);
    }

    [Fact]
    public async Task Transfer_HandsTheBatchAndTheChosenPolicyToTheProvider()
    {
        var provider = new FakeFileProvider([]);
        using var vm = CreateViewModel(provider);
        var target = vm.Right;

        await vm.Left.Transfer(
            target,
            TransferKind.Move,
            "/destination",
            TransferCollisionPolicy.Overwrite,
            ["/one.txt", "/two.txt"]);

        var request = Assert.Single(provider.Transfers);
        Assert.Equal(new[] { "/one.txt", "/two.txt" }, request.SourcePaths);
        Assert.Equal("/destination", request.TargetDirectory);
        Assert.Equal(TransferKind.Move, request.Kind);
        Assert.Equal(TransferCollisionPolicy.Overwrite, request.Collision);
        Assert.Contains("Moved 2 file(s)", vm.Left.TransferStatus);
        Assert.False(vm.Left.IsTransferring);
    }

    [Fact]
    public async Task Transfer_WhenTheProviderSkipsAnItem_SaysSoInTheStatusLine()
    {
        var provider = new SkippingFileProvider();
        using var vm = CreateViewModel(provider);

        await vm.Left.Transfer(vm.Right, TransferKind.Copy, "/destination", TransferCollisionPolicy.Skip, ["/one.txt"]);

        Assert.Contains("Skipped 1 existing item(s)", vm.Left.TransferStatus);
        Assert.Contains("one.txt", vm.Left.TransferStatus);
    }

    [Fact]
    public void ConnectionCrypto_PopulatesStubPropertiesFromServerHandle()
    {
        var provider = new FakeFileProvider([]);
        var snapshot = ConnectionCryptoSnapshot.Create(
            isRemote: true,
            new TlsNegotiatedCryptoInfo(
                TransportKind: "TCP (mTLS over SSH tunnel)",
                Protocol: "TLS 1.3",
                CipherSuite: "TLS_AES_256_GCM_SHA384",
                CertificateAlgorithm: EphemeralCertificateAlgorithm.EcdsaP384,
                CertificatePinAlgorithm: "SHA-384 SPKI",
                KeyExchangeSummary: "AppleCrypto ECDHE",
                IsKeyExchangePostQuantum: false),
            new SshNegotiatedCryptoInfo(
                KeyExchangeAlgorithm: "curve25519-sha256",
                HostKeyAlgorithm: "ssh-ed25519",
                ClientEncryption: "aes256-gcm@openssh.com",
                ServerEncryption: "aes256-gcm@openssh.com",
                ClientHmac: "implicit",
                ServerHmac: "implicit"));
        using var handle = new StubCryptoServerHandle(snapshot);
        using var vm = new MainViewModel(provider, handle, new DialogService(), settingsService: null, themeCatalog: null);

        Assert.True(vm.IsNonPqcConnection);
        Assert.Equal("Non-PQC", vm.ConnectionCryptoSummary);
        Assert.Equal(snapshot, vm.ConnectionCrypto);
        Assert.Contains("ECDSA P-384", vm.ConnectionCryptoDetails, StringComparison.Ordinal);
        Assert.Contains("curve25519-sha256", vm.ConnectionCryptoDetails, StringComparison.Ordinal);
    }

    private sealed class StubCryptoServerHandle(ConnectionCryptoSnapshot snapshot) : IServerCryptoInfo, IDisposable
    {
        public ConnectionCryptoSnapshot GetCryptoSnapshot(string? negotiatedTlsProtocol = null, string? negotiatedTlsCipherSuite = null) => snapshot;
        public void Dispose() { }
    }

    [Fact]
    public async Task Transfer_WhenTheProviderStopsOnAnItem_NamesItInTheStatusLine()
    {
        var provider = new FailingFileProvider();
        using var vm = CreateViewModel(provider);

        await vm.Left.Transfer(
            vm.Right,
            TransferKind.Copy,
            "/destination",
            TransferCollisionPolicy.Skip,
            ["/one.txt", "/two.txt"]);

        Assert.Contains("Stopped the copy on two.txt", vm.Left.TransferStatus);
        Assert.Contains("No space left on device", vm.Left.TransferStatus);
        Assert.Contains("(1 of 2 file(s) done)", vm.Left.TransferStatus);
        Assert.False(vm.Left.IsTransferring);
    }

    [Fact]
    public async Task Transfer_ConcurrentProgressReports_NeverOverwriteFinalStatus()
    {
        for (var iteration = 0; iteration < 25; iteration++)
        {
            var provider = new ProgressReportingFileProvider();
            using var vm = CreateViewModel(provider);

            await vm.Left.Transfer(
                vm.Right,
                TransferKind.Move,
                "/destination",
                TransferCollisionPolicy.Overwrite,
                ["/one.txt", "/two.txt"]);

            Assert.Contains("Moved 2 file(s)", vm.Left.TransferStatus);
            Assert.False(vm.Left.IsTransferring);
        }
    }

    [Fact]
    public async Task DeleteItemsAsync_ConcurrentProgressReports_NeverOverwriteFinalStatus()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));

        for (var iteration = 0; iteration < 25; iteration++)
        {
            FileOrDirectory[] entries =
            [
                new FileOrDirectory
                {
                    Name = "one.txt",
                    FullPath = "/workspace/one.txt",
                    LastWriteTime = now,
                    File = new PlainFile { SizeBytes = 64 },
                },
                new FileOrDirectory
                {
                    Name = "two.txt",
                    FullPath = "/workspace/two.txt",
                    LastWriteTime = now,
                    File = new PlainFile { SizeBytes = 64 },
                },
            ];

            var provider = new ProgressReportingFileProvider(entries);
            using var vm = CreateViewModel(provider);
            vm.Left.SetListing("/workspace", entries, parentPath: "/");
            var items = vm.Left.Files.Where(f => f is not ParentDirectoryFileViewModel).ToList();

            var deleted = await vm.Left.DeleteItemsAsync(items, useTrash: false);
            await Task.Yield();

            Assert.True(deleted);
            Assert.Contains("Deleted 2 file(s)", vm.Left.TransferStatus);
            Assert.False(vm.Left.IsTransferring);
        }
    }

    private sealed class ProgressReportingFileProvider(IEnumerable<FileOrDirectory>? entries = null)
        : FakeFileProvider(entries ?? [])
    {
        public override Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Transfers.Add(request);
            progress?.Report(new TransferProgress
            {
                FilesTotal = request.SourcePaths.Count,
                FilesDone = request.SourcePaths.Count,
                CurrentPath = request.SourcePaths[^1],
            });
            return Task.FromResult(new TransferResult
            {
                FilesTotal = request.SourcePaths.Count,
                FilesTransferred = request.SourcePaths.Count,
                BytesTransferred = 128,
            });
        }

        public override Task<DeleteResult> DeleteFiles(
            DeleteRequest request,
            IProgress<DeleteProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            DeleteRequests.Add(request);
            progress?.Report(new DeleteProgress
            {
                ItemsTotal = request.FullPaths.Count,
                ItemsDone = request.FullPaths.Count,
                CurrentPath = request.FullPaths[^1],
                Completed = false,
            });
            return Task.FromResult(new DeleteResult
            {
                FilesDeleted = request.FullPaths.Count,
                DirectoriesDeleted = 0,
                BytesDeleted = 128,
                ItemsTotal = request.FullPaths.Count,
                UsedTrash = request.UseTrash,
                DeletedRootPaths = request.FullPaths.ToList(),
            });
        }
    }

    [Fact]
    public void HandleConnectionResult_DoesNotOverwriteExistingListingOrActiveInlineSearch()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc));
        var provider = new FakeFileProvider([]);
        var vm = CreateViewModel(provider);

        try
        {
            vm.Left.SetListing(
                "/workspace/project",
                [
                    new FileOrDirectory
                    {
                        Name = "Program.cs",
                        FullPath = "/workspace/project/Program.cs",
                        LastWriteTime = now,
                        File = new PlainFile { SizeBytes = 64 },
                    }
                ],
                parentPath: "/workspace");
            vm.Right.OpenOrFocusInlineSearch(seedContentPrefix: false);

            // Simulate a late Connect().ContinueWithOnUi arrival after explicit pane setup.
            vm.HandleConnectionResult(Task.CompletedTask);

            Assert.Equal("/workspace/project", vm.Left.CurrentPath);
            Assert.Contains(vm.Left.Files, f => f.Name == "Program.cs");
            Assert.True(vm.Right.IsInlineSearchMode);
        }
        finally
        {
            vm.Dispose();
        }

        // Calling HandleConnectionResult after disposal must be a safe no-op.
        vm.HandleConnectionResult(Task.CompletedTask);
    }

    /// <summary>A provider whose batch stops on the second item, to exercise the failure wording.</summary>
    private sealed class FailingFileProvider : FakeFileProvider
    {
        public FailingFileProvider() : base([]) { }

        public override Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Transfers.Add(request);
            return Task.FromResult(new TransferResult
            {
                FilesTotal = 2,
                FilesTransferred = 1,
                BytesTransferred = 3,
                Failures = [new TransferFailure("/two.txt", "/destination/two.txt", "No space left on device")],
            });
        }
    }

    /// <summary>A provider that reports one skipped item, to exercise the summary wording.</summary>
    private sealed class SkippingFileProvider : FakeFileProvider
    {
        public SkippingFileProvider() : base([]) { }

        public override Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Transfers.Add(request);
            return Task.FromResult(new TransferResult
            {
                FilesTotal = request.SourcePaths.Count,
                Skipped = 1,
                SkippedPaths = request.SourcePaths,
            });
        }
    }
}
