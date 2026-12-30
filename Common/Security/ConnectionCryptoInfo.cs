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

using System.Text;

namespace CrabCommander.Common.Security;

/// <summary>
/// Overall post-quantum posture of the active client–server transport.
/// </summary>
public enum TransportCryptoPosture
{
	Unknown,
	PostQuantum,
	HybridOrPartial,
	Classical,
}

/// <summary>
/// UI indicator severity derived from <see cref="ConnectionCryptoSnapshot"/> for status-bar icons,
/// banners, and connection-window security lines.
/// </summary>
public enum ConnectionCryptoSeverity
{
	None,
	PostQuantum,
	NonPqcWarning,
	P256Danger,
}

/// <summary>
/// Negotiated TLS 1.3 and mTLS certificate details for the gRPC channel.
/// </summary>
public sealed record TlsNegotiatedCryptoInfo(
	string TransportKind,
	string Protocol,
	string? CipherSuite,
	EphemeralCertificateAlgorithm CertificateAlgorithm,
	string CertificatePinAlgorithm,
	string KeyExchangeSummary,
	bool? IsKeyExchangePostQuantum,
	bool? LocalSupportsMlDsa65 = null,
	bool? RemoteSupportsMlDsa65 = null)
{
	public bool IsCertificatePostQuantum => CertificateAlgorithm == EphemeralCertificateAlgorithm.MlDsa65;

	public bool? IsCipher256Bit
	{
		get
		{
			if (string.IsNullOrWhiteSpace(CipherSuite))
				return null;

			return CipherSuite.Contains("AES_256", StringComparison.OrdinalIgnoreCase)
				|| CipherSuite.Contains("CHACHA20_POLY1305", StringComparison.OrdinalIgnoreCase);
		}
	}

	public string FormatCertificateAlgorithm() =>
		CertificateAlgorithm == EphemeralCertificateAlgorithm.MlDsa65
			? "ML-DSA-65 (FIPS 204)"
			: "ECDSA P-384 (SHA-384, classical fallback)";
}

/// <summary>
/// Negotiated cryptographic algorithms observed on the SSH session used to deploy and tunnel to a remote server.
/// </summary>
public sealed record SshNegotiatedCryptoInfo(
	string? KeyExchangeAlgorithm,
	string? HostKeyAlgorithm,
	string? ClientEncryption,
	string? ServerEncryption,
	string? ClientHmac,
	string? ServerHmac)
{
	public bool IsKeyExchangePostQuantum => SshKeyExchangePolicy.IsPostQuantumKeyExchange(KeyExchangeAlgorithm);

	public bool UsesNistP256 =>
		(!string.IsNullOrWhiteSpace(KeyExchangeAlgorithm) && KeyExchangeAlgorithm.Contains("nistp256", StringComparison.OrdinalIgnoreCase))
		|| (!string.IsNullOrWhiteSpace(HostKeyAlgorithm) && HostKeyAlgorithm.Contains("nistp256", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Combined negotiated transport-cryptography snapshot for a local or remote CrabCommander connection,
/// used to highlight non-PQC fallbacks in the UI and expose exact negotiated algorithms on demand.
/// </summary>
public sealed record ConnectionCryptoSnapshot(
	bool IsRemote,
	TlsNegotiatedCryptoInfo? Tls,
	SshNegotiatedCryptoInfo? Ssh,
	TransportCryptoPosture Posture,
	bool HighlightNonPqc,
	bool UsesNistP256,
	string ShortBadgeText,
	IReadOnlyList<string> NonPqcReasons)
{
	public static ConnectionCryptoSnapshot Unknown { get; } = new(
		IsRemote: false,
		Tls: null,
		Ssh: null,
		Posture: TransportCryptoPosture.Unknown,
		HighlightNonPqc: false,
		UsesNistP256: false,
		ShortBadgeText: "No transport",
		NonPqcReasons: Array.Empty<string>());

	public ConnectionCryptoSeverity Severity =>
		Posture == TransportCryptoPosture.Unknown
			? ConnectionCryptoSeverity.None
			: UsesNistP256
				? ConnectionCryptoSeverity.P256Danger
				: HighlightNonPqc
					? ConnectionCryptoSeverity.NonPqcWarning
					: ConnectionCryptoSeverity.PostQuantum;

	public string FormatInlineTransportSummary()
	{
		if (Tls is null && Ssh is null)
			return "In-process local filesystem / offline provider (no network transport)";

		var certLabel = Tls is not null
			? (Tls.IsCertificatePostQuantum ? "ML-DSA-65" : "ECDSA P-384")
			: "pending";
		var tlsLabel = Tls is not null ? $"{certLabel} / {Tls.Protocol}" : "pending";

		if (IsRemote && Ssh is not null)
		{
			var sshKex = string.IsNullOrWhiteSpace(Ssh.KeyExchangeAlgorithm) ? "unknown" : Ssh.KeyExchangeAlgorithm;
			var sshSuffix = Ssh.UsesNistP256
				? " (P-256)"
				: Ssh.IsKeyExchangePostQuantum ? " (PQC)" : string.Empty;
			var hostNote = !string.IsNullOrWhiteSpace(Ssh.HostKeyAlgorithm)
				&& Ssh.HostKeyAlgorithm.Contains("nistp256", StringComparison.OrdinalIgnoreCase)
				? $" · host: {Ssh.HostKeyAlgorithm} (P-256)"
				: string.Empty;
			return $"2-step: SSH ({sshKex}{sshSuffix}{hostNote}) → mTLS ({tlsLabel})";
		}

		var kind = Tls?.TransportKind.Contains("UDS", StringComparison.OrdinalIgnoreCase) == true ? "UDS" : "TCP";
		return $"Local mTLS: {tlsLabel} ({kind})";
	}

	public static ConnectionCryptoSnapshot Create(
		bool isRemote,
		TlsNegotiatedCryptoInfo tls,
		SshNegotiatedCryptoInfo? ssh = null)
	{
		ArgumentNullException.ThrowIfNull(tls);

		var reasons = new List<string>();
		var sshUsesP256 = ssh?.UsesNistP256 == true;
		if (isRemote && ssh is not null)
		{
			if (sshUsesP256)
			{
				reasons.Add($"SSH negotiated NIST P-256 ({FormatP256Usage(ssh)}); avoid P-256 keys where possible.");
			}

			if (!ssh.IsKeyExchangePostQuantum)
			{
				reasons.Add($"SSH key exchange negotiated classical {ssh.KeyExchangeAlgorithm ?? "unknown"} instead of hybrid PQ.");
			}
		}

		if (!tls.IsCertificatePostQuantum)
		{
			reasons.Add(FormatCertificateFallbackReason(isRemote, tls));
		}

		if (tls.IsCipher256Bit == false)
		{
			reasons.Add($"TLS 1.3 negotiated 128-bit cipher suite {tls.CipherSuite} (reduced Grover security margin).");
		}

		if (tls.IsKeyExchangePostQuantum == false)
		{
			reasons.Add($"TLS 1.3 key exchange is classical: {tls.KeyExchangeSummary}.");
		}

		var hasAnyPqc = tls.IsCertificatePostQuantum
			|| (isRemote && ssh?.IsKeyExchangePostQuantum == true)
			|| tls.IsKeyExchangePostQuantum == true;

		TransportCryptoPosture posture;
		if (isRemote)
		{
			var allRemotePqc = tls.IsCertificatePostQuantum
				&& tls.IsCipher256Bit != false
				&& tls.IsKeyExchangePostQuantum != false
				&& ssh?.IsKeyExchangePostQuantum == true
				&& !sshUsesP256;

			posture = allRemotePqc
				? TransportCryptoPosture.PostQuantum
				: hasAnyPqc
					? TransportCryptoPosture.HybridOrPartial
					: TransportCryptoPosture.Classical;
		}
		else
		{
			var allLocalPqc = tls.IsCertificatePostQuantum
				&& tls.IsCipher256Bit != false
				&& tls.IsKeyExchangePostQuantum != false;

			posture = allLocalPqc
				? TransportCryptoPosture.PostQuantum
				: hasAnyPqc
					? TransportCryptoPosture.HybridOrPartial
					: TransportCryptoPosture.Classical;
		}

		var highlightNonPqc = posture is TransportCryptoPosture.Classical or TransportCryptoPosture.HybridOrPartial || sshUsesP256;

		var badge = FormatShortBadge(posture, sshUsesP256);

		return new ConnectionCryptoSnapshot(
			IsRemote: isRemote,
			Tls: tls,
			Ssh: ssh,
			Posture: posture,
			HighlightNonPqc: highlightNonPqc,
			UsesNistP256: sshUsesP256,
			ShortBadgeText: badge,
			NonPqcReasons: reasons);
	}

	/// <summary>
	/// Builds an initial remote transport snapshot after the SSH tunnel is established but before
	/// mTLS certificates are negotiated, so the connection window can display Step 1 posture immediately.
	/// </summary>
	public static ConnectionCryptoSnapshot CreatePendingSsh(SshNegotiatedCryptoInfo ssh)
	{
		ArgumentNullException.ThrowIfNull(ssh);

		var reasons = new List<string>();
		var sshUsesP256 = ssh.UsesNistP256;
		if (sshUsesP256)
		{
			reasons.Add($"SSH negotiated NIST P-256 ({FormatP256Usage(ssh)}); avoid P-256 keys where possible.");
		}

		if (!ssh.IsKeyExchangePostQuantum)
		{
			reasons.Add($"SSH key exchange negotiated classical {ssh.KeyExchangeAlgorithm ?? "unknown"} instead of hybrid PQ.");
		}

		var posture = ssh.IsKeyExchangePostQuantum
			? (sshUsesP256 ? TransportCryptoPosture.HybridOrPartial : TransportCryptoPosture.PostQuantum)
			: TransportCryptoPosture.Classical;
		var highlightNonPqc = posture != TransportCryptoPosture.PostQuantum || sshUsesP256;

		return new ConnectionCryptoSnapshot(
			IsRemote: true,
			Tls: null,
			Ssh: ssh,
			Posture: posture,
			HighlightNonPqc: highlightNonPqc,
			UsesNistP256: sshUsesP256,
			ShortBadgeText: FormatShortBadge(posture, sshUsesP256),
			NonPqcReasons: reasons);
	}

	private static string FormatShortBadge(TransportCryptoPosture posture, bool usesNistP256) =>
		posture switch
		{
			TransportCryptoPosture.PostQuantum => "PQC",
			TransportCryptoPosture.HybridOrPartial => usesNistP256 ? "Partial PQC (P-256)" : "Partial PQC",
			TransportCryptoPosture.Classical => usesNistP256 ? "Non-PQC (P-256)" : "Non-PQC",
			_ => "Unknown",
		};

	public static string FormatTlsProtocolLabel(string? rawProtocol)
	{
		if (string.IsNullOrWhiteSpace(rawProtocol))
			return "TLS 1.3";

		return rawProtocol.Trim().Equals("Tls13", StringComparison.OrdinalIgnoreCase)
			? "TLS 1.3"
			: rawProtocol.Trim();
	}

	public string FormatDetailedReport()
	{
		if (Tls is null && Ssh is null)
			return "No active mTLS or SSH transport (in-process local filesystem or offline provider).";

		var sb = new StringBuilder();
		sb.AppendLine($"Posture: {ShortBadgeText} ({Posture})");

		if (Tls is not null)
		{
			sb.AppendLine($"Transport: {Tls.TransportKind}");
			sb.AppendLine($"TLS protocol: {Tls.Protocol}");
			sb.AppendLine($"TLS cipher suite: {Tls.CipherSuite ?? "not yet observed (pending heartbeat)"}");
			sb.AppendLine($"TLS key exchange: {Tls.KeyExchangeSummary}");
			sb.AppendLine($"mTLS certificate algorithm: {Tls.FormatCertificateAlgorithm()}");
			sb.AppendLine($"Peer pinning: {Tls.CertificatePinAlgorithm}");
		}

		if (IsRemote && Ssh is not null)
		{
			sb.AppendLine($"SSH key exchange: {Ssh.KeyExchangeAlgorithm ?? "unknown"}");
			sb.AppendLine($"SSH host key: {Ssh.HostKeyAlgorithm ?? "unknown"} (classical host-key signature; PQ SSH host keys not yet standardized)");
			sb.AppendLine($"SSH encryption (c->s / s->c): {Ssh.ClientEncryption ?? "unknown"} / {Ssh.ServerEncryption ?? "unknown"}");
			sb.AppendLine($"SSH HMAC (c->s / s->c): {Ssh.ClientHmac ?? "unknown"} / {Ssh.ServerHmac ?? "unknown"}");
		}

		if (NonPqcReasons.Count > 0)
		{
			sb.AppendLine("Non-PQC / fallback notes:");
			foreach (var reason in NonPqcReasons)
			{
				sb.AppendLine($"- {reason}");
			}
		}

		return sb.ToString().TrimEnd();
	}

	private static string FormatCertificateFallbackReason(bool isRemote, TlsNegotiatedCryptoInfo tls)
	{
		if (!isRemote)
		{
			return "mTLS certificates use ECDSA P-384 (SHA-384) because this computer's OS crypto stack does not support ML-DSA-65.";
		}

		return (tls.LocalSupportsMlDsa65, tls.RemoteSupportsMlDsa65) switch
		{
			(false, true) => "mTLS certificates use ECDSA P-384 (SHA-384) because this computer does not support ML-DSA-65.",
			(true, false) => "mTLS certificates use ECDSA P-384 (SHA-384) because the remote server does not support ML-DSA-65.",
			(false, false) => "mTLS certificates use ECDSA P-384 (SHA-384) because neither this computer nor the remote server supports ML-DSA-65.",
			_ => "mTLS certificates use ECDSA P-384 (SHA-384) because ML-DSA-65 is unavailable.",
		};
	}

	private static string FormatP256Usage(SshNegotiatedCryptoInfo ssh)
	{
		var parts = new List<string>(2);
		if (!string.IsNullOrWhiteSpace(ssh.KeyExchangeAlgorithm)
			&& ssh.KeyExchangeAlgorithm.Contains("nistp256", StringComparison.OrdinalIgnoreCase))
		{
			parts.Add($"KEX {ssh.KeyExchangeAlgorithm}");
		}
		if (!string.IsNullOrWhiteSpace(ssh.HostKeyAlgorithm)
			&& ssh.HostKeyAlgorithm.Contains("nistp256", StringComparison.OrdinalIgnoreCase))
		{
			parts.Add($"host key {ssh.HostKeyAlgorithm}");
		}
		return string.Join(", ", parts);
	}
}
