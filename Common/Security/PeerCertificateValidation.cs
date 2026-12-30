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

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CrabCommander.Common.Security;

/// <summary>
/// The checks used to authenticate the peer of an mTLS connection.
///
/// The peer is trusted by pinning the SHA-384 hash of its SubjectPublicKeyInfo, not by walking a
/// chain or consulting the machine trust store: the only certificates in play are the ephemeral ones
/// generated for this one connection, so there is nothing else to trust and no store to poison. The
/// functions are pure so they can be unit-tested without a socket or a running server.
/// </summary>
public static class PeerCertificateValidation
{
	/// <summary>TLS server authentication (RFC 5280 4.2.1.12).</summary>
	public const string ServerAuthenticationEku = "1.3.6.1.5.5.7.3.1";

	/// <summary>TLS client authentication (RFC 5280 4.2.1.12).</summary>
	public const string ClientAuthenticationEku = "1.3.6.1.5.5.7.3.2";

	/// <summary>SHA-384 of the certificate's DER-encoded SubjectPublicKeyInfo.</summary>
	public static byte[] ComputeSubjectPublicKeyInfoPin(X509Certificate2 certificate)
		=> SHA384.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo());

	/// <summary>Compares a certificate's key pin to the expected one in constant time.</summary>
	public static bool MatchesPin(X509Certificate2 certificate, ReadOnlySpan<byte> expectedPin)
	{
		var actual = ComputeSubjectPublicKeyInfoPin(certificate);
		return CryptographicOperations.FixedTimeEquals(actual, expectedPin);
	}

	/// <summary>True when the certificate carries the given extended key usage.</summary>
	public static bool HasExtendedKeyUsage(X509Certificate2 certificate, string oid)
	{
		foreach (var extension in certificate.Extensions)
		{
			if (extension is X509EnhancedKeyUsageExtension enhancedKeyUsage)
			{
				foreach (var usage in enhancedKeyUsage.EnhancedKeyUsages)
				{
					if (usage.Value == oid)
						return true;
				}

				return false;
			}
		}

		return false;
	}

	/// <summary>True when <paramref name="utcNow"/> falls inside the certificate's validity window.</summary>
	public static bool IsWithinValidityPeriod(X509Certificate2 certificate, DateTime utcNow)
		=> utcNow >= certificate.NotBefore.ToUniversalTime() && utcNow <= certificate.NotAfter.ToUniversalTime();

	/// <summary>
	/// True only when the peer is the one expected for this connection: the correct kind (server
	/// versus client, by extended key usage), currently valid, and carrying the pinned public key.
	/// </summary>
	public static bool IsExpectedPeer(
		X509Certificate2? certificate,
		ReadOnlySpan<byte> expectedPin,
		string requiredExtendedKeyUsageOid,
		DateTime utcNow)
	{
		if (certificate is null)
			return false;
		if (!HasExtendedKeyUsage(certificate, requiredExtendedKeyUsageOid))
			return false;
		if (!IsWithinValidityPeriod(certificate, utcNow))
			return false;
		return MatchesPin(certificate, expectedPin);
	}
}
