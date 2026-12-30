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
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using CrabCommander.Common.Security;
using System.Collections.Immutable;
using Grpc.Core;
using Grpc.Net.Client;
using Xunit.Abstractions;

namespace CrabCommander.Tests;

// The local-server tests all use the one fixed socket path, so they run one at a time.
[Collection(UdsServerCollection.Name)]
public class GrpcServerTest : IDisposable
{
	private readonly ITestOutputHelper _testOutputHelper;
	private readonly string _testDirectory;

	public GrpcServerTest(ITestOutputHelper testOutputHelper)
	{
		_testOutputHelper = testOutputHelper;
		_testDirectory = CreateTestDirectory();
	}

	// The listing tests assert on a directory they control: the provider's default path ("/" on Unix)
	// is not readable in every environment, and its contents are not known.
	private static string CreateTestDirectory()
	{
		var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
		System.IO.Directory.CreateDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "alpha.txt"), "alpha");
		File.WriteAllText(Path.Combine(directory, "beta.txt"), "beta");
		return directory;
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Tcp_ListFiles()
	{
		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateRemoteServer();
		Logger.Info("Creating client...");
		var address = new UriBuilder("https", "localhost", ChannelHelper.TCP_PORT).Uri;
		using var channel = ChannelHelper.CreateRemoteChannel(address, server.Certificates);
		var client = new FileGrpcClient(channel);
		Logger.Info("Waiting for client to be ready...");
		await client.Connect();
		Logger.Info("Sending request...");
		var response = (await client.GetFiles(_testDirectory)).ToImmutableList();
		Assert.NotEmpty(response);
		foreach (var file in response)
			_testOutputHelper.WriteLine(file.Name);
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Tcp_RefusesAClientWithoutTheCertificate()
	{
		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateTcpServer(0);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
		var port = Assert.IsType<int>(server.BoundTcpPort);

		using var handler = new SocketsHttpHandler
		{
			SslOptions = new SslClientAuthenticationOptions
			{
				EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
				RemoteCertificateValidationCallback = (_, _, _, _) => true,
			},
		};
		using var channel = GrpcChannel.ForAddress($"https://127.0.0.1:{port}", new GrpcChannelOptions { HttpHandler = handler });
		using var client = new FileGrpcClient(channel);

		await Assert.ThrowsAnyAsync<RpcException>(async () => await client.GetDefaultPath());
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Tcp_RefusesACertificateTheServerHasNeverSeen()
	{
		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateTcpServer(0);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
		var port = Assert.IsType<int>(server.BoundTcpPort);
		using var foreign = EphemeralCertificateSet.Generate();

		using var handler = new SocketsHttpHandler
		{
			SslOptions = new SslClientAuthenticationOptions
			{
				EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
				ClientCertificates = new X509CertificateCollection { foreign.ClientCertificate },
				RemoteCertificateValidationCallback = (_, _, _, _) => true,
			},
		};
		using var channel = GrpcChannel.ForAddress($"https://127.0.0.1:{port}", new GrpcChannelOptions { HttpHandler = handler });
		using var client = new FileGrpcClient(channel);

		await Assert.ThrowsAnyAsync<RpcException>(async () => await client.GetDefaultPath());
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Tcp_NegotiatesTls13WithMlDsa65And256BitCipherSuite()
	{
		if (!RuntimeCapabilities.ProbeLocal().SupportsMlDsa65)
			return;

		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateTcpServer(0, allowUnsandboxedThumbnails: false, certificateAlgorithm: EphemeralCertificateAlgorithm.MlDsa65);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
		var port = Assert.IsType<int>(server.BoundTcpPort);

		using var tcpClient = new TcpClient();
		await tcpClient.ConnectAsync(IPAddress.Loopback, port);
		X509Certificate2? observedServerCert = null;
		using var ssl = new SslStream(
			tcpClient.GetStream(),
			leaveInnerStreamOpen: false,
			(_, certificate, _, _) =>
			{
				observedServerCert = certificate is not null
					? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData())
					: null;
				return true;
			});

		try
		{
			await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
			{
				TargetHost = "localhost",
				EnabledSslProtocols = SslProtocols.Tls13,
				ApplicationProtocols = [SslApplicationProtocol.Http2],
				ClientCertificates = new X509CertificateCollection { server.Certificates.ClientCertificate },
			});

			Assert.Equal(SslProtocols.Tls13, ssl.SslProtocol);
			if (OperatingSystem.IsLinux())
			{
				Assert.Contains(
					ssl.NegotiatedCipherSuite,
					new[] { TlsCipherSuite.TLS_AES_256_GCM_SHA384, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256 });
			}
			Assert.NotNull(observedServerCert);
			Assert.Equal(EphemeralCertificateSet.CertificateAlgorithmOid, observedServerCert!.PublicKey.Oid.Value);
			Assert.True(PeerCertificateValidation.IsExpectedPeer(
				observedServerCert,
				server.Certificates.ServerPublicKeyPin,
				PeerCertificateValidation.ServerAuthenticationEku,
				DateTime.UtcNow));

			using var channel = ChannelHelper.CreateRemoteChannel(new Uri($"https://127.0.0.1:{port}"), server.Certificates);
			using var grpcClient = new FileGrpcClient(channel);
			await grpcClient.Connect();
			Assert.Equal("Tls13", grpcClient.NegotiatedTlsProtocol);
			Assert.False(string.IsNullOrWhiteSpace(grpcClient.NegotiatedTlsCipherSuite));
			var snapshot = server.GetCryptoSnapshot(grpcClient.NegotiatedTlsProtocol, grpcClient.NegotiatedTlsCipherSuite);
			Assert.Equal(TransportCryptoPosture.PostQuantum, snapshot.Posture);
			Assert.False(snapshot.HighlightNonPqc);
		}
		finally
		{
			observedServerCert?.Dispose();
		}
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Tcp_NegotiatesTls13WithEcdsaP384FallbackAnd256BitCipherSuite()
	{
		Logger.Info("Creating ECDSA P-384 fallback server...");
		using var server = ServerHandle.CreateTcpServer(
			0,
			allowUnsandboxedThumbnails: false,
			certificateAlgorithm: EphemeralCertificateAlgorithm.EcdsaP384);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
		var port = Assert.IsType<int>(server.BoundTcpPort);

		Assert.Equal(EphemeralCertificateAlgorithm.EcdsaP384, server.Certificates.Algorithm);

		// Verify full gRPC mTLS round-trip with the ECDSA P-384 fallback certificate set.
		using (var channel = ChannelHelper.CreateRemoteChannel(new Uri($"https://127.0.0.1:{port}"), server.Certificates))
		using (var grpcClient = new FileGrpcClient(channel))
		{
			await grpcClient.Connect();
			Assert.Equal("Tls13", grpcClient.NegotiatedTlsProtocol);
			Assert.False(string.IsNullOrWhiteSpace(grpcClient.NegotiatedTlsCipherSuite));
			if (OperatingSystem.IsLinux())
			{
				Assert.True(
					grpcClient.NegotiatedTlsCipherSuite is "TLS_AES_256_GCM_SHA384" or "TLS_CHACHA20_POLY1305_SHA256",
					$"Unexpected negotiated TLS cipher suite: {grpcClient.NegotiatedTlsCipherSuite}");
			}

			var snapshot = server.GetCryptoSnapshot(grpcClient.NegotiatedTlsProtocol, grpcClient.NegotiatedTlsCipherSuite);
			Assert.Equal(TransportCryptoPosture.Classical, snapshot.Posture);
			Assert.True(snapshot.HighlightNonPqc);
			Assert.Equal("Non-PQC", snapshot.ShortBadgeText);

			Assert.False(string.IsNullOrWhiteSpace(await grpcClient.GetDefaultPath()));
		}

		using var tcpClient = new TcpClient();
		await tcpClient.ConnectAsync(IPAddress.Loopback, port);
		X509Certificate2? observedServerCert = null;
		using var ssl = new SslStream(
			tcpClient.GetStream(),
			leaveInnerStreamOpen: false,
			(_, certificate, _, _) =>
			{
				observedServerCert = certificate is not null
					? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData())
					: null;
				return true;
			});

		try
		{
			await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
			{
				TargetHost = "localhost",
				EnabledSslProtocols = SslProtocols.Tls13,
				ApplicationProtocols = [SslApplicationProtocol.Http2],
				ClientCertificates = new X509CertificateCollection { server.Certificates.ClientCertificate },
			});

			Assert.Equal(SslProtocols.Tls13, ssl.SslProtocol);
			if (OperatingSystem.IsLinux())
			{
				Assert.Contains(
					ssl.NegotiatedCipherSuite,
					new[] { TlsCipherSuite.TLS_AES_256_GCM_SHA384, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256 });
			}
			Assert.NotNull(observedServerCert);
			Assert.Equal(EphemeralCertificateSet.EcdsaPublicKeyOid, observedServerCert!.PublicKey.Oid.Value);
			Assert.Equal(EphemeralCertificateSet.EcdsaSha384SignatureOid, observedServerCert.SignatureAlgorithm.Value);
			Assert.True(PeerCertificateValidation.IsExpectedPeer(
				observedServerCert,
				server.Certificates.ServerPublicKeyPin,
				PeerCertificateValidation.ServerAuthenticationEku,
				DateTime.UtcNow));
		}
		finally
		{
			observedServerCert?.Dispose();
		}
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Tcp_RefusesTls12Client()
	{
		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateTcpServer(0);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
		var port = Assert.IsType<int>(server.BoundTcpPort);

		using var tcpClient = new TcpClient();
		await tcpClient.ConnectAsync(IPAddress.Loopback, port);
		using var ssl = new SslStream(
			tcpClient.GetStream(),
			leaveInnerStreamOpen: false,
			(_, _, _, _) => true);

		// Omit ClientCertificates so TLS 1.2 protocol rejection is isolated from ML-DSA incompatibility.
		await Assert.ThrowsAnyAsync<Exception>(async () =>
			await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
			{
				TargetHost = "localhost",
				EnabledSslProtocols = SslProtocols.Tls12,
				ApplicationProtocols = [SslApplicationProtocol.Http2],
			}));
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Tcp_Refuses128BitOnlyCipherSuiteClient()
	{
		if (OperatingSystem.IsLinux())
		{
			Logger.Info("Creating server...");
			using var server = ServerHandle.CreateTcpServer(0);
			await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
			var port = Assert.IsType<int>(server.BoundTcpPort);

			using var tcpClient = new TcpClient();
			await tcpClient.ConnectAsync(IPAddress.Loopback, port);
			using var ssl = new SslStream(
				tcpClient.GetStream(),
				leaveInnerStreamOpen: false,
				(_, _, _, _) => true);

			await Assert.ThrowsAnyAsync<Exception>(async () =>
				await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
				{
					TargetHost = "localhost",
					EnabledSslProtocols = SslProtocols.Tls13,
					CipherSuitesPolicy = Create128BitOnlyCipherSuitesPolicy(),
					ApplicationProtocols = [SslApplicationProtocol.Http2],
					ClientCertificates = new X509CertificateCollection { server.Certificates.ClientCertificate },
				}));
		}
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Tcp_OpenSslClient_VerifiesHybridPqTlsKeyExchangeAndMlDsa65OnLinux()
	{
		if (!OperatingSystem.IsLinux() || !MLDsa.IsSupported)
			return;

		var opensslPath = File.Exists("/usr/bin/openssl") ? "/usr/bin/openssl" : "openssl";
		string kemList;
		try
		{
			var probeInfo = new ProcessStartInfo(opensslPath)
			{
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
			};
			probeInfo.ArgumentList.Add("list");
			probeInfo.ArgumentList.Add("-kem-algorithms");
			using var probeProc = Process.Start(probeInfo);
			if (probeProc is null)
				return;
			kemList = await probeProc.StandardOutput.ReadToEndAsync();
			await probeProc.WaitForExitAsync();
			if (probeProc.ExitCode != 0 || !kemList.Contains("X25519MLKEM768", StringComparison.Ordinal))
				return;
		}
		catch
		{
			return;
		}

		using var server = ServerHandle.CreateTcpServer(
			0,
			allowUnsandboxedThumbnails: false,
			certificateAlgorithm: EphemeralCertificateAlgorithm.MlDsa65);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
		var port = Assert.IsType<int>(server.BoundTcpPort);

		var tempDir = Path.Combine(Path.GetTempPath(), $"CrabCommander.OpenSslPq.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(tempDir);
		File.SetUnixFileMode(tempDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		try
		{
			var certPath = Path.Combine(tempDir, "client.crt");
			var keyPath = Path.Combine(tempDir, "client.key");
			File.WriteAllText(certPath, server.Certificates.ClientCertificatePem);
#pragma warning disable SYSLIB5006
			using var clientMlDsaKey = server.Certificates.ClientCertificate.GetMLDsaPrivateKey();
			Assert.NotNull(clientMlDsaKey);
			File.WriteAllText(keyPath, clientMlDsaKey!.ExportPkcs8PrivateKeyPem());
#pragma warning restore SYSLIB5006
			File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

			var sClientInfo = new ProcessStartInfo(opensslPath)
			{
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
			};
			sClientInfo.ArgumentList.Add("s_client");
			sClientInfo.ArgumentList.Add("-connect");
			sClientInfo.ArgumentList.Add($"127.0.0.1:{port}");
			sClientInfo.ArgumentList.Add("-tls1_3");
			sClientInfo.ArgumentList.Add("-cert");
			sClientInfo.ArgumentList.Add(certPath);
			sClientInfo.ArgumentList.Add("-key");
			sClientInfo.ArgumentList.Add(keyPath);
			sClientInfo.ArgumentList.Add("-alpn");
			sClientInfo.ArgumentList.Add("h2");

			using var proc = Process.Start(sClientInfo);
			Assert.NotNull(proc);
			proc!.StandardInput.Close();
			var stdoutTask = proc.StandardOutput.ReadToEndAsync();
			var stderrTask = proc.StandardError.ReadToEndAsync();
			using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
			await proc.WaitForExitAsync(timeoutCts.Token);
			var combinedOutput = $"{await stdoutTask}\n{await stderrTask}";

			Assert.Equal(0, proc.ExitCode);
			Assert.Contains("TLSv1.3", combinedOutput, StringComparison.Ordinal);
			Assert.True(
				combinedOutput.Contains("TLS_AES_256_GCM_SHA384", StringComparison.Ordinal)
				|| combinedOutput.Contains("TLS_CHACHA20_POLY1305_SHA256", StringComparison.Ordinal),
				$"Expected 256-bit TLS 1.3 cipher suite in openssl output:\n{combinedOutput}");
			Assert.True(
				combinedOutput.Contains("mldsa65", StringComparison.OrdinalIgnoreCase)
				|| combinedOutput.Contains("ML-DSA-65", StringComparison.OrdinalIgnoreCase),
				$"Expected ML-DSA-65 peer signature type in openssl output:\n{combinedOutput}");
			Assert.Contains("X25519MLKEM768", combinedOutput, StringComparison.Ordinal);
		}
		finally
		{
			try { System.IO.Directory.Delete(tempDir, true); } catch { }
		}
	}

	[Fact(Timeout = 60000)]
	public async Task ChannelHelper_CreateTlsHandler_RefusesTls12Server()
	{
		using var set = EphemeralCertificateSet.Generate(EphemeralCertificateAlgorithm.EcdsaP384);
		using var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		var port = ((IPEndPoint)listener.LocalEndpoint).Port;

		var acceptTask = Task.Run(async () =>
		{
			using var serverClient = await listener.AcceptTcpClientAsync();
			using var serverSsl = new SslStream(serverClient.GetStream(), leaveInnerStreamOpen: false);
			try
			{
				await serverSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
				{
					ServerCertificate = set.ServerCertificate,
					EnabledSslProtocols = SslProtocols.Tls12,
					ClientCertificateRequired = true,
					RemoteCertificateValidationCallback = (_, _, _, _) => true,
					ApplicationProtocols = [SslApplicationProtocol.Http2],
				});
			}
			catch
			{
			}
		});

		using var handler = ChannelHelper.CreateTlsHandler(set);
		using var http = new HttpClient(handler);
		await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync($"https://127.0.0.1:{port}/"));
		await acceptTask.WaitAsync(TimeSpan.FromSeconds(10));
	}

	[Fact(Timeout = 60000)]
	public async Task ChannelHelper_CreateTlsHandler_Refuses128BitOnlyTls13Server()
	{
		if (OperatingSystem.IsLinux())
		{
			using var set = EphemeralCertificateSet.Generate();
			using var listener = new TcpListener(IPAddress.Loopback, 0);
			listener.Start();
			var port = ((IPEndPoint)listener.LocalEndpoint).Port;

			var acceptTask = Task.Run(async () =>
			{
				using var serverClient = await listener.AcceptTcpClientAsync();
				using var serverSsl = new SslStream(serverClient.GetStream(), leaveInnerStreamOpen: false);
				try
				{
					await serverSsl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
					{
						ServerCertificate = set.ServerCertificate,
						EnabledSslProtocols = SslProtocols.Tls13,
						CipherSuitesPolicy = Create128BitOnlyCipherSuitesPolicy(),
						ClientCertificateRequired = true,
						RemoteCertificateValidationCallback = (_, _, _, _) => true,
						ApplicationProtocols = [SslApplicationProtocol.Http2],
					});
				}
				catch
				{
				}
			});

			using var handler = ChannelHelper.CreateTlsHandler(set);
			using var http = new HttpClient(handler);
			await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync($"https://127.0.0.1:{port}/"));
			await acceptTask.WaitAsync(TimeSpan.FromSeconds(10));
		}
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Uds_ListFiles()
	{
		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateLocalServer();
		Logger.Info("Creating client...");
		using var channel = ChannelHelper.CreateLocalChannel(server.Certificates);
		var client = new FileGrpcClient(channel);
		Logger.Info("Waiting for client to be ready...");
		await client.Connect();
		Logger.Info("Sending request...");
		var response = (await client.GetFiles(_testDirectory)).ToImmutableList();
		Assert.NotEmpty(response);
		foreach (var file in response)
			_testOutputHelper.WriteLine(file.Name);
	}

	[ServerHostFact(Timeout = 60000)]
	public async Task Uds_GetDefaultPath()
	{
		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateLocalServer();
		Logger.Info("Creating client...");
		using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
		Logger.Info("Waiting for client to be ready...");
		await client.Connect();
		Logger.Info("Sending request...");
		var response = await client.GetDefaultPath();
		Assert.NotEmpty(response);
		_testOutputHelper.WriteLine(response);
	}

	// The server requires the client certificate it was pinned to, so a client that presents none
	// cannot reach the provider even though it trusts the server certificate unconditionally.
	[ServerHostFact(Timeout = 60000)]
	public async Task Uds_RefusesAClientWithoutTheCertificate()
	{
		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateLocalServer();

		var handler = new SocketsHttpHandler
		{
			ConnectCallback = new UnixDomainSocketsConnectionFactory(new UnixDomainSocketEndPoint(ChannelHelper.UDS_PATH)).ConnectAsync,
			SslOptions = new SslClientAuthenticationOptions
			{
				EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
				RemoteCertificateValidationCallback = (_, _, _, _) => true,
			},
		};
		using var channel = GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions { HttpHandler = handler });
		var client = new FileGrpcClient(channel);

		await Assert.ThrowsAnyAsync<RpcException>(async () => await client.GetDefaultPath());
	}

	// A client that offers a certificate the server never generated - and trusts the server
	// unconditionally, to isolate the server's own check - is refused by the server.
	[ServerHostFact(Timeout = 60000)]
	public async Task Uds_RefusesACertificateTheServerHasNeverSeen()
	{
		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateLocalServer();
		using var foreign = EphemeralCertificateSet.Generate();

		var handler = new SocketsHttpHandler
		{
			ConnectCallback = new UnixDomainSocketsConnectionFactory(new UnixDomainSocketEndPoint(ChannelHelper.UDS_PATH)).ConnectAsync,
			SslOptions = new SslClientAuthenticationOptions
			{
				EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
				ClientCertificates = new X509CertificateCollection { foreign.ClientCertificate },
				RemoteCertificateValidationCallback = (_, _, _, _) => true,
			},
		};
		using var channel = GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions { HttpHandler = handler });
		var client = new FileGrpcClient(channel);

		await Assert.ThrowsAnyAsync<RpcException>(async () => await client.GetDefaultPath());
	}

	// The local socket is owner-only: the launcher creates its directory 0700 and the server tightens
	// the socket itself to 0600 once it is listening. Mutual TLS is the real gate; this is defence in
	// depth, so it is worth asserting rather than assuming.
	[ServerHostFact(Timeout = 60000)]
	public async Task Uds_IsOwnerOnly()
	{
		if (OperatingSystem.IsWindows())
			return;

		Logger.Info("Creating server...");
		using var server = ServerHandle.CreateLocalServer();

		for (var i = 0; i < 100 && !System.IO.Path.Exists(ChannelHelper.UDS_PATH); i++)
			await Task.Delay(50);
		Assert.True(System.IO.Path.Exists(ChannelHelper.UDS_PATH));

		// The server binds before it tightens the socket, so wait for the mode rather than racing it.
		var expectedSocketMode = System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite;
		var socketMode = System.IO.UnixFileMode.UserRead;
		for (var i = 0; i < 100; i++)
		{
			socketMode = System.IO.File.GetUnixFileMode(ChannelHelper.UDS_PATH);
			if (socketMode == expectedSocketMode)
				break;
			await Task.Delay(50);
		}

		Assert.Equal(expectedSocketMode, socketMode);
		Assert.Equal(
			System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite | System.IO.UnixFileMode.UserExecute,
			System.IO.File.GetUnixFileMode(ChannelHelper.UDS_DIRECTORY));
	}

	public void Dispose()
	{
		try
		{
			System.IO.Directory.Delete(_testDirectory, true);
		}
		catch (Exception ex)
		{
			_testOutputHelper.WriteLine($"Failed to clean up temporary directory: {ex.Message}");
		}
	}

	private static CipherSuitesPolicy Create128BitOnlyCipherSuitesPolicy() =>
		OperatingSystem.IsLinux()
			? new CipherSuitesPolicy([TlsCipherSuite.TLS_AES_128_GCM_SHA256])
			: throw new PlatformNotSupportedException("Custom CipherSuitesPolicy is only supported on Linux.");

	private readonly static ILogger Logger = LoggerFactory.CreateLogger();
}
