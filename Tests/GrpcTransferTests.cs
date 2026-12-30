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
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using Xunit;

// The generated protocol types live in the CrabCommander namespace and include a Directory
// message, which shadows System.IO.Directory, so the class is spelled out here.

namespace CrabCommander.Tests;

/// <summary>
/// The streaming transfer over the real transport: the same batch goes through the gRPC server to
/// the local provider and back, so the wire contract, the collision policy and the progress stream
/// are covered end to end rather than only in process.
/// </summary>
[Collection(UdsServerCollection.Name)]
public class GrpcTransferTests : IDisposable
{
    private readonly string _root;

    public GrpcTransferTests()
    {
        _root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        System.IO.Directory.CreateDirectory(_root);
    }

    private string Dir(string name)
    {
        var path = Path.Combine(_root, name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    private static TransferRequest Request(
        IEnumerable<string> sources,
        string target,
        TransferKind kind = TransferKind.Copy,
        TransferCollisionPolicy collision = TransferCollisionPolicy.Skip)
        => new()
        {
            SourcePaths = sources.ToList(),
            TargetDirectory = target,
            Kind = kind,
            Collision = collision,
        };

    [ServerHostFact(Timeout = 90000)]
    public async Task Uds_CopyBatch_CopiesEveryFileAndStreamsProgress()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var source = Dir("source");
        var target = Dir("target");
        var one = Path.Combine(source, "one.txt");
        var two = Path.Combine(source, "two.txt");
        await File.WriteAllTextAsync(one, "one");
        await File.WriteAllTextAsync(two, "two");
        var collector = new ProgressCollector();

        var result = await client.TransferFiles(Request(new[] { one, two }, target), collector);

        Assert.Equal(2, result.FilesTransferred);
        Assert.Equal(2, result.FilesTotal);
        Assert.Equal(6, result.BytesTransferred);
        Assert.False(result.Cancelled);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(target, "one.txt")));
        Assert.Equal("two", await File.ReadAllTextAsync(Path.Combine(target, "two.txt")));

        // The server streams one message per finished item and closes with the summary.
        Assert.NotEmpty(collector.Reports);
        Assert.True(collector.Reports[^1].Completed);
        Assert.Equal(2, collector.Reports[^1].FilesDone);
        Assert.Contains(collector.Reports, report => report.CurrentPath.EndsWith("one.txt", StringComparison.Ordinal));
        Assert.All(collector.Reports, report => Assert.Equal(2, report.FilesTotal));
    }

    [ServerHostFact(Timeout = 90000)]
    public async Task Uds_MoveDirectory_CarriesTheTreeOverAndRemovesTheSource()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var source = Dir("source");
        var nested = Dir(Path.Combine("source", "nested"));
        await File.WriteAllTextAsync(Path.Combine(nested, "deep.txt"), "deep!");
        var target = Dir("target");

        var result = await client.TransferFiles(Request(new[] { source }, target, TransferKind.Move));

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(1, result.DirectoriesTransferred);
        Assert.Equal(5, result.BytesTransferred);
        Assert.False(result.Failed);
        Assert.False(System.IO.Directory.Exists(source));
        Assert.Equal("deep!", await File.ReadAllTextAsync(Path.Combine(target, "source", "nested", "deep.txt")));
    }

    [ServerHostFact(Timeout = 90000)]
    public async Task Uds_CopyDirectory_ReportsDirectoriesTransferredCount()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var source = Dir("source");
        var nested = Dir(Path.Combine("source", "nested"));
        await File.WriteAllTextAsync(Path.Combine(nested, "deep.txt"), "deep!");
        var target = Dir("target");

        var result = await client.TransferFiles(Request(new[] { source }, target, TransferKind.Copy));

        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(2, result.DirectoriesTransferred);
        Assert.Equal(5, result.BytesTransferred);
        Assert.False(result.Cancelled);
        Assert.False(result.Failed);
    }

    [ServerHostFact(Timeout = 90000)]
    public async Task Uds_CopyWithTheSkipPolicy_LeavesTheExistingFileAlone()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var source = Dir("source");
        var target = Dir("target");
        var incoming = Path.Combine(source, "report.txt");
        await File.WriteAllTextAsync(incoming, "new");
        var existing = Path.Combine(target, "report.txt");
        await File.WriteAllTextAsync(existing, "old");

        var result = await client.TransferFiles(Request(new[] { incoming }, target));

        Assert.Equal(0, result.FilesTransferred);
        Assert.Equal("old", await File.ReadAllTextAsync(existing));

        // The summary travels back whole: the count and the names, not just the totals.
        Assert.Equal(1, result.Skipped);
        Assert.Equal(incoming, Assert.Single(result.SkippedPaths));
    }

    [ServerHostFact(Timeout = 90000)]
    public async Task Uds_CopyThatStopsOnAnItem_BringsTheFailedItemBack()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var source = Dir("source");
        var target = Dir("target");
        var one = Path.Combine(source, "one.txt");
        await File.WriteAllTextAsync(one, "one");
        var folder = Dir(Path.Combine("source", "two.txt"));
        await File.WriteAllTextAsync(Path.Combine(folder, "deep.txt"), "deep");
        await File.WriteAllTextAsync(Path.Combine(target, "two.txt"), "in the way");

        var result = await client.TransferFiles(
            Request(new[] { one, folder }, target, collision: TransferCollisionPolicy.Overwrite));

        Assert.True(result.Failed);
        Assert.Equal(1, result.FilesTransferred);
        Assert.Equal(2, result.FilesTotal);
        var failure = Assert.Single(result.Failures);
        Assert.Equal(folder, failure.Source);
        Assert.False(string.IsNullOrWhiteSpace(failure.Message));
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(target, "one.txt")));
    }

    /// <summary>Collects on the calling thread, so no report can land after the call returns.</summary>
    private sealed class ProgressCollector : IProgress<TransferProgress>
    {
        private readonly Lock _gate = new();
        private readonly List<TransferProgress> _reports = new();

        public IReadOnlyList<TransferProgress> Reports
        {
            get
            {
                lock (_gate)
                {
                    return _reports.ToList();
                }
            }
        }

        public void Report(TransferProgress value)
        {
            lock (_gate)
            {
                _reports.Add(value);
            }
        }
    }

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_root))
        {
            System.IO.Directory.Delete(_root, true);
        }
    }
}
