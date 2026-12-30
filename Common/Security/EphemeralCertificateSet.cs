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

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CrabCommander.Common.Security;

/// <summary>
/// Signature algorithm used for ephemeral per-connection mTLS certificates.
/// </summary>
public enum EphemeralCertificateAlgorithm
{
	/// <summary>Post-quantum ML-DSA-65 (FIPS 204, NIST Category 3). Requires OpenSSL 3.5+ or Windows CNG PQC.</summary>
	MlDsa65,

	/// <summary>Classical ECDSA P-384 with SHA-384. Compatible with OpenSSL 1.1.1+/3.0+, macOS, and Windows.</summary>
	EcdsaP384,
}

/// <summary>
/// The certificates that authenticate one client/server pair.
///
/// A fresh set is generated for every startup and lives only in memory: the key material is never
/// written to disk, to the command line or to the environment. The client generates the set and
/// hands the server its half over the child's standard input (see <see cref="CertificateFrame"/>),
/// which is a pipe locally and an SSH channel remotely.
///
/// Nothing here consults a certificate store or a chain of trust: each peer presents a throwaway
/// self-signed ML-DSA-65 (FIPS 204) certificate when both sides support ML-DSA, or falls back to
/// ECDSA P-384 on older OS cryptography stacks (such as Ubuntu 22.04/24.04, Debian 12, or macOS),
/// and each side authenticates the other by pinning the SHA-384 hash of the peer's
/// SubjectPublicKeyInfo.
/// </summary>
public sealed class EphemeralCertificateSet : IDisposable
{
	private const string ServerSubject = "CN=CrabCommander server";
	private const string ClientSubject = "CN=CrabCommander client";

	// DER-encoded OID TLVs for FIPS 204 ML-DSA-44 / ML-DSA-65 / ML-DSA-87 (2.16.840.1.101.3.4.3.17..19).
	private static readonly byte[] MlDsa44DerOid = [0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x03, 0x11];
	private static readonly byte[] MlDsa65DerOid = [0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x03, 0x12];
	private static readonly byte[] MlDsa87DerOid = [0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x03, 0x13];

	/// <summary>Post-quantum signature algorithm used for ephemeral mTLS certificates (FIPS 204, NIST Category 3).</summary>
	public static MLDsaAlgorithm CertificateAlgorithm => MLDsaAlgorithm.MLDsa65;

	/// <summary>DER OID for <c>id-ml-dsa-65</c> (<c>2.16.840.1.101.3.4.3.18</c>).</summary>
	public const string CertificateAlgorithmOid = "2.16.840.1.101.3.4.3.18";

	/// <summary>DER OID for <c>id-ecPublicKey</c> (<c>1.2.840.10045.2.1</c>).</summary>
	public const string EcdsaPublicKeyOid = "1.2.840.10045.2.1";

	/// <summary>DER OID for <c>ecdsa-with-SHA384</c> (<c>1.2.840.10045.4.3.3</c>).</summary>
	public const string EcdsaSha384SignatureOid = "1.2.840.10045.4.3.3";

	/// <summary>
	/// Best certificate algorithm supported by the local host (ML-DSA-65 when available, otherwise ECDSA P-384).
	/// </summary>
	public static EphemeralCertificateAlgorithm PreferredLocalAlgorithm =>
		RuntimeCapabilities.ProbeLocal().PreferredCertificateAlgorithm;

	/// <summary>
	/// Chooses ML-DSA-65 when both the local client and target server support it; otherwise falls
	/// back to ECDSA P-384 so semi-old OSes (Ubuntu 22.04/24.04, Debian 12, macOS) remain supported.
	/// </summary>
	public static EphemeralCertificateAlgorithm SelectAlgorithm(bool localSupportsMlDsa, bool remoteSupportsMlDsa) =>
		localSupportsMlDsa && remoteSupportsMlDsa
			? EphemeralCertificateAlgorithm.MlDsa65
			: EphemeralCertificateAlgorithm.EcdsaP384;

	private EphemeralCertificateSet(
		EphemeralCertificateAlgorithm algorithm,
		X509Certificate2 serverCertificate,
		X509Certificate2 clientCertificate)
	{
		Algorithm = algorithm;
		ServerCertificate = serverCertificate;
		ClientCertificate = clientCertificate;
		ServerPublicKeyPin = PeerCertificateValidation.ComputeSubjectPublicKeyInfoPin(serverCertificate);
		ClientPublicKeyPin = PeerCertificateValidation.ComputeSubjectPublicKeyInfoPin(clientCertificate);
	}

	/// <summary>The signature algorithm used by this certificate pair.</summary>
	public EphemeralCertificateAlgorithm Algorithm { get; }

	/// <summary>The certificate the server presents, with its private key.</summary>
	public X509Certificate2 ServerCertificate { get; }

	/// <summary>The certificate the client presents, with its private key.</summary>
	public X509Certificate2 ClientCertificate { get; }

	/// <summary>SHA-384 of the server certificate's SubjectPublicKeyInfo; the client pins this.</summary>
	public byte[] ServerPublicKeyPin { get; }

	/// <summary>SHA-384 of the client certificate's SubjectPublicKeyInfo; the server pins this.</summary>
	public byte[] ClientPublicKeyPin { get; }

	public string ServerCertificatePem => ServerCertificate.ExportCertificatePem();

	public string ServerPrivateKeyPem
	{
		get
		{
			if (Algorithm == EphemeralCertificateAlgorithm.MlDsa65)
			{
#pragma warning disable SYSLIB5006
				using var key = ServerCertificate.GetMLDsaPrivateKey();
				return key?.ExportPkcs8PrivateKeyPem()
					?? throw new InvalidOperationException("The ephemeral server certificate has no ML-DSA private key.");
#pragma warning restore SYSLIB5006
			}

			using var ecdsa = ServerCertificate.GetECDsaPrivateKey();
			return ecdsa?.ExportPkcs8PrivateKeyPem()
				?? throw new InvalidOperationException("The ephemeral server certificate has no ECDSA private key.");
		}
	}

	public string ClientCertificatePem => ClientCertificate.ExportCertificatePem();

	/// <summary>
	/// Generates distinct ephemeral server and client certificates in memory using
	/// <see cref="PreferredLocalAlgorithm"/>.
	/// </summary>
	public static EphemeralCertificateSet Generate(DateTime? notBeforeUtc = null) =>
		Generate(PreferredLocalAlgorithm, notBeforeUtc);

	/// <summary>
	/// Generates distinct ephemeral server and client certificates in memory using the requested
	/// <paramref name="algorithm"/>.
	/// </summary>
	public static EphemeralCertificateSet Generate(EphemeralCertificateAlgorithm algorithm, DateTime? notBeforeUtc = null)
	{
		if (algorithm == EphemeralCertificateAlgorithm.MlDsa65 && !MLDsa.IsSupported)
		{
			throw new PlatformNotSupportedException(
				"Post-quantum ML-DSA-65 certificates are not supported by the current OS cryptography provider " +
				"(requires OpenSSL 3.5+ on Linux or Windows CNG PQC support; macOS does not yet support ML-DSA in .NET 10).");
		}

		var notBefore = (notBeforeUtc ?? DateTime.UtcNow).AddMinutes(-5);
		var notAfter = notBefore.AddDays(7);

		// The client never presents ServerCertificate over TLS (it only exports its PEM and pin), so
		// it never needs a PKCS#12 key container round-trip; on Unix, ClientCertificate works
		// directly in OpenSSL/SecureTransport without one either.
		var serverCertificate = CreatePeerCertificate(
			algorithm,
			ServerSubject, notBefore, notAfter,
			PeerCertificateValidation.ServerAuthenticationEku,
			requireTlsKeyContainer: false,
			"localhost", IPAddress.Loopback.ToString(), IPAddress.IPv6Loopback.ToString());
		var clientCertificate = CreatePeerCertificate(
			algorithm,
			ClientSubject, notBefore, notAfter,
			PeerCertificateValidation.ClientAuthenticationEku,
			requireTlsKeyContainer: OperatingSystem.IsWindows());

		return new EphemeralCertificateSet(algorithm, serverCertificate, clientCertificate);
	}

	/// <summary>
	/// Rebuilds the server's certificate from the material the client sent over standard input.
	/// </summary>
	public static X509Certificate2 LoadServerCertificate(string certificatePem, string privateKeyPem) =>
		LoadServerCertificate(certificatePem, privateKeyPem, MLDsa.IsSupported);

	internal static X509Certificate2 LoadServerCertificate(
		string certificatePem,
		string privateKeyPem,
		bool mlDsaSupported)
	{
		if (!mlDsaSupported && CertificateUsesMlDsa(certificatePem))
		{
			throw new PlatformNotSupportedException(
				"The client sent a post-quantum ML-DSA-65 certificate, which is not supported by this host's " +
				"cryptography provider (requires OpenSSL 3.5+ on Linux or Windows CNG PQC support; " +
				"macOS does not yet support ML-DSA in .NET 10).");
		}

		var certificate = X509Certificate2.CreateFromPem(certificatePem, privateKeyPem);
		if (!OperatingSystem.IsWindows())
		{
			return certificate;
		}

		// Windows SChannel requires the private key to live in a key container rather than an
		// ephemeral handle that never passed through PKCS#12; if PKCS#12 export/import fails, the
		// original certificate remains undisposed and usable as-is.
		return ReimportForTlsKeyContainer(certificate, allowFallback: true);
	}

	internal static bool CertificateUsesMlDsa(string certificatePem)
	{
		if (string.IsNullOrWhiteSpace(certificatePem))
			return false;

		var span = certificatePem.AsSpan();
		if (!PemEncoding.TryFind(span, out var fields))
			return false;

		if (!span[fields.Label].SequenceEqual("CERTIFICATE"))
			return false;

		var base64 = span[fields.Base64Data];
		var der = new byte[fields.DecodedDataLength];
		if (!Convert.TryFromBase64Chars(base64, der, out var bytesWritten))
			return false;

		var derSpan = der.AsSpan(0, bytesWritten);
		return derSpan.IndexOf(MlDsa65DerOid) >= 0
			|| derSpan.IndexOf(MlDsa44DerOid) >= 0
			|| derSpan.IndexOf(MlDsa87DerOid) >= 0;
	}

	internal static X509Certificate2 ReimportForTlsKeyContainer(
		X509Certificate2 certificate,
		bool allowFallback,
		Func<byte[], X509Certificate2>? pkcs12Loader = null)
	{
		var loader = pkcs12Loader
			?? (static pfx => X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable));
		byte[]? pfx = null;
		try
		{
			pfx = certificate.Export(X509ContentType.Pfx);
			var loaded = loader(pfx);
			certificate.Dispose();
			return loaded;
		}
		catch (CryptographicException) when (allowFallback)
		{
			// Export or PKCS#12 reload is not always permitted; return the intact original.
			return certificate;
		}
		catch
		{
			if (!allowFallback)
				certificate.Dispose();
			throw;
		}
		finally
		{
			if (pfx is not null)
				CryptographicOperations.ZeroMemory(pfx);
		}
	}

	/// <summary>Loads a public certificate (no private key) from its PEM encoding.</summary>
	public static X509Certificate2 LoadCertificate(string certificatePem)
		=> X509Certificate2.CreateFromPem(certificatePem);

	private static X509Certificate2 CreatePeerCertificate(
		EphemeralCertificateAlgorithm algorithm,
		string subject,
		DateTime notBefore,
		DateTime notAfter,
		string extendedKeyUsageOid,
		bool requireTlsKeyContainer,
		params string[] names)
	{
		IDisposable? keyToDispose = null;
		try
		{
			CertificateRequest request;
			if (algorithm == EphemeralCertificateAlgorithm.MlDsa65)
			{
				var mlDsaKey = MLDsa.GenerateKey(CertificateAlgorithm);
				keyToDispose = mlDsaKey;
#pragma warning disable SYSLIB5006
				request = new CertificateRequest(subject, mlDsaKey);
#pragma warning restore SYSLIB5006
			}
			else
			{
				var ecdsaKey = ECDsa.Create(ECCurve.NamedCurves.nistP384);
				keyToDispose = ecdsaKey;
				request = new CertificateRequest(subject, ecdsaKey, HashAlgorithmName.SHA384);
			}

			request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
			request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
			request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(extendedKeyUsageOid) }, true));

			if (names.Length > 0)
			{
				var alternativeNames = new SubjectAlternativeNameBuilder();
				foreach (var name in names)
				{
					if (IPAddress.TryParse(name, out var address))
						alternativeNames.AddIpAddress(address);
					else
						alternativeNames.AddDnsName(name);
				}
				request.CertificateExtensions.Add(alternativeNames.Build());
			}

			request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

			var certificate = request.CreateSelfSigned(notBefore, notAfter);
			return requireTlsKeyContainer
				? ReimportForTlsKeyContainer(certificate, allowFallback: false)
				: certificate;
		}
		finally
		{
			keyToDispose?.Dispose();
		}
	}

	public void Dispose()
	{
		ServerCertificate.Dispose();
		ClientCertificate.Dispose();
	}
}
