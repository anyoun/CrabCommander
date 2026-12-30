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
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using Grpc.Core;
using Renci.SshNet.Common;
using Server.Grpc;
using Xunit;

namespace CrabCommander.Tests;

public sealed class ServerActivityAndReconnectTests
{
	[Fact]
	public void ConnectionTimeouts_SlowLinkRelaxesAllTimeouts()
	{
		var normal = ConnectionTimeouts.ForSlowLink(false);
		var slow = ConnectionTimeouts.ForSlowLink(true);

		Assert.True(slow.SshConnectTimeout > normal.SshConnectTimeout);
		Assert.True(slow.SshKeepAliveInterval > normal.SshKeepAliveInterval);
		Assert.True(slow.CertificateReadTimeout > normal.CertificateReadTimeout);
		Assert.True(slow.GrpcConnectTimeout > normal.GrpcConnectTimeout);
		Assert.True(slow.HeartbeatInterval > normal.HeartbeatInterval);
		Assert.True(slow.HeartbeatRpcTimeout > normal.HeartbeatRpcTimeout);
		Assert.True(slow.MissedHeartbeatsBeforeReconnect > normal.MissedHeartbeatsBeforeReconnect);
		Assert.True(slow.ServerIdleTimeout > normal.ServerIdleTimeout);
		Assert.True(slow.ReconnectBackoffDelays[^1] > normal.ReconnectBackoffDelays[^1]);
	}

	[Fact]
	public void ServerActivityTracker_ActiveRpcPreventsIdleExpiry()
	{
		var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero));
		var tracker = new ServerActivityTracker(fakeTime);
		var idleWindow = TimeSpan.FromSeconds(30);

		using (tracker.BeginRpc())
		{
			fakeTime.Advance(TimeSpan.FromMinutes(10));
			Assert.False(tracker.IsIdleFor(idleWindow));
		}

		// Leaving the RPC scope updates LastActivityUtc, so it is not idle yet.
		Assert.False(tracker.IsIdleFor(idleWindow));
		fakeTime.Advance(TimeSpan.FromSeconds(29));
		Assert.False(tracker.IsIdleFor(idleWindow));

		fakeTime.Advance(TimeSpan.FromSeconds(1));
		Assert.True(tracker.IsIdleFor(idleWindow));
	}

	[ServerHostFact(Timeout = 20000)]
	public async Task ServerBuilder_IdleTimeout_StopsIdleServer()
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
			IdleTimeout = TimeSpan.FromMilliseconds(150),
			AllowUnsandboxedThumbnails = true,
		};

		await using var app = builder.Build();
		var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		app.Lifetime.ApplicationStopping.Register(() => stopping.TrySetResult());

		await app.StartAsync();
		try
		{
			await stopping.Task.WaitAsync(TimeSpan.FromSeconds(10));
		}
		finally
		{
			await app.StopAsync();
		}
	}

	[Fact]
	public void ReconnectPolicy_ClassifiesTriggersAndAbortsOnAuthOrHostKeyFailures()
	{
		Assert.Equal(ReconnectAction.ImmediateRedeploy, ReconnectPolicy.Decide(ReconnectTrigger.CertificateExpired));
		Assert.Equal(ReconnectAction.AutoReconnect, ReconnectPolicy.Decide(ReconnectTrigger.TransportDrop));
		Assert.Equal(ReconnectAction.AutoReconnect, ReconnectPolicy.Decide(ReconnectTrigger.HeartbeatFailed));
		Assert.Equal(ReconnectAction.ShowStoppedDialog, ReconnectPolicy.Decide(ReconnectTrigger.ProcessCrash));

		Assert.Equal(
			ReconnectTrigger.CertificateExpired,
			ReconnectPolicy.ClassifyStop(isCertificateExpired: true, isTransportDisconnected: true, exitFailure: null));
		Assert.Equal(
			ReconnectTrigger.TransportDrop,
			ReconnectPolicy.ClassifyStop(isCertificateExpired: false, isTransportDisconnected: true, exitFailure: null));
		Assert.Equal(
			ReconnectTrigger.ProcessCrash,
			ReconnectPolicy.ClassifyStop(isCertificateExpired: false, isTransportDisconnected: false, exitFailure: new InvalidOperationException("crash")));

		var mismatch = new SshHostKeyMismatchException(
			"prod", 22, "127.0.0.1", "ssh-ed25519", "SHA256:bad", "ssh-ed25519 SHA256:good",
			HostKeyMismatchSource.AppSettings, null, isRevoked: false);
		Assert.True(ReconnectPolicy.ShouldAbortReconnect(mismatch));
		Assert.True(ReconnectPolicy.ShouldAbortReconnect(new SshAuthenticationException("bad password")));
		Assert.False(ReconnectPolicy.ShouldAbortReconnect(new SocketException(111)));
		Assert.False(ReconnectPolicy.ShouldAbortReconnect(new RpcException(new Status(StatusCode.Unavailable, "reset"))));
	}

	[Fact]
	public void RemoteLaunchCommandAndProgramArgs_SupportIdleAndCertTimeouts()
	{
		var cmd = RemoteLaunchCommand.Build(
			"/opt/cc/Server.Grpc",
			0,
			windows: false,
			pidFilePath: "/opt/cc/s.pid",
			allowUnsandboxedThumbnails: false,
			idleTimeoutSeconds: 90,
			certTimeoutSeconds: 45);
		Assert.Contains("--idle_timeout_sec 90", cmd);
		Assert.Contains("--cert_timeout_sec 45", cmd);

		var ok = GrpcServerHost.TryParseArgs(
			["--tcp_port", "0", "--idle_timeout_sec", "300", "--cert_timeout_sec", "90"],
			out var tcpPort,
			out _,
			out _,
			out var idleSec,
			out var certSec,
			out var showHelp,
			out var error);

		Assert.True(ok, error);
		Assert.False(showHelp);
		Assert.Equal(0, tcpPort);
		Assert.Equal(300, idleSec);
		Assert.Equal(90, certSec);
	}

	private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
	{
		private DateTimeOffset _utcNow = utcNow;

		public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

		public override DateTimeOffset GetUtcNow() => _utcNow;
	}
}
