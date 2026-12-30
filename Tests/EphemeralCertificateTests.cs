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
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using CrabCommander.Common.Security;
using Xunit;

namespace CrabCommander.Tests;

public class EphemeralCertificateTests
{
	[Fact]
	public void Generate_ProducesDistinctServerAndClientCertificates()
	{
		using var set = EphemeralCertificateSet.Generate();

		Assert.NotEqual(set.ServerCertificate.Thumbprint, set.ClientCertificate.Thumbprint);
		Assert.NotEqual(
			Convert.ToBase64String(set.ServerPublicKeyPin),
			Convert.ToBase64String(set.ClientPublicKeyPin));
	}

	[Fact]
	public void Generate_KeepsEverySetDistinct()
	{
		using var first = EphemeralCertificateSet.Generate();
		using var second = EphemeralCertificateSet.Generate();

		Assert.NotEqual(first.ServerCertificate.Thumbprint, second.ServerCertificate.Thumbprint);
		Assert.False(PeerCertificateValidation.MatchesPin(second.ServerCertificate, first.ServerPublicKeyPin));
	}

	[Fact]
	public void Generate_ServerCertificateIsUsableForServerAuthentication()
	{
		using var set = EphemeralCertificateSet.Generate();

		Assert.True(PeerCertificateValidation.HasExtendedKeyUsage(
			set.ServerCertificate, PeerCertificateValidation.ServerAuthenticationEku));
		Assert.False(PeerCertificateValidation.HasExtendedKeyUsage(
			set.ServerCertificate, PeerCertificateValidation.ClientAuthenticationEku));
		Assert.True(PeerCertificateValidation.IsWithinValidityPeriod(set.ServerCertificate, DateTime.UtcNow));
	}

	[Fact]
	public void Generate_ClientCertificateIsUsableForClientAuthentication()
	{
		using var set = EphemeralCertificateSet.Generate();

		Assert.True(PeerCertificateValidation.HasExtendedKeyUsage(
			set.ClientCertificate, PeerCertificateValidation.ClientAuthenticationEku));
		Assert.False(PeerCertificateValidation.HasExtendedKeyUsage(
			set.ClientCertificate, PeerCertificateValidation.ServerAuthenticationEku));
	}

	[Fact]
	public void Generate_ServerCertificateNamesLoopbackAddresses()
	{
		using var set = EphemeralCertificateSet.Generate();

		var names = set.ServerCertificate.Extensions
			.OfType<X509SubjectAlternativeNameExtension>()
			.SelectMany(extension => extension.EnumerateDnsNames().Cast<object>()
				.Concat(extension.EnumerateIPAddresses()))
			.Select(name => name.ToString())
			.ToList();

		Assert.Contains("localhost", names);
		Assert.Contains("127.0.0.1", names);
	}

	[Fact]
	public void Generate_UsesMlDsa65CertificatesAndSha384PinsWhenSupported()
	{
		if (!MLDsa.IsSupported)
			return;

		using var set = EphemeralCertificateSet.Generate(EphemeralCertificateAlgorithm.MlDsa65);

		Assert.Equal(EphemeralCertificateAlgorithm.MlDsa65, set.Algorithm);
		Assert.Equal(EphemeralCertificateSet.CertificateAlgorithmOid, set.ServerCertificate.PublicKey.Oid.Value);
		Assert.Equal(EphemeralCertificateSet.CertificateAlgorithmOid, set.ServerCertificate.SignatureAlgorithm.Value);
		Assert.Equal(EphemeralCertificateSet.CertificateAlgorithmOid, set.ClientCertificate.PublicKey.Oid.Value);
		Assert.Equal(EphemeralCertificateSet.CertificateAlgorithmOid, set.ClientCertificate.SignatureAlgorithm.Value);

#pragma warning disable SYSLIB5006
		using var serverPublicKey = set.ServerCertificate.GetMLDsaPublicKey();
		using var clientPublicKey = set.ClientCertificate.GetMLDsaPublicKey();
#pragma warning restore SYSLIB5006
		Assert.NotNull(serverPublicKey);
		Assert.NotNull(clientPublicKey);
		Assert.Null(set.ServerCertificate.GetECDsaPublicKey());
		Assert.Null(set.ClientCertificate.GetECDsaPublicKey());

		Assert.Equal(SHA384.HashSizeInBytes, set.ServerPublicKeyPin.Length);
		Assert.Equal(SHA384.HashSizeInBytes, set.ClientPublicKeyPin.Length);
	}

	[Fact]
	public void Generate_EcdsaP384Fallback_UsesEcdsaP384CertificatesAndSha384Pins()
	{
		using var set = EphemeralCertificateSet.Generate(EphemeralCertificateAlgorithm.EcdsaP384);

		Assert.Equal(EphemeralCertificateAlgorithm.EcdsaP384, set.Algorithm);
		Assert.Equal(EphemeralCertificateSet.EcdsaPublicKeyOid, set.ServerCertificate.PublicKey.Oid.Value);
		Assert.Equal(EphemeralCertificateSet.EcdsaSha384SignatureOid, set.ServerCertificate.SignatureAlgorithm.Value);
		Assert.Equal(EphemeralCertificateSet.EcdsaPublicKeyOid, set.ClientCertificate.PublicKey.Oid.Value);
		Assert.Equal(EphemeralCertificateSet.EcdsaSha384SignatureOid, set.ClientCertificate.SignatureAlgorithm.Value);

		using var serverPublicKey = set.ServerCertificate.GetECDsaPublicKey();
		using var clientPublicKey = set.ClientCertificate.GetECDsaPublicKey();
		Assert.NotNull(serverPublicKey);
		Assert.NotNull(clientPublicKey);
		Assert.Equal(384, serverPublicKey.KeySize);
		Assert.Equal(384, clientPublicKey.KeySize);
#pragma warning disable SYSLIB5006
		Assert.Null(set.ServerCertificate.GetMLDsaPublicKey());
		Assert.Null(set.ClientCertificate.GetMLDsaPublicKey());
#pragma warning restore SYSLIB5006

		Assert.Equal(SHA384.HashSizeInBytes, set.ServerPublicKeyPin.Length);
		Assert.Equal(SHA384.HashSizeInBytes, set.ClientPublicKeyPin.Length);

		using var reloaded = EphemeralCertificateSet.LoadServerCertificate(
			set.ServerCertificatePem, set.ServerPrivateKeyPem);
		using var reloadedPrivateKey = reloaded.GetECDsaPrivateKey();
		Assert.NotNull(reloadedPrivateKey);
		Assert.Equal(
			Convert.ToBase64String(set.ServerPublicKeyPin),
			Convert.ToBase64String(PeerCertificateValidation.ComputeSubjectPublicKeyInfoPin(reloaded)));
	}

	[Theory]
	[InlineData(true, true, EphemeralCertificateAlgorithm.MlDsa65)]
	[InlineData(true, false, EphemeralCertificateAlgorithm.EcdsaP384)]
	[InlineData(false, true, EphemeralCertificateAlgorithm.EcdsaP384)]
	[InlineData(false, false, EphemeralCertificateAlgorithm.EcdsaP384)]
	public void SelectAlgorithm_UsesMlDsa65OnlyWhenBothEndpointsSupportIt(
		bool localSupportsMlDsa,
		bool remoteSupportsMlDsa,
		EphemeralCertificateAlgorithm expected)
	{
		Assert.Equal(expected, EphemeralCertificateSet.SelectAlgorithm(localSupportsMlDsa, remoteSupportsMlDsa));
	}

	[Fact]
	public void LoadServerCertificate_ThrowsActionablePlatformNotSupported_WhenMlDsaCertLoadedWithoutSupport()
	{
		using var ecdsaSet = EphemeralCertificateSet.Generate(EphemeralCertificateAlgorithm.EcdsaP384);
		Assert.False(EphemeralCertificateSet.CertificateUsesMlDsa(ecdsaSet.ServerCertificatePem));

		using var ecdsaReloaded = EphemeralCertificateSet.LoadServerCertificate(
			ecdsaSet.ServerCertificatePem, ecdsaSet.ServerPrivateKeyPem, mlDsaSupported: false);
		using var ecdsaKey = ecdsaReloaded.GetECDsaPrivateKey();
		Assert.NotNull(ecdsaKey);

		if (!MLDsa.IsSupported)
			return;

		using var mlDsaSet = EphemeralCertificateSet.Generate(EphemeralCertificateAlgorithm.MlDsa65);
		Assert.True(EphemeralCertificateSet.CertificateUsesMlDsa(mlDsaSet.ServerCertificatePem));

		var ex = Assert.Throws<PlatformNotSupportedException>(() =>
			EphemeralCertificateSet.LoadServerCertificate(
				mlDsaSet.ServerCertificatePem, mlDsaSet.ServerPrivateKeyPem, mlDsaSupported: false));
		Assert.Contains("OpenSSL 3.5+", ex.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void ServerCertificatePem_RoundTripsThroughTheFrameMaterial()
	{
		using var set = EphemeralCertificateSet.Generate();

		using var reloaded = EphemeralCertificateSet.LoadServerCertificate(
			set.ServerCertificatePem, set.ServerPrivateKeyPem);

		AssertHasMatchingPrivateKey(reloaded, set.Algorithm);
		Assert.Equal(
			Convert.ToBase64String(set.ServerPublicKeyPin),
			Convert.ToBase64String(PeerCertificateValidation.ComputeSubjectPublicKeyInfoPin(reloaded)));
	}

	[Fact]
	public void Frame_RoundTripsTheThreeRecords()
	{
		using var set = EphemeralCertificateSet.Generate();

		using var buffer = new MemoryStream();
		CertificateFrame.Write(buffer,
			set.ServerCertificatePem, set.ServerPrivateKeyPem, set.ClientCertificatePem);

		buffer.Position = 0;
		var content = CertificateFrame.Read(buffer);

		Assert.Equal(set.ServerCertificatePem, content.ServerCertificatePem);
		Assert.Equal(set.ServerPrivateKeyPem, content.ServerPrivateKeyPem);
		Assert.Equal(set.ClientCertificatePem, content.ClientCertificatePem);
	}

	[Fact]
	public void Frame_RejectsAStreamThatDoesNotStartWithTheMagic()
	{
		using var buffer = new MemoryStream("not-a-certificate-frame"u8.ToArray());

		Assert.Throws<InvalidDataException>(() => CertificateFrame.Read(buffer));
	}

	[Fact]
	public void Frame_RejectsAnOutOfRangeRecordLength()
	{
		using var buffer = new MemoryStream();
		buffer.Write("CCMTLS/1\n"u8);
		buffer.Write([0xFF, 0xFF, 0xFF, 0xFF]); // 4 GiB record: not something this frame can carry.
		buffer.Position = 0;

		Assert.Throws<InvalidDataException>(() => CertificateFrame.Read(buffer));
	}

	[Fact]
	public void Frame_RejectsATruncatedStream()
	{
		using var set = EphemeralCertificateSet.Generate();
		using var complete = new MemoryStream();
		CertificateFrame.Write(complete, set.ServerCertificatePem, set.ServerPrivateKeyPem, set.ClientCertificatePem);

		var truncated = new MemoryStream(complete.ToArray()[..(int)(complete.Length / 2)]);
		Assert.Throws<EndOfStreamException>(() => CertificateFrame.Read(truncated));
	}

	[Fact]
	public void ReimportForTlsKeyContainer_WhenPkcs12LoaderThrows_ReturnsUndisposedOriginalAndZeroesPfxBuffer()
	{
		using var set = EphemeralCertificateSet.Generate();
		using var original = EphemeralCertificateSet.LoadServerCertificate(
			set.ServerCertificatePem, set.ServerPrivateKeyPem);
		byte[]? observedBuffer = null;

		var result = EphemeralCertificateSet.ReimportForTlsKeyContainer(
			original,
			allowFallback: true,
			pkcs12Loader: pfx =>
			{
				observedBuffer = pfx;
				Assert.Contains(pfx, b => b != 0);
				throw new CryptographicException("Simulated PKCS#12 load failure");
			});

		Assert.Same(original, result);
		AssertHasMatchingPrivateKey(result, set.Algorithm);
		Assert.NotNull(observedBuffer);
		Assert.All(observedBuffer!, b => Assert.Equal((byte)0, b));
	}

	[Fact]
	public void ReimportForTlsKeyContainer_WhenPkcs12LoaderSucceeds_DisposesOriginalAndZeroesPfxBuffer()
	{
		using var set = EphemeralCertificateSet.Generate();
		var original = EphemeralCertificateSet.LoadServerCertificate(
			set.ServerCertificatePem, set.ServerPrivateKeyPem);
		byte[]? observedBuffer = null;

		using var result = EphemeralCertificateSet.ReimportForTlsKeyContainer(
			original,
			allowFallback: false,
			pkcs12Loader: pfx =>
			{
				observedBuffer = pfx;
				return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
			});

		Assert.NotSame(original, result);
		Assert.Equal(IntPtr.Zero, original.Handle);
		if (set.Algorithm == EphemeralCertificateAlgorithm.MlDsa65)
		{
#pragma warning disable SYSLIB5006
			Assert.ThrowsAny<Exception>(() => original.GetMLDsaPrivateKey());
#pragma warning restore SYSLIB5006
		}
		else
		{
			Assert.ThrowsAny<Exception>(() => original.GetECDsaPrivateKey());
		}
		AssertHasMatchingPrivateKey(result, set.Algorithm);
		Assert.NotNull(observedBuffer);
		Assert.All(observedBuffer!, b => Assert.Equal((byte)0, b));
	}

	[Fact(Timeout = 10000)]
	public async Task Frame_ReadWithTimeout_ThrowsTimeoutExceptionWhenStreamStalls()
	{
		using var stallingStream = new BlockingStream();
		try
		{
			await Assert.ThrowsAsync<TimeoutException>(
				() => Task.Run(() => CertificateFrame.Read(stallingStream, TimeSpan.FromMilliseconds(100))));
		}
		finally
		{
			stallingStream.Release();
		}
	}

	private static void AssertHasMatchingPrivateKey(X509Certificate2 certificate, EphemeralCertificateAlgorithm algorithm)
	{
		if (algorithm == EphemeralCertificateAlgorithm.MlDsa65)
		{
#pragma warning disable SYSLIB5006
			using var key = certificate.GetMLDsaPrivateKey();
#pragma warning restore SYSLIB5006
			Assert.NotNull(key);
		}
		else
		{
			using var key = certificate.GetECDsaPrivateKey();
			Assert.NotNull(key);
		}
	}

	private sealed class BlockingStream : Stream
	{
		private readonly ManualResetEventSlim _release = new(false);

		public void Release() => _release.Set();

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		public override int Read(byte[] buffer, int offset, int count)
		{
			_release.Wait();
			return 0;
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_release.Set();
				_release.Dispose();
			}
			base.Dispose(disposing);
		}
	}
}
