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
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;
using Grpc.Core;
using Grpc.Net.Client;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using System.Reactive.Disposables;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// Platform-specific and subprocess cryptography/mTLS integration tests for Linux, Windows
/// (SChannel / CNG PQC / PKCS#12 key container re-import), and macOS (client-side
/// <c>Network.framework</c> TLS 1.3 mTLS with ECDSA P-384 fallback, and server-side rejection).
/// </summary>
[Collection(UdsServerCollection.Name)]
[Trait("Category", "PlatformCrypto")]
public sealed class PlatformCryptoIntegrationTests
{
	private readonly ITestOutputHelper _output;

	public PlatformCryptoIntegrationTests(ITestOutputHelper output) => _output = output;

	[Fact(Timeout = 30000)]
	public async Task ServerGrpc_CheckCapabilitiesSubprocess_ExitsZeroAndMatchesLocalProbe()
	{
		var startInfo = ServerHandle.BuildServerStartInfo(AppContext.BaseDirectory, ["--check-capabilities"]);
		using var proc = Process.Start(startInfo);
		Assert.NotNull(proc);

		var stdoutTask = proc!.StandardOutput.ReadToEndAsync();
		var stderrTask = proc.StandardError.ReadToEndAsync();
		using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		await proc.WaitForExitAsync(timeoutCts.Token);

		var stdout = await stdoutTask;
		var stderr = await stderrTask;
		Assert.True(proc.ExitCode == 0, $"Server.Grpc --check-capabilities exited {proc.ExitCode}: {stderr}");

		Assert.True(RemoteHostCapabilities.TryParseServerCapabilitiesOutput(stdout, out var parsed));
		Assert.NotNull(parsed);

		var local = RuntimeCapabilities.ProbeLocal();
		Assert.Equal(local.SupportsMlDsa65, parsed!.SupportsMlDsa65);
		Assert.Equal(local.SupportsEcdsaP384, parsed.SupportsEcdsaP384);
		Assert.Equal(local.SupportsServerTls13, parsed.SupportsTls13);
		Assert.Equal(local.SupportsCustomCipherSuitesPolicy, parsed.SupportsCustomCipherSuitesPolicy);
		Assert.Equal(local.RuntimeIdentifier, parsed.RuntimeIdentifier);
		_output.WriteLine($"Server.Grpc --check-capabilities: {local.FormatSummary()}");
	}

	[IntegrationFact(IntegrationRequirements.Windows)]
	public void Windows_RuntimeCapabilities_MatchesSChannelAndCngSupport()
	{
		var local = RuntimeCapabilities.ProbeLocal();
		_output.WriteLine($"Windows local capabilities: {local.FormatSummary()}");

		Assert.False(local.SupportsCustomCipherSuitesPolicy);
		Assert.Null(TlsSecurityPolicy.CreateCipherSuitesPolicy());
		Assert.True(local.SupportsEcdsaP384);
		if (!MLDsa.IsSupported)
		{
			Assert.False(local.SupportsMlDsa65);
		}
		Assert.Equal(
			EphemeralCertificateSet.SelectAlgorithm(local.SupportsMlDsa65, local.SupportsMlDsa65),
			EphemeralCertificateSet.PreferredLocalAlgorithm);

		var build = Environment.OSVersion.Version.Build;
		var expectedTls13 = build == 0 || build >= 20348;
		Assert.Equal(expectedTls13, local.SupportsTls13);
		if (expectedTls13)
		{
			Assert.True(local.CanRunMtls);
			local.EnsureLocalRequirementsMet();
		}

		// Verify build < 20348 (Windows 10) is always rejected by capability probing.
		var win10 = RuntimeCapabilities.ProbeLocalCore(
			isMlDsaSupported: () => false,
			isEcdsaP384Supported: () => true,
			probeTls13: () => (false, "TLS 1.3 mTLS is not supported on Windows build 19045 (requires Windows 11 or Windows Server 2022 build 20348+)."),
			supportsCustomCipherSuitesPolicy: () => false,
			osDescription: "Microsoft Windows 10.0.19045",
			runtimeIdentifier: "win-x64");
		Assert.False(win10.CanRunMtls);
		Assert.Throws<PlatformNotSupportedException>(() => win10.EnsureLocalRequirementsMet());
	}

	[IntegrationFact(IntegrationRequirements.Windows)]
	public void Windows_EphemeralCertificates_Pkcs12ContainerReimport_WorksForEcdsaP384AndMlDsa()
	{
		VerifyCertificateRoundTrip(EphemeralCertificateAlgorithm.EcdsaP384);

#pragma warning disable SYSLIB5006
		if (MLDsa.IsSupported)
		{
			VerifyCertificateRoundTrip(EphemeralCertificateAlgorithm.MlDsa65);
		}
#pragma warning restore SYSLIB5006

		// Verify pure-managed DER OID pre-check fails fast if ML-DSA is unsupported on the host.
		var syntheticMlDsaPem = PemEncoding.WriteString(
			"CERTIFICATE",
			[0x30, 0x0F, 0x30, 0x0D, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x03, 0x12, 0x05, 0x00]);
		Assert.Throws<PlatformNotSupportedException>(() =>
			EphemeralCertificateSet.LoadServerCertificate(syntheticMlDsaPem, string.Empty, mlDsaSupported: false));
	}

	[IntegrationFact(IntegrationRequirements.Windows, Timeout = 60000)]
	public async Task Windows_TcpMtls_NegotiatesTls13_EnforcesPinning_AndRejectsTls12()
	{
		await VerifyTcpMtlsOnCurrentOsAsync(EphemeralCertificateAlgorithm.EcdsaP384);

		if (RuntimeCapabilities.ProbeLocal().SupportsMlDsa65)
		{
			await VerifyTcpMtlsOnCurrentOsAsync(EphemeralCertificateAlgorithm.MlDsa65);
		}
	}

	[IntegrationFact(IntegrationRequirements.Windows, Timeout = 60000)]
	public async Task Windows_LocalUdsServer_MtlsRoundTrip_AndCryptoTelemetry()
	{
		using var server = ServerHandle.CreateLocalServer();
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));

		using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
		await client.Connect();

		Assert.Equal("Tls13", client.NegotiatedTlsProtocol);
		Assert.False(string.IsNullOrWhiteSpace(client.NegotiatedTlsCipherSuite));
		Assert.False(string.IsNullOrWhiteSpace(await client.GetDefaultPath()));

		var snapshot = server.GetCryptoSnapshot(client.NegotiatedTlsProtocol, client.NegotiatedTlsCipherSuite);
		Assert.False(snapshot.IsRemote);
		Assert.Equal(EphemeralCertificateSet.PreferredLocalAlgorithm, snapshot.Tls!.CertificateAlgorithm);
		_output.WriteLine($"Windows local UDS mTLS: {snapshot.FormatInlineTransportSummary()} ({client.NegotiatedTlsCipherSuite})");
	}

	[IntegrationFact(IntegrationRequirements.MacOs)]
	public void MacOs_RuntimeCapabilities_ReportsAppleCryptoEcdsaP384Fallback()
	{
		var local = RuntimeCapabilities.ProbeLocal();
		_output.WriteLine($"macOS local capabilities: {local.FormatSummary()}");

		Assert.True(local.SupportsTls13);
		Assert.False(local.SupportsServerTls13);
		Assert.True(local.SupportsEcdsaP384);
		Assert.True(local.CanRunMtls);
		Assert.False(local.CanRunServerMtls);
		Assert.False(local.SupportsCustomCipherSuitesPolicy);
		Assert.Null(TlsSecurityPolicy.CreateCipherSuitesPolicy());
		Assert.StartsWith("osx-", local.RuntimeIdentifier, StringComparison.OrdinalIgnoreCase);

		var expectedAlg = local.SupportsMlDsa65
			? EphemeralCertificateAlgorithm.MlDsa65
			: EphemeralCertificateAlgorithm.EcdsaP384;
		Assert.Equal(expectedAlg, local.PreferredCertificateAlgorithm);
		local.EnsureLocalRequirementsMet();
		Assert.Throws<PlatformNotSupportedException>(() => local.EnsureServerRequirementsMet());
		Assert.Throws<PlatformNotSupportedException>(() => ServerHandle.CreateLocalServer());
	}

	[IntegrationFact(IntegrationRequirements.MacOs)]
	public void MacOs_EphemeralCertificates_EcdsaP384RoundTrip_AndMlDsaDerOidFailFast()
	{
		VerifyCertificateRoundTrip(EphemeralCertificateAlgorithm.EcdsaP384);

		var syntheticMlDsaPem = PemEncoding.WriteString(
			"CERTIFICATE",
			[0x30, 0x0F, 0x30, 0x0D, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x03, 0x12, 0x05, 0x00]);
		var ex = Assert.Throws<PlatformNotSupportedException>(() =>
			EphemeralCertificateSet.LoadServerCertificate(syntheticMlDsaPem, string.Empty, mlDsaSupported: false));
		Assert.Contains("ML-DSA-65", ex.Message, StringComparison.Ordinal);
	}

	[IntegrationFact(IntegrationRequirements.MacOs, Timeout = 60000)]
	public async Task MacOs_Tls13ClientMtls_ConnectsToOpenSslTls13Server()
	{
		var opensslPath = FindMacOsOpenSsl();
		Assert.False(string.IsNullOrWhiteSpace(opensslPath), "OpenSSL 3+ binary is required to verify macOS TLS 1.3 mTLS client support.");

		using var certificates = EphemeralCertificateSet.Generate(EphemeralCertificateAlgorithm.EcdsaP384);
		var tempDir = Path.Combine(Path.GetTempPath(), $"CrabCommander.MacOpenSsl.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(tempDir);
		if (!OperatingSystem.IsWindows())
			File.SetUnixFileMode(tempDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

		try
		{
			var serverCertPath = Path.Combine(tempDir, "server.crt");
			var serverKeyPath = Path.Combine(tempDir, "server.key");
			var clientCertPath = Path.Combine(tempDir, "client.crt");
			File.WriteAllText(serverCertPath, certificates.ServerCertificatePem);
			File.WriteAllText(serverKeyPath, certificates.ServerPrivateKeyPem);
			if (!OperatingSystem.IsWindows())
				File.SetUnixFileMode(serverKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
			File.WriteAllText(clientCertPath, certificates.ClientCertificatePem);

			// 1. Verify macOS Network.framework client establishes mutual TLS 1.3 with HTTP/2 ALPN and SPKI pinning.
			var tls13AlpnPort = GetFreeLoopbackPort();
			using (var tls13Server = await StartOpenSslServerAsync(
				opensslPath!, tls13AlpnPort, serverCertPath, serverKeyPath, clientCertPath, tlsFlag: "-tls1_3", wwwMode: false))
			{
				using var tcpClient = await ConnectWithRetryAsync(IPAddress.Loopback, tls13AlpnPort, TimeSpan.FromSeconds(10));
				using var ssl = new SslStream(
					tcpClient.GetStream(),
					leaveInnerStreamOpen: false,
					(_, certificate, _, _) => ChannelHelper.ValidateServerCertificate(certificate, certificates.ServerPublicKeyPin));

				await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
				{
					TargetHost = "localhost",
					EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
					ClientCertificates = new X509CertificateCollection { certificates.ClientCertificate },
					ApplicationProtocols = [SslApplicationProtocol.Http2],
				});

				Assert.Equal(SslProtocols.Tls13, ssl.SslProtocol);
				Assert.True(ssl.IsMutuallyAuthenticated);
				Assert.Equal(SslApplicationProtocol.Http2, ssl.NegotiatedApplicationProtocol);
				_output.WriteLine($"macOS Network.framework TLS 1.3 mTLS (ALPN h2) succeeded: {ssl.NegotiatedCipherSuite}");
			}

			// 2. Verify real ChannelHelper.CreateTlsHandler + HttpClient enforces mTLS + pinning against OpenSSL -www.
			var tls13HttpPort = GetFreeLoopbackPort();
			using var foreign = EphemeralCertificateSet.Generate(EphemeralCertificateAlgorithm.EcdsaP384);
			using (var tls13HttpServer = await StartOpenSslServerAsync(
				opensslPath!, tls13HttpPort, serverCertPath, serverKeyPath, clientCertPath, tlsFlag: "-tls1_3", wwwMode: true))
			{
				using (var validHandler = ChannelHelper.CreateTlsHandler(certificates))
				using (var validHttp = new HttpClient(validHandler))
				{
					using var response = await validHttp.GetAsync($"https://127.0.0.1:{tls13HttpPort}/");
					Assert.Equal(HttpStatusCode.OK, response.StatusCode);
					var body = await response.Content.ReadAsStringAsync();
					Assert.Contains("TLSv1.3", body, StringComparison.OrdinalIgnoreCase);
				}

				// Server SPKI pin mismatch must be rejected by ChannelHelper.CreateTlsHandler.
				using (var wrongPinHandler = ChannelHelper.CreateTlsHandler(foreign))
				using (var wrongPinHttp = new HttpClient(wrongPinHandler))
				{
					await Assert.ThrowsAsync<HttpRequestException>(() => wrongPinHttp.GetAsync($"https://127.0.0.1:{tls13HttpPort}/"));
				}

				// Missing client certificate must be rejected by the OpenSSL TLS 1.3 server.
				using (var noCertHandler = new SocketsHttpHandler
				{
					UseProxy = false,
					SslOptions = new SslClientAuthenticationOptions
					{
						EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
						RemoteCertificateValidationCallback = (_, _, _, _) => true,
					},
				})
				using (var noCertHttp = new HttpClient(noCertHandler))
				{
					await Assert.ThrowsAsync<HttpRequestException>(() => noCertHttp.GetAsync($"https://127.0.0.1:{tls13HttpPort}/"));
				}

				// Unpinned foreign client certificate must be rejected by the OpenSSL TLS 1.3 server.
				using (var foreignClientHandler = new SocketsHttpHandler
				{
					UseProxy = false,
					SslOptions = new SslClientAuthenticationOptions
					{
						EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
						ClientCertificates = new X509CertificateCollection { foreign.ClientCertificate },
						RemoteCertificateValidationCallback = (_, _, _, _) => true,
					},
				})
				using (var foreignClientHttp = new HttpClient(foreignClientHandler))
				{
					await Assert.ThrowsAsync<HttpRequestException>(() => foreignClientHttp.GetAsync($"https://127.0.0.1:{tls13HttpPort}/"));
				}
			}

			// 3. Verify macOS client (both ChannelHelper HttpClient and raw SslStream) rejects a TLS 1.2-only server.
			var tls12Port = GetFreeLoopbackPort();
			using (var tls12Server = await StartOpenSslServerAsync(
				opensslPath!, tls12Port, serverCertPath, serverKeyPath, clientCertPath, tlsFlag: "-tls1_2", wwwMode: true))
			{
				using (var handler = ChannelHelper.CreateTlsHandler(certificates))
				using (var http = new HttpClient(handler))
				{
					await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"https://127.0.0.1:{tls12Port}/"));
				}

				using var tcpClient = await ConnectWithRetryAsync(IPAddress.Loopback, tls12Port, TimeSpan.FromSeconds(10));
				using var ssl = new SslStream(
					tcpClient.GetStream(),
					leaveInnerStreamOpen: false,
					(_, certificate, _, _) => ChannelHelper.ValidateServerCertificate(certificate, certificates.ServerPublicKeyPin));

				await Assert.ThrowsAnyAsync<Exception>(() =>
					ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
					{
						TargetHost = "localhost",
						EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
						ClientCertificates = new X509CertificateCollection { certificates.ClientCertificate },
					}));
			}
		}
		finally
		{
			try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
		}
	}

	[IntegrationFact(IntegrationRequirements.MacOs, Timeout = 30000)]
	public async Task MacOs_RemoteHostProbeScript_DetectsDarwinArchitectureAndRejectsRemoteServer()
	{
		var psi = new ProcessStartInfo("/bin/sh")
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};
		psi.ArgumentList.Add("-c");
		psi.ArgumentList.Add(RemoteHostCapabilities.PosixProbeScript);

		using var proc = Process.Start(psi);
		Assert.NotNull(proc);
		var stdout = await proc!.StandardOutput.ReadToEndAsync();
		var stderr = await proc.StandardError.ReadToEndAsync();
		await proc.WaitForExitAsync();

		Assert.True(proc.ExitCode == 0, $"POSIX probe script failed ({proc.ExitCode}): {stderr}");

		var parsed = RemoteHostCapabilities.ParseShellProbeOutput(stdout);
		Assert.Equal("Darwin", parsed.OsName);
		Assert.True(parsed.DetectedRid is "osx-arm64" or "osx-x64", $"Unexpected macOS RID: {parsed.DetectedRid}");
		Assert.True(parsed.HashTool is "shasum" or "sha256sum", $"Unexpected macOS hash tool: {parsed.HashTool}");
		Assert.True(parsed.HasGzip);
		Assert.False(parsed.SupportsTls13);
		Assert.Throws<PlatformNotSupportedException>(() => parsed.EnsureSupported());
		_output.WriteLine($"macOS remote SSH probe simulation: {parsed.FormatSummary()}");
	}

	[IntegrationFact(IntegrationRequirements.MacOs, Timeout = 30000)]
	public async Task MacOs_ServerGrpcSubprocess_ExitsWithUnsupportedEnvironmentCode()
	{
		var startInfo = ServerHandle.BuildServerStartInfo(AppContext.BaseDirectory, ["--tcp_port", "0"]);
		using var proc = Process.Start(startInfo);
		Assert.NotNull(proc);

		var stdoutTask = proc!.StandardOutput.ReadToEndAsync();
		var stderrTask = proc.StandardError.ReadToEndAsync();
		using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		await proc.WaitForExitAsync(timeoutCts.Token);

		var stdout = await stdoutTask;
		var stderr = await stderrTask;
		Assert.Equal(RuntimeCapabilities.UnsupportedEnvironmentExitCode, proc.ExitCode);
		Assert.Contains("macOS", stderr, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("TLS 1.3", stderr, StringComparison.OrdinalIgnoreCase);
		_output.WriteLine($"Server.Grpc on macOS exited {proc.ExitCode}: {stderr.Trim()} (stdout: {stdout.Trim()})");
	}

	[IntegrationFact(IntegrationRequirements.MacOs, Timeout = 30000)]
	public async Task MacOs_InProcessLocalMode_ListsReadsAndDrivesWithoutSpawningServerGrpc()
	{
		var tempRoot = Path.Combine(Path.GetTempPath(), $"CrabCommander.MacLocal.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(tempRoot);
		var dbPath = Path.Combine(tempRoot, "settings.db");
		var testFile = Path.Combine(tempRoot, "hello.txt");
		await File.WriteAllTextAsync(testFile, "hello macos");

		try
		{
			var settingsService = new SettingsService(() =>
			{
				var opts = new DbContextOptionsBuilder<SettingsDbContext>()
					.UseSqlite($"Data Source={dbPath}")
					.Options;
				return new SettingsDbContext(opts);
			});
			settingsService.Load();

			using var selector = new ServerSelectorViewModel(new DialogService(), settingsService);
			Assert.True(selector.UseInProcessLocalProvider);
			Assert.DoesNotContain("osx-arm64", selector.TargetPlatforms);
			Assert.DoesNotContain("osx-x64", selector.TargetPlatforms);

			var localProvider = new LocalFileProvider();
			using var main = new MainViewModel(
				localProvider,
				Disposable.Empty,
				new DialogService(),
				settingsService: null,
				themeCatalog: null,
				serverKey: ServerScopeKey.Local,
				alreadyConnected: true);

			Assert.True(main.CanOpenFilesLocally);
			Assert.Equal(ConnectionCryptoSnapshot.Unknown, main.ConnectionCrypto);
			Assert.False(main.IsNonPqcConnection);

			var listing = await localProvider.GetDirectoryListing(tempRoot);
			Assert.Contains(listing.Entries, e => e.Name == "hello.txt");

			var range = await localProvider.ReadFileRange(testFile, 0, 64);
			Assert.Equal("hello macos", System.Text.Encoding.UTF8.GetString(range.Data));

			var drives = await localProvider.GetDrives();
			Assert.Contains(drives, d => d.RootPath == "/");
		}
		finally
		{
			try { System.IO.Directory.Delete(tempRoot, recursive: true); } catch { }
		}
	}

	private static string? FindMacOsOpenSsl()
	{
		string[] candidates =
		[
			"/opt/homebrew/opt/openssl@3/bin/openssl",
			"/usr/local/opt/openssl@3/bin/openssl",
			"openssl",
		];

		foreach (var candidate in candidates)
		{
			if (candidate.Contains('/') && !File.Exists(candidate))
				continue;

			try
			{
				var psi = new ProcessStartInfo(candidate)
				{
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true,
				};
				psi.ArgumentList.Add("version");
				using var proc = Process.Start(psi);
				if (proc is null)
					continue;
				var ver = proc.StandardOutput.ReadToEnd();
				proc.WaitForExit(3000);
				if (proc.ExitCode == 0 && ver.StartsWith("OpenSSL ", StringComparison.OrdinalIgnoreCase))
					return candidate;
			}
			catch
			{
			}
		}

		return null;
	}

	private static int GetFreeLoopbackPort()
	{
		using var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		return ((IPEndPoint)listener.LocalEndpoint).Port;
	}

	private static async Task<OpenSslServerProcess> StartOpenSslServerAsync(
		string opensslPath,
		int port,
		string serverCertPath,
		string serverKeyPath,
		string clientCertPath,
		string tlsFlag,
		bool wwwMode)
	{
		var psi = new ProcessStartInfo(opensslPath)
		{
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
		};
		psi.ArgumentList.Add("s_server");
		psi.ArgumentList.Add("-accept");
		psi.ArgumentList.Add($"127.0.0.1:{port}");
		psi.ArgumentList.Add("-cert");
		psi.ArgumentList.Add(serverCertPath);
		psi.ArgumentList.Add("-key");
		psi.ArgumentList.Add(serverKeyPath);
		psi.ArgumentList.Add("-CAfile");
		psi.ArgumentList.Add(clientCertPath);
		psi.ArgumentList.Add("-Verify");
		psi.ArgumentList.Add("1");
		psi.ArgumentList.Add("-verify_return_error");
		if (wwwMode)
		{
			psi.ArgumentList.Add("-www");
		}
		else
		{
			psi.ArgumentList.Add("-alpn");
			psi.ArgumentList.Add("h2");
		}
		psi.ArgumentList.Add(tlsFlag);

		var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start openssl s_server.");
		var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var stderrLines = new System.Text.StringBuilder();

		_ = Task.Run(async () =>
		{
			try
			{
				while (await proc.StandardOutput.ReadLineAsync() is { } line)
				{
					if (line.Contains("ACCEPT", StringComparison.Ordinal))
					{
						readyTcs.TrySetResult();
					}
				}
			}
			catch
			{
			}
			finally
			{
				readyTcs.TrySetResult();
			}
		});

		_ = Task.Run(async () =>
		{
			try
			{
				while (await proc.StandardError.ReadLineAsync() is { } line)
				{
					lock (stderrLines)
					{
						stderrLines.AppendLine(line);
					}
				}
			}
			catch
			{
			}
		});

		var wrapper = new OpenSslServerProcess(proc);
		try
		{
			await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
			if (proc.HasExited)
			{
				string errText;
				lock (stderrLines)
				{
					errText = stderrLines.ToString();
				}
				throw new InvalidOperationException($"openssl s_server exited early with code {proc.ExitCode}: {errText}");
			}
			return wrapper;
		}
		catch
		{
			wrapper.Dispose();
			throw;
		}
	}

	private static async Task<TcpClient> ConnectWithRetryAsync(IPAddress address, int port, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (true)
		{
			var client = new TcpClient();
			try
			{
				await client.ConnectAsync(address, port);
				return client;
			}
			catch (SocketException) when (DateTime.UtcNow < deadline)
			{
				client.Dispose();
				await Task.Delay(50);
			}
			catch
			{
				client.Dispose();
				throw;
			}
		}
	}

	private sealed class OpenSslServerProcess(Process process) : IDisposable
	{
		public void Dispose()
		{
			try
			{
				if (!process.HasExited)
					process.Kill(entireProcessTree: true);
			}
			catch
			{
			}
			process.Dispose();
		}
	}

	private void VerifyCertificateRoundTrip(EphemeralCertificateAlgorithm algorithm)
	{
		using var set = EphemeralCertificateSet.Generate(algorithm);
		Assert.Equal(algorithm, set.Algorithm);
		Assert.Equal(SHA384.HashSizeInBytes, set.ServerPublicKeyPin.Length);
		Assert.Equal(SHA384.HashSizeInBytes, set.ClientPublicKeyPin.Length);

		using var frame = new MemoryStream();
		CertificateFrame.Write(frame, set.ServerCertificatePem, set.ServerPrivateKeyPem, set.ClientCertificatePem);
		frame.Position = 0;

		var material = CertificateFrame.Read(frame, TimeSpan.FromSeconds(5));
		using var serverCert = EphemeralCertificateSet.LoadServerCertificate(material.ServerCertificatePem, material.ServerPrivateKeyPem);
		using var clientCert = EphemeralCertificateSet.LoadCertificate(material.ClientCertificatePem);

		Assert.True(serverCert.HasPrivateKey);
		Assert.True(PeerCertificateValidation.IsExpectedPeer(
			serverCert,
			set.ServerPublicKeyPin,
			PeerCertificateValidation.ServerAuthenticationEku,
			DateTime.UtcNow));
		Assert.True(PeerCertificateValidation.IsExpectedPeer(
			clientCert,
			set.ClientPublicKeyPin,
			PeerCertificateValidation.ClientAuthenticationEku,
			DateTime.UtcNow));
	}

	private async Task VerifyTcpMtlsOnCurrentOsAsync(EphemeralCertificateAlgorithm algorithm)
	{
		using var server = ServerHandle.CreateTcpServer(
			0,
			allowUnsandboxedThumbnails: false,
			certificateAlgorithm: algorithm);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
		var port = Assert.IsType<int>(server.BoundTcpPort);
		var address = new Uri($"https://127.0.0.1:{port}");

		// 1. Valid mTLS connection & telemetry.
		using (var channel = ChannelHelper.CreateRemoteChannel(address, server.Certificates))
		using (var client = new FileGrpcClient(channel))
		{
			await client.Connect();
			Assert.Equal("Tls13", client.NegotiatedTlsProtocol);
			Assert.False(string.IsNullOrWhiteSpace(client.NegotiatedTlsCipherSuite));
			Assert.False(string.IsNullOrWhiteSpace(await client.GetDefaultPath()));

			var snapshot = server.GetCryptoSnapshot(client.NegotiatedTlsProtocol, client.NegotiatedTlsCipherSuite);
			if (algorithm == EphemeralCertificateAlgorithm.EcdsaP384)
			{
				Assert.True(snapshot.HighlightNonPqc);
				Assert.Equal(ConnectionCryptoSeverity.NonPqcWarning, snapshot.Severity);
			}
			else
			{
				var expectedSeverity = snapshot.Tls!.IsCipher256Bit == false
					? ConnectionCryptoSeverity.NonPqcWarning
					: ConnectionCryptoSeverity.PostQuantum;
				Assert.Equal(expectedSeverity, snapshot.Severity);
			}
			_output.WriteLine($"{algorithm} TCP mTLS: {snapshot.FormatInlineTransportSummary()} ({client.NegotiatedTlsCipherSuite})");
		}

		// 2. Reject TLS 1.2 client.
		using (var tcpClient = new TcpClient())
		{
			await tcpClient.ConnectAsync(IPAddress.Loopback, port);
			using var ssl = new SslStream(tcpClient.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
			await Assert.ThrowsAnyAsync<Exception>(() =>
				ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
				{
					TargetHost = "localhost",
					EnabledSslProtocols = SslProtocols.Tls12,
					ApplicationProtocols = [SslApplicationProtocol.Http2],
				}));
		}

		// 3. Reject missing client certificate.
		using (var noCertHandler = new SocketsHttpHandler
		{
			SslOptions = new SslClientAuthenticationOptions
			{
				EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
				RemoteCertificateValidationCallback = (_, _, _, _) => true,
			},
		})
		using (var noCertChannel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { HttpHandler = noCertHandler }))
		using (var noCertClient = new FileGrpcClient(noCertChannel))
		{
			await Assert.ThrowsAnyAsync<RpcException>(() => noCertClient.GetDefaultPath());
		}

		// 4. Reject unpinned foreign client certificate.
		using var foreign = EphemeralCertificateSet.Generate(algorithm);
		using (var foreignHandler = new SocketsHttpHandler
		{
			SslOptions = new SslClientAuthenticationOptions
			{
				EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
				ClientCertificates = new X509CertificateCollection { foreign.ClientCertificate },
				RemoteCertificateValidationCallback = (_, _, _, _) => true,
			},
		})
		using (var foreignChannel = GrpcChannel.ForAddress(address, new GrpcChannelOptions { HttpHandler = foreignHandler }))
		using (var foreignClient = new FileGrpcClient(foreignChannel))
		{
			await Assert.ThrowsAnyAsync<RpcException>(() => foreignClient.GetDefaultPath());
		}
	}
}
