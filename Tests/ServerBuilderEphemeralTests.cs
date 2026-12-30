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
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Covers ephemeral TCP port assignment (<c>--tcp_port 0</c>), line-buffered
/// <see cref="ServerBuilder.TryParseReadySentinel"/>, and the stdin-EOF watchdog that keeps
/// dropped SSH/parent sessions from leaving orphaned <c>Server.Grpc</c> processes behind.
/// </summary>
public class ServerBuilderEphemeralTests
{
	[Fact]
	public void TryParseReadySentinel_RequiresCompleteLineAndParsesOptionalPort()
	{
		Assert.False(ServerBuilder.TryParseReadySentinel("CRABCOMMANDER_SERVER_READY:51", out var partial));
		Assert.Null(partial);

		Assert.True(ServerBuilder.TryParseReadySentinel(
			"Starting up...\nCRABCOMMANDER_SERVER_READY\n", out var udsPort));
		Assert.Null(udsPort);

		Assert.True(ServerBuilder.TryParseReadySentinel(
			"Starting up on port 0...\r\nFinished building server.\r\nCRABCOMMANDER_SERVER_READY:54321\r\n",
			out var boundPort));
		Assert.Equal(54321, boundPort);

		Assert.False(ServerBuilder.TryParseReadySentinel("CRABCOMMANDER_SERVER_READY:0\n", out _));
		Assert.False(ServerBuilder.TryParseReadySentinel("CRABCOMMANDER_SERVER_READY:70000\n", out _));
		Assert.False(ServerBuilder.TryParseReadySentinel("CRABCOMMANDER_SERVER_READY:notaport\n", out _));
	}

	[Fact]
	public void ResolveBoundTcpPort_PrefersListenerAddressOverConfiguredPort()
	{
		Assert.Equal(49152, ServerBuilder.ResolveBoundTcpPort(["https://127.0.0.1:49152"], configuredPort: 0));
		Assert.Equal(4084, ServerBuilder.ResolveBoundTcpPort(null, configuredPort: 4084));
		Assert.Null(ServerBuilder.ResolveBoundTcpPort(null, configuredPort: 0));
	}

	[Fact(Timeout = 10000)]
	public async Task StdinEofWatchdog_TriggersOnEofUnlessShutdownAlreadyRequested()
	{
		var eofFired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var eofStream = new MemoryStream();
		using var runningCts = new CancellationTokenSource();
		var thread = ServerBuilder.StartStdinEofWatchdog(eofStream, () => eofFired.TrySetResult(), runningCts.Token);

		await eofFired.Task.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.True(thread.Join(TimeSpan.FromSeconds(2)));

		var suppressedFired = false;
		using var cancelledCts = new CancellationTokenSource();
		cancelledCts.Cancel();
		var suppressedThread = ServerBuilder.StartStdinEofWatchdog(
			new MemoryStream(),
			() => suppressedFired = true,
			cancelledCts.Token);
		Assert.True(suppressedThread.Join(TimeSpan.FromSeconds(2)));
		Assert.False(suppressedFired);
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task CreateTcpServer_WithPortZero_AllowsMultipleConcurrentServersWithUniquePorts()
	{
		using var first = ServerHandle.CreateTcpServer(0);
		using var second = ServerHandle.CreateTcpServer(0);

		await Task.WhenAll(
			first.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)),
			second.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));

		var firstPort = Assert.IsType<int>(first.BoundTcpPort);
		var secondPort = Assert.IsType<int>(second.BoundTcpPort);
		Assert.InRange(firstPort, 1, 65535);
		Assert.InRange(secondPort, 1, 65535);
		Assert.NotEqual(firstPort, secondPort);

		using var client1 = FileGrpcClient.CreateRemoteClient(
			new Uri($"https://127.0.0.1:{firstPort}"), first.Certificates, first);
		using var client2 = FileGrpcClient.CreateRemoteClient(
			new Uri($"https://127.0.0.1:{secondPort}"), second.Certificates, second);

		await Task.WhenAll(client1.Connect(), client2.Connect());
		Assert.False(string.IsNullOrWhiteSpace(await client1.GetDefaultPath()));
		Assert.False(string.IsNullOrWhiteSpace(await client2.GetDefaultPath()));
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task CreateTcpServer_ExitsAutomaticallyWhenStandardInputCloses()
	{
		using var server = ServerHandle.CreateTcpServer(0);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

		var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		server.Stopped += (_, _) => stopped.TrySetResult();

		server.CloseStandardInput();

		await stopped.Task.WaitAsync(TimeSpan.FromSeconds(15));
		Assert.True(server.HasStopped);
		Assert.Null(server.ExitFailure);
	}

	[Fact(Timeout = 10000)]
	public async Task Build_WhenCertificateFrameTimesOut_ThrowsTimeoutException()
	{
		using var stallingInput = new BlockingStream();
		var builder = new ServerBuilder
		{
			TcpPort = 0,
			WatchStdinForExit = false,
			InputStream = stallingInput,
			CertificateReadTimeout = TimeSpan.FromMilliseconds(150),
		};

		try
		{
			await Assert.ThrowsAsync<TimeoutException>(() => Task.Run(() => builder.Build()));
		}
		finally
		{
			stallingInput.Release();
		}
	}

	private sealed class BlockingStream : Stream
	{
		private readonly ManualResetEventSlim _release = new(false);

		public void Release() => _release.Set();

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		public override int Read(byte[] buffer, int offset, int count)
		{
			_release.Wait();
			return 0;
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_release.Set();
				_release.Dispose();
			}
			base.Dispose(disposing);
		}
	}
}
