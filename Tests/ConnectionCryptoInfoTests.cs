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
using CrabCommander.Common.Security;
using Xunit;

namespace CrabCommander.Tests;

public class ConnectionCryptoInfoTests
{
	[Fact]
	public void Unknown_HasExpectedDefaults()
	{
		var snapshot = ConnectionCryptoSnapshot.Unknown;

		Assert.Equal(TransportCryptoPosture.Unknown, snapshot.Posture);
		Assert.False(snapshot.HighlightNonPqc);
		Assert.False(snapshot.UsesNistP256);
		Assert.Equal("No transport", snapshot.ShortBadgeText);
		Assert.Empty(snapshot.NonPqcReasons);
		Assert.Contains("in-process local filesystem", snapshot.FormatInlineTransportSummary(), StringComparison.OrdinalIgnoreCase);
		Assert.Contains("No active mTLS or SSH transport", snapshot.FormatDetailedReport(), StringComparison.Ordinal);
		Assert.Contains("in-process local filesystem", snapshot.FormatDetailedReport(), StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public void LocalMlDsa65With256BitCipher_IsPostQuantumAndNotHighlighted()
	{
		var tls = new TlsNegotiatedCryptoInfo(
			TransportKind: "UDS (mTLS)",
			Protocol: "TLS 1.3",
			CipherSuite: "TLS_AES_256_GCM_SHA384",
			CertificateAlgorithm: EphemeralCertificateAlgorithm.MlDsa65,
			CertificatePinAlgorithm: "SHA-384 SPKI",
			KeyExchangeSummary: "OpenSSL 3.5+ hybrid PQ default",
			IsKeyExchangePostQuantum: null);

		var snapshot = ConnectionCryptoSnapshot.Create(isRemote: false, tls);

		Assert.Equal(TransportCryptoPosture.PostQuantum, snapshot.Posture);
		Assert.False(snapshot.HighlightNonPqc);
		Assert.False(snapshot.UsesNistP256);
		Assert.Equal("PQC", snapshot.ShortBadgeText);
		Assert.Empty(snapshot.NonPqcReasons);
		Assert.Contains("ML-DSA-65", snapshot.FormatDetailedReport(), StringComparison.Ordinal);
		Assert.Contains("TLS_AES_256_GCM_SHA384", snapshot.FormatDetailedReport(), StringComparison.Ordinal);
	}

	[Fact]
	public void RemoteFullyPostQuantum_IsPostQuantumAndNotHighlighted()
	{
		var tls = new TlsNegotiatedCryptoInfo(
			TransportKind: "TCP (mTLS over SSH tunnel)",
			Protocol: "TLS 1.3",
			CipherSuite: "TLS_CHACHA20_POLY1305_SHA256",
			CertificateAlgorithm: EphemeralCertificateAlgorithm.MlDsa65,
			CertificatePinAlgorithm: "SHA-384 SPKI",
			KeyExchangeSummary: "OpenSSL 3.5+ hybrid PQ default",
			IsKeyExchangePostQuantum: null);
		var ssh = new SshNegotiatedCryptoInfo(
			KeyExchangeAlgorithm: "mlkem768x25519-sha256",
			HostKeyAlgorithm: "ssh-ed25519",
			ClientEncryption: "chacha20-poly1305@openssh.com",
			ServerEncryption: "chacha20-poly1305@openssh.com",
			ClientHmac: "implicit",
			ServerHmac: "implicit");

		var snapshot = ConnectionCryptoSnapshot.Create(isRemote: true, tls, ssh);

		Assert.Equal(TransportCryptoPosture.PostQuantum, snapshot.Posture);
		Assert.False(snapshot.HighlightNonPqc);
		Assert.False(snapshot.UsesNistP256);
		Assert.Equal("PQC", snapshot.ShortBadgeText);
		Assert.Empty(snapshot.NonPqcReasons);
		var report = snapshot.FormatDetailedReport();
		Assert.Contains("mlkem768x25519-sha256", report, StringComparison.Ordinal);
		Assert.Contains("ssh-ed25519", report, StringComparison.Ordinal);
	}

	[Fact]
	public void RemoteWithEcdsaFallbackAndClassicalSshKex_IsClassicalAndHighlighted()
	{
		var tls = new TlsNegotiatedCryptoInfo(
			TransportKind: "TCP (mTLS over SSH tunnel)",
			Protocol: "TLS 1.3",
			CipherSuite: "TLS_AES_256_GCM_SHA384",
			CertificateAlgorithm: EphemeralCertificateAlgorithm.EcdsaP384,
			CertificatePinAlgorithm: "SHA-384 SPKI",
			KeyExchangeSummary: "AppleCrypto / SecureTransport ECDHE",
			IsKeyExchangePostQuantum: false);
		var ssh = new SshNegotiatedCryptoInfo(
			KeyExchangeAlgorithm: "curve25519-sha256",
			HostKeyAlgorithm: "ssh-ed25519",
			ClientEncryption: "aes256-gcm@openssh.com",
			ServerEncryption: "aes256-gcm@openssh.com",
			ClientHmac: "implicit",
			ServerHmac: "implicit");

		var snapshot = ConnectionCryptoSnapshot.Create(isRemote: true, tls, ssh);

		Assert.Equal(TransportCryptoPosture.Classical, snapshot.Posture);
		Assert.True(snapshot.HighlightNonPqc);
		Assert.False(snapshot.UsesNistP256);
		Assert.Equal("Non-PQC", snapshot.ShortBadgeText);
		Assert.Equal(3, snapshot.NonPqcReasons.Count);
	}

	[Fact]
	public void HybridSshWithEcdsaCertOrNistP256_HighlightsAndFlagsP256()
	{
		var tls = new TlsNegotiatedCryptoInfo(
			TransportKind: "TCP (mTLS over SSH tunnel)",
			Protocol: "TLS 1.3",
			CipherSuite: "TLS_AES_128_GCM_SHA256",
			CertificateAlgorithm: EphemeralCertificateAlgorithm.EcdsaP384,
			CertificatePinAlgorithm: "SHA-384 SPKI",
			KeyExchangeSummary: "Classical ECDHE",
			IsKeyExchangePostQuantum: false);
		var ssh = new SshNegotiatedCryptoInfo(
			KeyExchangeAlgorithm: "mlkem768x25519-sha256",
			HostKeyAlgorithm: "ecdsa-sha2-nistp256",
			ClientEncryption: "aes256-ctr",
			ServerEncryption: "aes256-ctr",
			ClientHmac: "hmac-sha2-256",
			ServerHmac: "hmac-sha2-256");

		var snapshot = ConnectionCryptoSnapshot.Create(isRemote: true, tls, ssh);

		Assert.Equal(TransportCryptoPosture.HybridOrPartial, snapshot.Posture);
		Assert.True(snapshot.HighlightNonPqc);
		Assert.True(snapshot.UsesNistP256);
		Assert.Equal("Partial PQC (P-256)", snapshot.ShortBadgeText);
		Assert.Contains(snapshot.NonPqcReasons, r => r.Contains("128-bit", StringComparison.Ordinal));
		Assert.Contains(snapshot.NonPqcReasons, r => r.Contains("NIST P-256", StringComparison.Ordinal));
		Assert.Contains("NIST P-256", snapshot.NonPqcReasons[0], StringComparison.Ordinal);
		Assert.Contains("ecdsa-sha2-nistp256", snapshot.FormatDetailedReport(), StringComparison.Ordinal);
	}

	[Theory]
	[InlineData(false, null, null, "this computer's OS crypto stack")]
	[InlineData(true, false, true, "this computer does not support ML-DSA-65")]
	[InlineData(true, true, false, "the remote server does not support ML-DSA-65")]
	[InlineData(true, false, false, "neither this computer nor the remote server supports ML-DSA-65")]
	public void FallbackReason_NamesExactMissingSide(
		bool isRemote,
		bool? localSupportsMlDsa,
		bool? remoteSupportsMlDsa,
		string expectedFragment)
	{
		var tls = new TlsNegotiatedCryptoInfo(
			TransportKind: isRemote ? "TCP (mTLS over SSH tunnel)" : "UDS (mTLS)",
			Protocol: "TLS 1.3",
			CipherSuite: "TLS_AES_256_GCM_SHA384",
			CertificateAlgorithm: EphemeralCertificateAlgorithm.EcdsaP384,
			CertificatePinAlgorithm: "SHA-384 SPKI",
			KeyExchangeSummary: "Classical ECDHE",
			IsKeyExchangePostQuantum: false,
			LocalSupportsMlDsa65: localSupportsMlDsa,
			RemoteSupportsMlDsa65: remoteSupportsMlDsa);

		var snapshot = ConnectionCryptoSnapshot.Create(isRemote, tls);

		Assert.Contains(snapshot.NonPqcReasons, r => r.Contains(expectedFragment, StringComparison.Ordinal));
	}

	[Theory]
	[InlineData("mlkem768x25519-sha256", true)]
	[InlineData("sntrup761x25519-sha512", true)]
	[InlineData("sntrup761x25519-sha512@openssh.com", true)]
	[InlineData("curve25519-sha256", false)]
	[InlineData("ecdh-sha2-nistp256", false)]
	[InlineData(null, false)]
	public void IsPostQuantumKeyExchange_DetectsHybridPqSuites(string? algorithm, bool expected)
	{
		Assert.Equal(expected, SshKeyExchangePolicy.IsPostQuantumKeyExchange(algorithm));
	}

	[Theory]
	[InlineData("mlkem768x25519-sha256", "ssh-ed25519", TransportCryptoPosture.PostQuantum, "PQC", ConnectionCryptoSeverity.PostQuantum, false, false)]
	[InlineData("mlkem768x25519-sha256", "ecdsa-sha2-nistp256", TransportCryptoPosture.HybridOrPartial, "Partial PQC (P-256)", ConnectionCryptoSeverity.P256Danger, true, true)]
	[InlineData("curve25519-sha256", "ssh-ed25519", TransportCryptoPosture.Classical, "Non-PQC", ConnectionCryptoSeverity.NonPqcWarning, true, false)]
	[InlineData("curve25519-sha256", "ecdsa-sha2-nistp256", TransportCryptoPosture.Classical, "Non-PQC (P-256)", ConnectionCryptoSeverity.P256Danger, true, true)]
	public void CreatePendingSsh_FormatsPostureBadgeAndSeverityConsistently(
		string kex,
		string hostKey,
		TransportCryptoPosture expectedPosture,
		string expectedBadge,
		ConnectionCryptoSeverity expectedSeverity,
		bool expectedHighlightNonPqc,
		bool expectedUsesP256)
	{
		var ssh = new SshNegotiatedCryptoInfo(
			KeyExchangeAlgorithm: kex,
			HostKeyAlgorithm: hostKey,
			ClientEncryption: "chacha20-poly1305@openssh.com",
			ServerEncryption: "chacha20-poly1305@openssh.com",
			ClientHmac: "implicit",
			ServerHmac: "implicit");

		var snapshot = ConnectionCryptoSnapshot.CreatePendingSsh(ssh);

		Assert.True(snapshot.IsRemote);
		Assert.Null(snapshot.Tls);
		Assert.Equal(expectedPosture, snapshot.Posture);
		Assert.Equal(expectedBadge, snapshot.ShortBadgeText);
		Assert.Equal(expectedSeverity, snapshot.Severity);
		Assert.Equal(expectedHighlightNonPqc, snapshot.HighlightNonPqc);
		Assert.Equal(expectedUsesP256, snapshot.UsesNistP256);
	}
}
