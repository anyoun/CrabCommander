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
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.ReleaseBuilder;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// Drives the real deployment path against the dropbear fixture: SSH connect, RID detection, transfer of the
/// self-contained Server.Grpc binary, remote launch, port forward, gRPC requests and teardown.
/// </summary>
[Collection(DropbearServerFixture.CollectionName)]
public class RemoteServerIntegrationTests
{
	private readonly DropbearServerFixture _server;
	private readonly ITestOutputHelper _output;

	public RemoteServerIntegrationTests(DropbearServerFixture server, ITestOutputHelper output)
	{
		_server = server;
		_output = output;
		_server.EnsureAvailable();
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_DeploysBinary_Connects_AndServesRequests()
	{
		_output.WriteLine($"artifact under test: {ServerBinary.DescribeArtifact()}");

		using var remoteDirectory = _server.NewRemoteDirectory();
		var remotePort = GetFreePort();

		using var handle = RemoteServerHandle.CreateRemoteServer(
			_server.Host,
			_server.Port,
			_server.Username,
			password: null,
			privateKeyPath: _server.PrivateKeyPath,
			remoteDirectory: remoteDirectory.Path,
			remotePort: remotePort,
			hostKeyVerifier: _server.CreatePinnedHostKeyVerifier());

		_output.WriteLine($"ConnectionUri: {handle.ConnectionUri}");
		Assert.False(string.IsNullOrWhiteSpace(handle.ConnectionUri));

		// The upload has to land runnable, in the directory it was asked for.
		var deployed = _server.RunRemoteCommand($"test -x \"{remoteDirectory.Path}/Server.Grpc\" && echo ok");
		Assert.Equal("ok", deployed.Trim());

		using var channel = ChannelHelper.CreateRemoteChannel(new Uri(handle.ConnectionUri), handle.Certificates);
		using var client = new FileGrpcClient(channel);
		await client.Connect();

		// List the directory the binary was deployed into, not the server's default path: that default
		// comes from the remote session's HOME, which an SSH-launched process need not have, whereas the
		// deployment directory is what this test controls.
		var files = await client.GetFiles(remoteDirectory.Path);
		Assert.Contains(files, f => f.ToString()!.Contains("Server.Grpc", StringComparison.Ordinal));
		_output.WriteLine($"files served from {remoteDirectory.Path}: {string.Join(", ", files)}");
		_output.WriteLine($"default path reported by the deployed server: {await client.GetDefaultPath()}");
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_DeploysDecoderWorker_AndGeneratesRemoteThumbnails()
	{
		using var remoteDirectory = _server.NewRemoteDirectory();
		var remotePort = GetFreePort();

		using var handle = RemoteServerHandle.CreateRemoteServer(
			_server.Host,
			_server.Port,
			_server.Username,
			password: null,
			privateKeyPath: _server.PrivateKeyPath,
			remoteDirectory: remoteDirectory.Path,
			remotePort: remotePort,
			allowUnsandboxedThumbnails: true,
			hostKeyVerifier: _server.CreatePinnedHostKeyVerifier());

		var workerDeployed = _server.RunRemoteCommand($"test -x \"{remoteDirectory.Path}/Decoder.Worker\" && echo ok");
		Assert.Equal("ok", workerDeployed.Trim());

		var samplePng = Path.Combine(AppContext.BaseDirectory, "SampleMedia", "sample_diagram.png");
		var samplePdf = Path.Combine(AppContext.BaseDirectory, "SampleMedia", "sample_doc.pdf");
		var remotePng = $"{remoteDirectory.Path}/sample_diagram.png";
		var remotePdf = $"{remoteDirectory.Path}/sample_doc.pdf";
		File.Copy(samplePng, remotePng, overwrite: true);
		File.Copy(samplePdf, remotePdf, overwrite: true);

		using var channel = ChannelHelper.CreateRemoteChannel(new Uri(handle.ConnectionUri), handle.Certificates);
		using var client = new FileGrpcClient(channel, handle.ConnectionUri, handle);
		await client.Connect();

		var pngThumb = await client.GenerateThumbnail(remotePng, 128);
		Assert.Equal(ServerThumbnailStatus.Ok, pngThumb.Status);
		Assert.True(pngThumb.WebpBytes.Length >= 16);
		Assert.Equal("RIFF", Encoding.ASCII.GetString(pngThumb.WebpBytes, 0, 4));
		Assert.Equal("WEBP", Encoding.ASCII.GetString(pngThumb.WebpBytes, 8, 4));

		var pdfThumb = await client.GenerateThumbnail(remotePdf, 128);
		Assert.Equal(ServerThumbnailStatus.Ok, pdfThumb.Status);
		Assert.Equal("RIFF", Encoding.ASCII.GetString(pdfThumb.WebpBytes, 0, 4));
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_Dispose_ClosesTunnelAndKeepsSshUsable()
	{
		_output.WriteLine($"artifact under test: {ServerBinary.DescribeArtifact()}");

		using var remoteDirectory = _server.NewRemoteDirectory();

		var handle = RemoteServerHandle.CreateRemoteServer(
			_server.Host,
			_server.Port,
			_server.Username,
			password: null,
			privateKeyPath: _server.PrivateKeyPath,
			remoteDirectory: remoteDirectory.Path,
			remotePort: GetFreePort(),
			hostKeyVerifier: _server.CreatePinnedHostKeyVerifier());

		var connectionUri = handle.ConnectionUri;
		var localPort = new Uri(connectionUri).Port;

		using (var channel = ChannelHelper.CreateRemoteChannel(new Uri(connectionUri), handle.Certificates))
		using (var client = new FileGrpcClient(channel))
		{
			await client.Connect();
			Assert.False(string.IsNullOrWhiteSpace(await client.GetDefaultPath()));
		}

		handle.Dispose();
		handle.Dispose(); // disposing twice must not throw

		Assert.False(CanConnect(localPort), $"the forwarded local port {localPort} should be closed after dispose");

		// Only the app was torn down: the SSH server itself still answers.
		Assert.Equal("ok", _server.RunRemoteCommand("echo ok").Trim());

		// Dispose must end the process it started: closing the exec channel on its own leaves a server
		// that has detached from it running, still holding its port.
		Assert.Equal("0", _server.RunRemoteCommand("(ps -eo args 2>/dev/null || ps -eo command) | grep -c '[S]erver.Grpc'; true").Trim());
	}

	// The deployed server requires the certificate it was pinned to. A client that trusts whatever
	// certificate the tunnel presents and offers none of its own is refused by the server itself.
	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_RefusesAClientWithoutTheCertificate()
	{
		using var remoteDirectory = _server.NewRemoteDirectory();

		using var handle = RemoteServerHandle.CreateRemoteServer(
			_server.Host,
			_server.Port,
			_server.Username,
			password: null,
			privateKeyPath: _server.PrivateKeyPath,
			remoteDirectory: remoteDirectory.Path,
			remotePort: GetFreePort(),
			hostKeyVerifier: _server.CreatePinnedHostKeyVerifier());

		using var handler = new SocketsHttpHandler
		{
			SslOptions = new SslClientAuthenticationOptions
			{
				EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
				RemoteCertificateValidationCallback = (_, _, _, _) => true,
			},
		};
		using var channel = GrpcChannel.ForAddress(handle.ConnectionUri, new GrpcChannelOptions { HttpHandler = handler });
		using var client = new FileGrpcClient(channel);

		await Assert.ThrowsAnyAsync<RpcException>(async () => await client.GetDefaultPath());
	}

	// A client presenting a valid certificate generated by a different EphemeralCertificateSet
	// (which the deployed server never pinned) must also be refused by the server.
	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_RefusesACertificateTheServerHasNeverSeen()
	{
		using var remoteDirectory = _server.NewRemoteDirectory();

		using var handle = RemoteServerHandle.CreateRemoteServer(
			_server.Host,
			_server.Port,
			_server.Username,
			password: null,
			privateKeyPath: _server.PrivateKeyPath,
			remoteDirectory: remoteDirectory.Path,
			remotePort: GetFreePort(),
			hostKeyVerifier: _server.CreatePinnedHostKeyVerifier());

		using var foreign = EphemeralCertificateSet.Generate(handle.Certificates.Algorithm);
		using var handler = new SocketsHttpHandler
		{
			SslOptions = new SslClientAuthenticationOptions
			{
				EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
				ClientCertificates = new X509CertificateCollection { foreign.ClientCertificate },
				RemoteCertificateValidationCallback = (_, _, _, _) => true,
			},
		};
		using var channel = GrpcChannel.ForAddress(handle.ConnectionUri, new GrpcChannelOptions { HttpHandler = handler });
		using var client = new FileGrpcClient(channel);

		await Assert.ThrowsAnyAsync<RpcException>(async () => await client.GetDefaultPath());
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_HostKeyVerification_RejectsUnknown_AcceptsPinned_RejectsMismatch()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), $"CrabCommander.DropbearHostKey.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(tempRoot);
		var dbPath = Path.Combine(tempRoot, "settings.db");
		try
		{
			var store = new TrustedHostKeyStore(() => new SettingsDbContext(
				new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options));
			var emptyKnownHosts = new KnownHostsReader([]);
			using var remoteDirectory = _server.NewRemoteDirectory();

			// 1. Unknown host is rejected before auth/deploy.
			var unknown = Assert.Throws<SshHostKeyUnknownException>(() => RemoteServerHandle.CreateRemoteServer(
				_server.Host, _server.Port, _server.Username,
				password: null, privateKeyPath: _server.PrivateKeyPath,
				remoteDirectory: remoteDirectory.Path, remotePort: GetFreePort(),
				hostKeyVerifier: new CompositeSshHostKeyVerifier(store, emptyKnownHosts)));

			// 2. Pin the real host key and verify connect + gRPC succeed.
			store.Remember(unknown.Host, unknown.Port, unknown.KeyType, unknown.PublicKeyBlob);
			using (var handle = RemoteServerHandle.CreateRemoteServer(
				_server.Host, _server.Port, _server.Username,
				password: null, privateKeyPath: _server.PrivateKeyPath,
				remoteDirectory: remoteDirectory.Path, remotePort: GetFreePort(),
				hostKeyVerifier: new CompositeSshHostKeyVerifier(store, emptyKnownHosts)))
			using (var channel = ChannelHelper.CreateRemoteChannel(new Uri(handle.ConnectionUri), handle.Certificates))
			using (var client = new FileGrpcClient(channel))
			{
				await client.Connect();
				Assert.False(string.IsNullOrWhiteSpace(await client.GetDefaultPath()));
			}

			// 3. Replace pin with a different key and verify hard refusal.
			store.Forget(unknown.Host, unknown.Port);
			store.Remember(unknown.Host, unknown.Port, unknown.KeyType, [1, 2, 3, 4, 5, 6, 7, 8]);
			Assert.Throws<SshHostKeyMismatchException>(() => RemoteServerHandle.CreateRemoteServer(
				_server.Host, _server.Port, _server.Username,
				password: null, privateKeyPath: _server.PrivateKeyPath,
				remoteDirectory: remoteDirectory.Path, remotePort: GetFreePort(),
				hostKeyVerifier: new CompositeSshHostKeyVerifier(store, emptyKnownHosts)));
		}
		finally
		{
			try { System.IO.Directory.Delete(tempRoot, true); } catch { }
		}
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_NegotiatesPqcOrFallbackCrypto_AndPopulatesTelemetry()
	{
		var observedSnapshots = new List<ConnectionCryptoSnapshot>();
		using var remoteDirectory = _server.NewRemoteDirectory();

		using var handle = RemoteServerHandle.CreateRemoteServer(
			_server.Host,
			_server.Port,
			_server.Username,
			password: null,
			privateKeyPath: _server.PrivateKeyPath,
			remoteDirectory: remoteDirectory.Path,
			remotePort: GetFreePort(),
			hostKeyVerifier: _server.CreatePinnedHostKeyVerifier(),
			onCryptoUpdated: snap => observedSnapshots.Add(snap));

		Assert.Equal(EphemeralCertificateSet.PreferredLocalAlgorithm, handle.Certificates.Algorithm);
		Assert.True(observedSnapshots.Count >= 2);
		Assert.Null(observedSnapshots[0].Tls);
		Assert.NotNull(observedSnapshots[0].Ssh);
		Assert.NotNull(observedSnapshots[^1].Tls);

		using var client = FileGrpcClient.CreateRemoteClient(new Uri(handle.ConnectionUri), handle.Certificates, handle);
		await client.Connect();

		Assert.Equal("Tls13", client.NegotiatedTlsProtocol);
		Assert.False(string.IsNullOrWhiteSpace(client.NegotiatedTlsCipherSuite));
		if (OperatingSystem.IsLinux())
		{
			Assert.True(
				client.NegotiatedTlsCipherSuite is "TLS_AES_256_GCM_SHA384" or "TLS_CHACHA20_POLY1305_SHA256",
				$"Unexpected negotiated TLS cipher suite: {client.NegotiatedTlsCipherSuite}");
		}

		var snapshot = handle.GetCryptoSnapshot(client.NegotiatedTlsProtocol, client.NegotiatedTlsCipherSuite);
		Assert.True(snapshot.IsRemote);
		Assert.NotNull(snapshot.Ssh);
		Assert.NotNull(snapshot.Tls);
		Assert.False(string.IsNullOrWhiteSpace(snapshot.Ssh!.KeyExchangeAlgorithm));
		Assert.False(string.IsNullOrWhiteSpace(snapshot.Ssh.HostKeyAlgorithm));

		_output.WriteLine($"SSH KEX={snapshot.Ssh.KeyExchangeAlgorithm}, HostKey={snapshot.Ssh.HostKeyAlgorithm}, TLS={snapshot.Tls!.Protocol}/{snapshot.Tls.CipherSuite}, Cert={snapshot.Tls.CertificateAlgorithm}");

		if (RuntimeCapabilities.ProbeLocal().SupportsMlDsa65 && SshKeyExchangePolicy.IsPostQuantumKeyExchange(snapshot.Ssh.KeyExchangeAlgorithm))
		{
			Assert.Equal(TransportCryptoPosture.PostQuantum, snapshot.Posture);
			Assert.Equal(ConnectionCryptoSeverity.PostQuantum, snapshot.Severity);
			Assert.False(snapshot.HighlightNonPqc);
			Assert.False(snapshot.UsesNistP256);
		}
		else if (!RuntimeCapabilities.ProbeLocal().SupportsMlDsa65)
		{
			Assert.Equal(EphemeralCertificateAlgorithm.EcdsaP384, handle.Certificates.Algorithm);
			Assert.True(snapshot.HighlightNonPqc);
			Assert.NotEqual(ConnectionCryptoSeverity.PostQuantum, snapshot.Severity);
		}
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_ProbeOverSsh_AndCheckCapabilities_MatchHostRuntime()
	{
		using var remoteDirectory = _server.NewRemoteDirectory();
		var verifier = _server.CreatePinnedHostKeyVerifier();
		var connectionInfo = new ConnectionInfo(
			_server.Host,
			_server.Port,
			_server.Username,
			new PrivateKeyAuthenticationMethod(_server.Username, new PrivateKeyFile(_server.PrivateKeyPath)));
		SshKeyExchangePolicy.ConfigurePostQuantumPreference(connectionInfo);
		verifier.ConfigureConnection(connectionInfo, _server.Host, _server.Port);

		using var ssh = new SshClient(connectionInfo);
		ssh.HostKeyReceived += (_, e) => verifier.VerifyHostKey(_server.Host, _server.Port, _server.Host, e);
		ssh.Connect();

		var hostCaps = RemoteHostCapabilities.ProbeOverSsh(ssh);
		hostCaps.EnsureSupported();
		Assert.Equal(ServerBinary.Rid, hostCaps.DetectedRid);
		Assert.False(string.IsNullOrWhiteSpace(hostCaps.HashTool));

		using var handle = RemoteServerHandle.CreateRemoteServer(
			_server.Host,
			_server.Port,
			_server.Username,
			password: null,
			privateKeyPath: _server.PrivateKeyPath,
			remoteDirectory: remoteDirectory.Path,
			remotePort: GetFreePort(),
			hostKeyVerifier: _server.CreatePinnedHostKeyVerifier());

		var remoteBinaryPath = $"{remoteDirectory.Path}/Server.Grpc";
		var probed = RemoteHostCapabilities.TryProbeServerCapabilities(
			ssh,
			remoteBinaryPath,
			out var serverCaps,
			out var exitStatus,
			out var probeError);

		Assert.True(probed, $"Expected --check-capabilities to succeed (exit={exitStatus}, error={probeError}).");
		Assert.NotNull(serverCaps);
		Assert.True(serverCaps!.SupportsTls13);
		Assert.Equal(RuntimeCapabilities.ProbeLocal().SupportsMlDsa65, serverCaps.SupportsMlDsa65);
		Assert.True(serverCaps.SupportsEcdsaP384);

		using var client = FileGrpcClient.CreateRemoteClient(new Uri(handle.ConnectionUri), handle.Certificates, handle);
		await client.Connect();
		Assert.False(string.IsNullOrWhiteSpace(await client.GetDefaultPath()));
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_Restart_RotatesCertificates_AndRefusesPreviousClient()
	{
		using var remoteDirectory = _server.NewRemoteDirectory();

		using var handle = RemoteServerHandle.CreateRemoteServer(
			_server.Host,
			_server.Port,
			_server.Username,
			password: null,
			privateKeyPath: _server.PrivateKeyPath,
			remoteDirectory: remoteDirectory.Path,
			remotePort: GetFreePort(),
			hostKeyVerifier: _server.CreatePinnedHostKeyVerifier());

		var oldPin = handle.Certificates.ServerPublicKeyPin.ToArray();
		var oldClientThumbprint = handle.Certificates.ClientCertificate.Thumbprint;

		using var oldClient = FileGrpcClient.CreateRemoteClient(new Uri(handle.ConnectionUri), handle.Certificates, handle);
		await oldClient.Connect();
		Assert.False(string.IsNullOrWhiteSpace(await oldClient.GetDefaultPath()));

		handle.Restart(null, CancellationToken.None);

		Assert.NotEqual(oldPin, handle.Certificates.ServerPublicKeyPin);
		Assert.NotEqual(oldClientThumbprint, handle.Certificates.ClientCertificate.Thumbprint);

		await Assert.ThrowsAnyAsync<RpcException>(async () => await oldClient.GetDefaultPath());

		using var newClient = FileGrpcClient.CreateRemoteClient(new Uri(handle.ConnectionUri), handle.Certificates, handle);
		await newClient.Connect();
		Assert.Equal("Tls13", newClient.NegotiatedTlsProtocol);
		Assert.False(string.IsNullOrWhiteSpace(await newClient.GetDefaultPath()));
	}

	[IntegrationFact(IntegrationRequirements.Dropbear | IntegrationRequirements.ServerBinary)]
	public async Task RemoteServer_NistP256HostKeyAndClassicalKex_FlagsP256DangerEndToEnd()
	{
		if (DropbearServerFixture.LocateUsableOpenSshDaemon() is null)
		{
			_output.WriteLine("Skipping custom NIST P-256 OpenSSH test because unprivileged sshd is unavailable.");
			return;
		}

		await using var p256Ssh = await _server.StartCustomOpenSshAsync(
			hostKeyType: "ecdsa",
			hostKeyBits: 256,
			kexAlgorithms: "curve25519-sha256");

		var snapshots = new List<ConnectionCryptoSnapshot>();
		using var remoteDirectory = _server.NewRemoteDirectory();

		using var handle = RemoteServerHandle.CreateRemoteServer(
			p256Ssh.Host,
			p256Ssh.Port,
			p256Ssh.Username,
			password: null,
			privateKeyPath: p256Ssh.PrivateKeyPath,
			remoteDirectory: remoteDirectory.Path,
			remotePort: GetFreePort(),
			hostKeyVerifier: p256Ssh.CreatePinnedHostKeyVerifier(),
			onCryptoUpdated: snap => snapshots.Add(snap));

		Assert.NotEmpty(snapshots);
		Assert.True(snapshots[0].UsesNistP256);
		Assert.Equal(ConnectionCryptoSeverity.P256Danger, snapshots[0].Severity);

		using var client = FileGrpcClient.CreateRemoteClient(new Uri(handle.ConnectionUri), handle.Certificates, handle);
		await client.Connect();

		var finalSnapshot = handle.GetCryptoSnapshot(client.NegotiatedTlsProtocol, client.NegotiatedTlsCipherSuite);
		Assert.True(finalSnapshot.UsesNistP256);
		Assert.True(finalSnapshot.HighlightNonPqc);
		Assert.Equal(ConnectionCryptoSeverity.P256Danger, finalSnapshot.Severity);
		Assert.Contains("nistp256", finalSnapshot.FormatDetailedReport(), StringComparison.OrdinalIgnoreCase);
		Assert.Contains("curve25519-sha256", finalSnapshot.Ssh?.KeyExchangeAlgorithm ?? string.Empty, StringComparison.OrdinalIgnoreCase);
	}

	[IntegrationFact(IntegrationRequirements.Dropbear)]
	public void RemoteServer_DeployRemoteBundle_TarZst_TranscodesWithoutZstd_UsesZstdWhenAvailable_AndReusesHash()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-bundle-it-{Guid.NewGuid():N}");
		var bundleSrc = Path.Combine(tempRoot, "src");
		try
		{
			System.IO.Directory.CreateDirectory(bundleSrc);
			File.WriteAllText(Path.Combine(bundleSrc, "Server.Grpc"), "#!/bin/sh\necho srv\n");
			File.WriteAllText(Path.Combine(bundleSrc, "Decoder.Worker"), "#!/bin/sh\necho wrk\n");
			File.WriteAllText(Path.Combine(bundleSrc, "README.txt"), "hello");

			var bundlePath = Path.Combine(tempRoot, "linux-x64.tar.zst");
			ArchiveBuilder.CreateTarZst(
				bundleSrc,
				bundlePath,
				new HashSet<string>(StringComparer.Ordinal) { "Server.Grpc", "Decoder.Worker" });
			ArchiveBuilder.WriteSha256File(bundlePath, bundlePath + ".sha256");
			var expectedHash = File.ReadAllText(bundlePath + ".sha256").Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();

			var verifier = _server.CreatePinnedHostKeyVerifier();
			var keyFile = new PrivateKeyFile(_server.PrivateKeyPath);
			var connInfo = new ConnectionInfo(_server.Host, _server.Port, _server.Username, new PrivateKeyAuthenticationMethod(_server.Username, keyFile));

			using var sshClient = new SshClient(connInfo);
			sshClient.HostKeyReceived += (_, e) => verifier.VerifyHostKey(_server.Host, _server.Port, _server.Host, e);
			sshClient.Connect();

			var realCaps = RemoteHostCapabilities.ProbeOverSsh(sshClient);
			Assert.True(realCaps.HasTar);

			// Subtest A: Force HasZstd = false to verify client-side .tar.zst -> .tar.gz transcoding fallback.
			using (var remoteDir1 = _server.NewRemoteDirectory())
			{
				var noZstdCaps = realCaps with { HasZstd = false };
				var steps1 = new List<string>();
				var deployedPath1 = RemoteServerHandle.DeployRemoteBundleCore(
					sshClient, connInfo, verifier, _server.Host, _server.Port, _server.Host,
					"linux-x64", remoteDir1.Path, bundlePath, noZstdCaps,
					(_, msg) => { if (msg is not null) steps1.Add(msg); },
					CancellationToken.None);

				Assert.Equal($"{remoteDir1.Path}/server/Server.Grpc", deployedPath1);
				Assert.Contains(steps1, s => s.Contains("Transcoding server bundle from zstd to gzip", StringComparison.Ordinal));
				Assert.Equal("ok", _server.RunRemoteCommand($"test -x \"{remoteDir1.Path}/server/Server.Grpc\" && test -x \"{remoteDir1.Path}/server/Decoder.Worker\" && echo ok").Trim());
				Assert.Equal("hello", _server.RunRemoteCommand($"cat \"{remoteDir1.Path}/server/README.txt\"").Trim());
				Assert.Equal(expectedHash, _server.RunRemoteCommand($"cat \"{remoteDir1.Path}/server/.bundle.sha256\"").Trim().ToLowerInvariant());

				// Re-deploy should hit cached .bundle.sha256 and skip transcoding/upload.
				var steps1Retry = new List<string>();
				RemoteServerHandle.DeployRemoteBundleCore(
					sshClient, connInfo, verifier, _server.Host, _server.Port, _server.Host,
					"linux-x64", remoteDir1.Path, bundlePath, noZstdCaps,
					(_, msg) => { if (msg is not null) steps1Retry.Add(msg); },
					CancellationToken.None);

				Assert.Contains(steps1Retry, s => s.Contains("matches local build", StringComparison.Ordinal));
				Assert.DoesNotContain(steps1Retry, s => s.Contains("Transcoding", StringComparison.Ordinal));
			}

			// Subtest B: Native zstd extraction when the remote host actually has zstd.
			if (realCaps.HasZstd)
			{
				using var remoteDir2 = _server.NewRemoteDirectory();
				var steps2 = new List<string>();
				var deployedPath2 = RemoteServerHandle.DeployRemoteBundleCore(
					sshClient, connInfo, verifier, _server.Host, _server.Port, _server.Host,
					"linux-x64", remoteDir2.Path, bundlePath, realCaps,
					(_, msg) => { if (msg is not null) steps2.Add(msg); },
					CancellationToken.None);

				Assert.Equal($"{remoteDir2.Path}/server/Server.Grpc", deployedPath2);
				Assert.DoesNotContain(steps2, s => s.Contains("Transcoding", StringComparison.Ordinal));
				Assert.Equal("ok", _server.RunRemoteCommand($"test -x \"{remoteDir2.Path}/server/Server.Grpc\" && test -x \"{remoteDir2.Path}/server/Decoder.Worker\" && echo ok").Trim());
				Assert.Equal("hello", _server.RunRemoteCommand($"cat \"{remoteDir2.Path}/server/README.txt\"").Trim());
				Assert.Equal(expectedHash, _server.RunRemoteCommand($"cat \"{remoteDir2.Path}/server/.bundle.sha256\"").Trim().ToLowerInvariant());

				var steps2Retry = new List<string>();
				RemoteServerHandle.DeployRemoteBundleCore(
					sshClient, connInfo, verifier, _server.Host, _server.Port, _server.Host,
					"linux-x64", remoteDir2.Path, bundlePath, realCaps,
					(_, msg) => { if (msg is not null) steps2Retry.Add(msg); },
					CancellationToken.None);

				Assert.Contains(steps2Retry, s => s.Contains("matches local build", StringComparison.Ordinal));
			}
			else
			{
				_output.WriteLine("Host lacks 'zstd'; verified transcoding fallback only.");
			}
		}
		finally
		{
			try { System.IO.Directory.Delete(tempRoot, recursive: true); } catch { }
		}
	}

	private static bool CanConnect(int port)
	{
		try
		{
			using var client = new TcpClient();
			client.Connect(IPAddress.Loopback, port);
			return true;
		}
		catch
		{
			return false;
		}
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
