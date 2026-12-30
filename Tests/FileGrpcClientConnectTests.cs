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

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using Grpc.Core;

namespace CrabCommander.Tests;

/// <summary>
/// A client that cannot reach its server has to say so. Waiting out the retry loop and returning as
/// if nothing were wrong is what used to leave the main window open with nothing in it.
/// </summary>
public class FileGrpcClientConnectTests
{
	[Fact(Timeout = 30000)]
	public async Task Connect_WhenNothingAnswersTheHeartbeat_ThrowsAStartupFailure()
	{
		var address = new Uri($"http://127.0.0.1:{FreePort()}");
		using var certificates = EphemeralCertificateSet.Generate();
		using var client = new FileGrpcClient(
			ChannelHelper.CreateRemoteChannel(address, certificates),
			address.ToString());

		var failure = await Assert.ThrowsAsync<StartupException>(
			() => client.Connect(TimeSpan.FromMilliseconds(300)));

		// Enough to act on: which server, that it never answered, and where its own output went.
		Assert.Contains(address.ToString(), failure.Message);
		Assert.Contains("did not answer", failure.Message);
		Assert.Contains("The last error was:", failure.Message);
		Assert.Contains(LoggerFactory.LogFilePath, failure.Message);
	}

	/// <summary>
	/// Being told which log file to open is not being told what happened. When the caller can hand
	/// over what the server printed, that text belongs in the failure itself.
	/// </summary>
	[Fact(Timeout = 30000)]
	public async Task Connect_WhenTheServerPrintedSomething_QuotesItInTheFailure()
	{
		var address = new Uri($"http://127.0.0.1:{FreePort()}");
		using var certificates = EphemeralCertificateSet.Generate();
		using var client = new FileGrpcClient(
			ChannelHelper.CreateRemoteChannel(address, certificates),
			address.ToString(),
			new PrintedOutput($"standard error:{Environment.NewLine}Address already in use"));

		var failure = await Assert.ThrowsAsync<StartupException>(
			() => client.Connect(TimeSpan.FromMilliseconds(300)));

		Assert.Contains("What the server itself printed:", failure.Message);
		Assert.Contains("Address already in use", failure.Message);
		// The log is still named: the quoted output is the tail, not the whole story.
		Assert.Contains(LoggerFactory.LogFilePath, failure.Message);
	}

	[Fact(Timeout = 30000)]
	public async Task Connect_WhenCancellationTokenFires_ThrowsOperationCanceledPromptly()
	{
		var address = new Uri($"http://127.0.0.1:{FreePort()}");
		using var certificates = EphemeralCertificateSet.Generate();
		using var client = new FileGrpcClient(
			ChannelHelper.CreateRemoteChannel(address, certificates),
			address.ToString());
		using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));

		var sw = Stopwatch.StartNew();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => client.Connect(TimeSpan.FromSeconds(10), cts.Token));
		sw.Stop();

		Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Cancellation took {sw.Elapsed.TotalMilliseconds:F0}ms.");
	}

	[ServerHostFact(Timeout = 30000)]
	public async Task Connect_WhenServerCertificateIsRejected_FailsImmediatelyInsteadOfWaitingForTimeout()
	{
		using var server = ServerHandle.CreateTcpServer(0);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
		var port = Assert.IsType<int>(server.BoundTcpPort);

		var address = new Uri($"https://127.0.0.1:{port}");
		using var mismatchedCertificates = EphemeralCertificateSet.Generate();
		using var client = FileGrpcClient.CreateRemoteClient(address, mismatchedCertificates, server);

		var stopwatch = Stopwatch.StartNew();
		var failure = await Assert.ThrowsAsync<StartupException>(
			() => client.Connect(TimeSpan.FromSeconds(10)));
		stopwatch.Stop();

		Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4),
			$"Expected TLS pin mismatch to fail fast rather than wait out the 10s timeout, took {stopwatch.Elapsed}.");
		Assert.Contains("rejected the connection", failure.Message);
		Assert.True(FileGrpcClient.IsFatalConnectError(failure.InnerException));
	}

	[Fact(Timeout = 10000)]
	public async Task Connect_WhenServerStopsBeforeAnswering_FailsImmediately()
	{
		var address = new Uri($"http://127.0.0.1:{FreePort()}");
		using var certificates = EphemeralCertificateSet.Generate();
		var server = new FakeStoppingServer(
			"standard error:\nAddress already in use",
			new InvalidOperationException("Exited with code 1"));
		using var client = new FileGrpcClient(
			ChannelHelper.CreateRemoteChannel(address, certificates),
			address.ToString(),
			server);

		// Stop slightly after Connect starts waiting on readiness.
		_ = Task.Run(async () =>
		{
			await Task.Delay(120);
			server.TriggerStop();
		});

		var stopwatch = Stopwatch.StartNew();
		var failure = await Assert.ThrowsAsync<StartupException>(
			() => client.Connect(TimeSpan.FromSeconds(10)));
		stopwatch.Stop();

		Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3),
			$"Expected stopped server to fail fast, took {stopwatch.Elapsed}.");
		Assert.Contains("stopped before it could answer", failure.Message);
		Assert.Contains("Address already in use", failure.Message);
	}

	[Fact]
	public void IsFatalConnectError_DistinguishesTlsOrAuthFailuresFromTransientErrors()
	{
		var tlsFailure = new RpcException(
			new Status(
				StatusCode.Internal,
				"Error starting gRPC call.",
				new HttpRequestException(
					"The SSL connection could not be established.",
					new AuthenticationException("The remote certificate was rejected."))));
		Assert.True(FileGrpcClient.IsFatalConnectError(tlsFailure));
		Assert.True(FileGrpcClient.IsFatalConnectError(new RpcException(new Status(StatusCode.Unauthenticated, "bad cert"))));
		Assert.False(FileGrpcClient.IsFatalConnectError(new RpcException(new Status(StatusCode.Unavailable, "connection refused"))));
	}

	/// <summary>A server that has printed something: what a failed connect should quote back.</summary>
	private sealed class PrintedOutput(string text) : IServerOutput
	{
		public string GetRecentOutput(int lines = 20) => text;
	}

	private sealed class FakeStoppingServer(string output, Exception? exitFailure) : IServerOutput, IServerReadiness, IServerStopped
	{
		private readonly TaskCompletionSource _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private volatile bool _stopped;

		public bool HasStopped => _stopped;
		public Exception? ExitFailure => exitFailure;
		public bool CanRestart => true;
		public event EventHandler? Stopped;

		public string GetRecentOutput(int lines = 20) => output;
		public Task WaitForReadyAsync(CancellationToken cancellationToken) => _readyTcs.Task.WaitAsync(cancellationToken);

		public void TriggerStop()
		{
			_stopped = true;
			_readyTcs.TrySetResult();
			Stopped?.Invoke(this, EventArgs.Empty);
		}
	}

	/// <summary>A port nothing is listening on: bound and released again, so connecting is refused.</summary>
	private static int FreePort()
	{
		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		var port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}
}
