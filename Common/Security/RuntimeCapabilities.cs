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

using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace CrabCommander.Common.Security;

/// <summary>
/// Snapshot of cryptographic and TLS transport capabilities detected on the local host.
/// </summary>
public sealed record LocalHostCapabilities(
	string OsDescription,
	string RuntimeIdentifier,
	bool SupportsMlDsa65,
	bool SupportsEcdsaP384,
	bool SupportsTls13,
	bool SupportsCustomCipherSuitesPolicy,
	string? Tls13UnsupportedReason,
	bool SupportsServerTls13 = true,
	string? ServerTls13UnsupportedReason = null)
{
	/// <summary>Best ephemeral mTLS certificate algorithm usable on this host.</summary>
	public EphemeralCertificateAlgorithm PreferredCertificateAlgorithm =>
		EphemeralCertificateSet.SelectAlgorithm(SupportsMlDsa65, SupportsMlDsa65);

	/// <summary>True when this host can establish client-side TLS 1.3 mTLS connections with either ML-DSA-65 or ECDSA P-384.</summary>
	public bool CanRunMtls => SupportsTls13 && (SupportsMlDsa65 || SupportsEcdsaP384);

	/// <summary>True when this host can run <c>Server.Grpc</c> with server-side TLS 1.3 mTLS.</summary>
	public bool CanRunServerMtls => SupportsServerTls13 && (SupportsMlDsa65 || SupportsEcdsaP384);

	/// <summary>Human-readable summary suitable for startup logs.</summary>
	public string FormatSummary()
	{
		var certMode = SupportsMlDsa65
			? "ML-DSA-65 (post-quantum)"
			: SupportsEcdsaP384
				? "ECDSA P-384 (classical fallback; ML-DSA unavailable)"
				: "none";
		var cipherMode = SupportsCustomCipherSuitesPolicy
			? "256-bit TLS 1.3 cipher policy"
			: "OS-managed TLS 1.3 ciphers";
		var tls13Label = SupportsTls13
			? (SupportsServerTls13 ? "yes" : "client-only")
			: "no";
		return $"{OsDescription} ({RuntimeIdentifier}); TLS 1.3={tls13Label}; cert={certMode}; {cipherMode}";
	}

	/// <summary>Key-value representation emitted by <c>Server.Grpc --check-capabilities</c>.</summary>
	public string FormatMachineReadable() =>
		string.Join(
			'\n',
			$"mldsa65={(SupportsMlDsa65 ? "true" : "false")}",
			$"ecdsap384={(SupportsEcdsaP384 ? "true" : "false")}",
			$"tls13={(SupportsServerTls13 ? "true" : "false")}",
			$"cipher_policy={(SupportsCustomCipherSuitesPolicy ? "true" : "false")}",
			$"rid={RuntimeIdentifier}",
			$"os={OsDescription.Replace('\r', ' ').Replace('\n', ' ')}");

	/// <summary>
	/// Throws <see cref="PlatformNotSupportedException"/> with an actionable remediation message if
	/// the local host cannot run client-side TLS 1.3 mTLS at all.
	/// </summary>
	public void EnsureLocalRequirementsMet()
	{
		if (!SupportsTls13)
		{
			throw new PlatformNotSupportedException(
				Tls13UnsupportedReason
				?? "TLS 1.3 is not supported by the current OS cryptography stack (requires OpenSSL 1.1.1+ on Linux, macOS, or Windows 11 / Server 2022+).");
		}

		if (!SupportsMlDsa65 && !SupportsEcdsaP384)
		{
			throw new PlatformNotSupportedException(
				"Neither post-quantum ML-DSA-65 nor fallback ECDSA P-384 certificates are supported by the current OS cryptography provider.");
		}
	}

	/// <summary>
	/// Throws <see cref="PlatformNotSupportedException"/> with an actionable remediation message if
	/// the local host cannot run <c>Server.Grpc</c> over TLS 1.3 mTLS.
	/// </summary>
	public void EnsureServerRequirementsMet()
	{
		if (!SupportsServerTls13)
		{
			throw new PlatformNotSupportedException(
				ServerTls13UnsupportedReason
				?? Tls13UnsupportedReason
				?? "Server-side TLS 1.3 is not supported by the current OS cryptography stack (requires OpenSSL 1.1.1+ on Linux or Windows 11 / Server 2022+).");
		}

		if (!SupportsMlDsa65 && !SupportsEcdsaP384)
		{
			throw new PlatformNotSupportedException(
				"Neither post-quantum ML-DSA-65 nor fallback ECDSA P-384 certificates are supported by the current OS cryptography provider.");
		}
	}
}

/// <summary>
/// Eagerly probes the local runtime for TLS 1.3, ML-DSA-65, ECDSA P-384, and cipher-policy support
/// so unsupported environments fail fast at startup with actionable messages.
/// </summary>
public static class RuntimeCapabilities
{
	/// <summary>Process exit code returned by <c>Server.Grpc</c> when host TLS/crypto prerequisites are missing.</summary>
	public const int UnsupportedEnvironmentExitCode = 2;

	private static readonly Lazy<LocalHostCapabilities> CachedLocal = new(ProbeLocalUncached);

	/// <summary>Returns the cached capability snapshot for the current host.</summary>
	public static LocalHostCapabilities ProbeLocal() => CachedLocal.Value;

	private static LocalHostCapabilities ProbeLocalUncached() =>
		ProbeLocalCore(
			ProbeTlsMlDsa65Support,
			ProbeEcdsaP384Support,
			ProbeTls13Support,
			ProbeCipherSuitesPolicySupport,
			RuntimeInformation.OSDescription,
			RuntimeInformation.RuntimeIdentifier,
			ProbeServerTls13Support);

	internal static LocalHostCapabilities ProbeLocalCore(
		Func<bool> isMlDsaSupported,
		Func<bool> isEcdsaP384Supported,
		Func<(bool Supported, string? UnsupportedReason)> probeTls13,
		Func<bool> supportsCustomCipherSuitesPolicy,
		string osDescription,
		string runtimeIdentifier,
		Func<(bool Supported, string? UnsupportedReason)>? probeServerTls13 = null)
	{
		var mlDsa = isMlDsaSupported();
		var ecdsaP384 = isEcdsaP384Supported();
		var (tls13Supported, tls13Reason) = probeTls13();
		var (serverTls13Supported, serverTls13Reason) = (probeServerTls13 ?? probeTls13)();
		var cipherPolicy = supportsCustomCipherSuitesPolicy();

		return new LocalHostCapabilities(
			OsDescription: osDescription,
			RuntimeIdentifier: runtimeIdentifier,
			SupportsMlDsa65: mlDsa,
			SupportsEcdsaP384: ecdsaP384,
			SupportsTls13: tls13Supported,
			SupportsCustomCipherSuitesPolicy: cipherPolicy,
			Tls13UnsupportedReason: tls13Reason,
			SupportsServerTls13: serverTls13Supported,
			ServerTls13UnsupportedReason: serverTls13Reason);
	}

	private static bool ProbeEcdsaP384Support()
	{
		try
		{
			using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
			return ecdsa is not null;
		}
		catch (PlatformNotSupportedException)
		{
			return false;
		}
		catch (CryptographicException)
		{
			return false;
		}
	}

	private static readonly Lazy<bool> CachedTlsMlDsa65Support = new(ProbeTlsMlDsa65SupportUncached);

	/// <summary>
	/// Probes whether the current host's TLS 1.3 stack can actually complete a mutual TLS
	/// handshake using ML-DSA-65 certificates (Windows CNG may report <c>MLDsa.IsSupported</c>
	/// even when SChannel rejects ML-DSA-65 certificates during TLS 1.3 negotiation).
	/// </summary>
	internal static bool ProbeTlsMlDsa65Support() => CachedTlsMlDsa65Support.Value;

	private static bool ProbeTlsMlDsa65SupportUncached()
	{
		if (!MLDsa.IsSupported || OperatingSystem.IsMacOS())
		{
			return false;
		}

		try
		{
			return Task.Run(ProbeTlsMlDsa65HandshakeAsync).GetAwaiter().GetResult();
		}
		catch
		{
			return false;
		}
	}

	internal static async Task<bool> RunLoopbackHandshakeProbeAsync(
		Func<Stream, CancellationToken, Task<bool>> serverHandshake,
		Func<Stream, CancellationToken, Task<bool>> clientHandshake,
		TimeSpan timeout)
	{
		var (serverPipe, clientPipe) = LoopbackMemoryStream.CreatePair();
		using var cts = new CancellationTokenSource(timeout);

		static async Task<bool> RunSideAsync(
			Func<Stream, CancellationToken, Task<bool>> handshake,
			LoopbackMemoryStream ownPipe,
			CancellationTokenSource sharedCts)
		{
			try
			{
				var ok = await handshake(ownPipe, sharedCts.Token).ConfigureAwait(false);
				if (!ok)
				{
					ownPipe.CompleteWrites();
					try { sharedCts.Cancel(); } catch (ObjectDisposedException) { }
				}
				return ok;
			}
			catch
			{
				ownPipe.CompleteWrites();
				try { sharedCts.Cancel(); } catch (ObjectDisposedException) { }
				throw;
			}
		}

		try
		{
			var serverTask = RunSideAsync(serverHandshake, serverPipe, cts);
			var clientTask = RunSideAsync(clientHandshake, clientPipe, cts);

			var results = await Task.WhenAll(serverTask, clientTask).ConfigureAwait(false);
			return results[0] && results[1];
		}
		catch
		{
			return false;
		}
		finally
		{
			serverPipe.CompleteWrites();
			clientPipe.CompleteWrites();
		}
	}

	private static async Task<bool> ProbeTlsMlDsa65HandshakeAsync()
	{
		using var certificates = EphemeralCertificateSet.Generate(EphemeralCertificateAlgorithm.MlDsa65);
		using var serverCertificate = EphemeralCertificateSet.LoadServerCertificate(
			certificates.ServerCertificatePem,
			certificates.ServerPrivateKeyPem);

		return await RunLoopbackHandshakeProbeAsync(
			async (serverPipe, ct) =>
			{
				await using var serverSsl = new SslStream(serverPipe, leaveInnerStreamOpen: true, (_, _, _, _) => true);
				await serverSsl.AuthenticateAsServerAsync(
					new SslServerAuthenticationOptions
					{
						ServerCertificate = serverCertificate,
						ClientCertificateRequired = true,
						EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
						ApplicationProtocols = [SslApplicationProtocol.Http2],
					},
					ct).ConfigureAwait(false);
				return serverSsl.SslProtocol == SslProtocols.Tls13;
			},
			async (clientPipe, ct) =>
			{
				await using var clientSsl = new SslStream(clientPipe, leaveInnerStreamOpen: true, (_, _, _, _) => true);
				await clientSsl.AuthenticateAsClientAsync(
					new SslClientAuthenticationOptions
					{
						TargetHost = "localhost",
						ClientCertificates = new X509CertificateCollection { certificates.ClientCertificate },
						EnabledSslProtocols = TlsSecurityPolicy.AllowedProtocols,
						ApplicationProtocols = [SslApplicationProtocol.Http2],
					},
					ct).ConfigureAwait(false);
				return clientSsl.SslProtocol == SslProtocols.Tls13;
			},
			TimeSpan.FromSeconds(5)).ConfigureAwait(false);
	}

	private sealed class LoopbackMemoryStream : Stream
	{
		private readonly ChannelReader<byte[]> _reader;
		private readonly ChannelWriter<byte[]> _writer;
		private byte[]? _current;
		private int _currentOffset;

		private LoopbackMemoryStream(ChannelReader<byte[]> reader, ChannelWriter<byte[]> writer)
		{
			_reader = reader;
			_writer = writer;
		}

		public static (LoopbackMemoryStream A, LoopbackMemoryStream B) CreatePair()
		{
			var aToB = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
			var bToA = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
			return (
				new LoopbackMemoryStream(bToA.Reader, aToB.Writer),
				new LoopbackMemoryStream(aToB.Reader, bToA.Writer));
		}

		public void CompleteWrites() => _writer.TryComplete();

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => true;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

		public override void Flush() { }

		public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		public override int Read(byte[] buffer, int offset, int count) =>
			ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
		{
			if (buffer.Length == 0)
			{
				return 0;
			}

			while (_current is null || _currentOffset >= _current.Length)
			{
				if (!await _reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
				{
					return 0;
				}

				if (_reader.TryRead(out var next))
				{
					_current = next;
					_currentOffset = 0;
				}
			}

			var toCopy = Math.Min(buffer.Length, _current.Length - _currentOffset);
			_current.AsSpan(_currentOffset, toCopy).CopyTo(buffer.Span);
			_currentOffset += toCopy;
			if (_currentOffset >= _current.Length)
			{
				_current = null;
				_currentOffset = 0;
			}

			return toCopy;
		}

		public override void Write(byte[] buffer, int offset, int count) =>
			WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

		public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
		{
			if (buffer.Length > 0)
			{
				_writer.TryWrite(buffer.ToArray());
			}

			return ValueTask.CompletedTask;
		}

		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
	}

	/// <summary>
	/// Fast heuristic check for TLS 1.3 availability (checks Windows build >= 20348; on Linux/macOS,
	/// OS-level overrides such as <c>/etc/ssl/openssl.cnf</c> <c>MaxProtocol</c> are enforced during the
	/// actual TLS handshake).
	/// </summary>
	private static (bool Supported, string? UnsupportedReason) ProbeTls13Support()
	{
		if (OperatingSystem.IsWindows())
		{
			var build = Environment.OSVersion.Version.Build;
			if (build > 0 && build < 20348)
			{
				return (
					false,
					$"TLS 1.3 mTLS is not supported on Windows build {build} (requires Windows 11 or Windows Server 2022 build 20348+).");
			}
		}

		return (true, null);
	}

	private static (bool Supported, string? UnsupportedReason) ProbeServerTls13Support()
	{
		if (OperatingSystem.IsMacOS())
		{
			return (
				false,
				"Server.Grpc is not supported on macOS because .NET server-side SslStream (SecureTransport) does not support TLS 1.3. Supported server hosts are Linux (OpenSSL 1.1.1+) and Windows 11 / Server 2022+.");
		}

		return ProbeTls13Support();
	}

	private static bool ProbeCipherSuitesPolicySupport()
	{
		if (!TlsSecurityPolicy.SupportsCustomCipherSuitesPolicy)
			return false;

		try
		{
			return TlsSecurityPolicy.CreateCipherSuitesPolicy() is not null;
		}
		catch (PlatformNotSupportedException)
		{
			return false;
		}
	}
}
