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
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using Xunit;

namespace CrabCommander.Tests;

public class ServerHandleStartInfoTests
{
    [Fact]
    public void BuildServerStartInfo_SuppressesConsoleWindowAndRedirectsStandardStreams()
    {
        var startInfo = ServerHandle.BuildServerStartInfo(
            AppDomain.CurrentDomain.BaseDirectory,
            ["--uds_path", "/tmp/test.sock"]);

        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.True(startInfo.RedirectStandardInput);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.Contains("--uds_path", startInfo.ArgumentList);
        Assert.Contains("/tmp/test.sock", startInfo.ArgumentList);
        Assert.Equal("0", startInfo.Environment["DOTNET_EnableDiagnostics"]);
        Assert.Equal("0", startInfo.Environment["DOTNET_TieredPGO"]);
    }

    [Fact]
    public void BuildServerStartInfo_WhenServerBinaryMissing_ThrowsFileNotFound()
    {
        var emptyDir = Path.Combine(Path.GetTempPath(), $"CrabCommander.MissingServer.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(emptyDir);
        try
        {
            Assert.Throws<FileNotFoundException>(() =>
                ServerHandle.BuildServerStartInfo(emptyDir, ["--uds_path", "/tmp/test.sock"]));
        }
        finally
        {
            System.IO.Directory.Delete(emptyDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(new string[] { "--uds_path", "/tmp/crab.sock" }, null, "/tmp/crab.sock", false)]
    [InlineData(new string[] { "-u", "/tmp/short.sock" }, null, "/tmp/short.sock", false)]
    [InlineData(new string[] { "--tcp_port=4084" }, 4084, null, false)]
    [InlineData(new string[] { "-t", "5050", "-u=/tmp/both.sock" }, 5050, "/tmp/both.sock", false)]
    [InlineData(new string[] { "--help" }, null, null, true)]
    public void ServerArgParser_ParsesValidArguments(
        string[] args,
        int? expectedPort,
        string? expectedUds,
        bool expectedHelp)
    {
        var ok = global::Server.Grpc.GrpcServerHost.TryParseArgs(
            args,
            out var tcpPort,
            out var udsPath,
            out var showHelp,
            out var error);

        Assert.True(ok, error);
        Assert.Equal(expectedPort, tcpPort);
        Assert.Equal(expectedUds, udsPath);
        Assert.Equal(expectedHelp, showHelp);
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("--tcp_port")]
    [InlineData("--tcp_port", "not-a-number")]
    [InlineData("--uds_path")]
    public void ServerArgParser_RejectsInvalidArguments(params string[] args)
    {
        var ok = global::Server.Grpc.GrpcServerHost.TryParseArgs(
            args,
            out _,
            out _,
            out _,
            out var error);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }
}

[Collection(UdsServerCollection.Name)]
public class ServerHandleLifecycleTests
{
    private sealed class CapturingSingleThreadSynchronizationContext : SynchronizationContext
    {
        private int _postCount;
        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            // Deliberately do not run callbacks inline while blocked inside Dispose(),
            // matching UI thread behavior where queued continuations wait for the current frame to return.
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            d(state);
        }
    }

    [ServerHostFact(Timeout = 15000)]
    public async Task ServerHandle_Dispose_DoesNotDeadlockOnSingleThreadedSynchronizationContext()
    {
        using var server = ServerHandle.CreateRemoteServer();
        var address = new UriBuilder("https", "localhost", ChannelHelper.TCP_PORT).Uri;
        using var channel = ChannelHelper.CreateRemoteChannel(address, server.Certificates);
        var client = new FileGrpcClient(channel);
        await client.Connect(TimeSpan.FromSeconds(10));

        var syncContext = new CapturingSingleThreadSynchronizationContext();
        var disposeDone = new ManualResetEventSlim(false);
        Exception? disposeError = null;

        var thread = new Thread(() =>
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(syncContext);
            try
            {
                server.Dispose();
                server.Dispose(); // Verify idempotent disposal.
            }
            catch (Exception ex)
            {
                disposeError = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
                disposeDone.Set();
            }
        })
        {
            IsBackground = true,
        };

        thread.Start();
        Assert.True(disposeDone.Wait(TimeSpan.FromSeconds(5)), "ServerHandle.Dispose() deadlocked on a single-threaded SynchronizationContext.");
        Assert.Null(disposeError);
        Assert.Equal(0, syncContext.PostCount);
    }
}
