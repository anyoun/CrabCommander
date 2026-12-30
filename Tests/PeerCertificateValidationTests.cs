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
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CrabCommander.Common.Security;
using Xunit;

namespace CrabCommander.Tests;

public class PeerCertificateValidationTests
{
	private static readonly DateTime Now = new(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc);

	[Fact]
	public void AcceptsTheServerCertificateWithTheMatchingPin()
	{
		using var set = EphemeralCertificateSet.Generate(Now);

		var accepted = PeerCertificateValidation.IsExpectedPeer(
			set.ServerCertificate, set.ServerPublicKeyPin,
			PeerCertificateValidation.ServerAuthenticationEku, Now);

		Assert.True(accepted);
	}

	[Fact]
	public void AcceptsTheClientCertificateWithTheMatchingPin()
	{
		using var set = EphemeralCertificateSet.Generate(Now);

		var accepted = PeerCertificateValidation.IsExpectedPeer(
			set.ClientCertificate, set.ClientPublicKeyPin,
			PeerCertificateValidation.ClientAuthenticationEku, Now);

		Assert.True(accepted);
	}

	[Fact]
	public void RejectsAnUnrelatedCertificate()
	{
		using var expected = EphemeralCertificateSet.Generate(Now);
		using var other = EphemeralCertificateSet.Generate(Now);

		var accepted = PeerCertificateValidation.IsExpectedPeer(
			other.ServerCertificate, expected.ServerPublicKeyPin,
			PeerCertificateValidation.ServerAuthenticationEku, Now);

		Assert.False(accepted);
	}

	[Fact]
	public void RejectsTheClientLeafWhenAServerCertificateIsExpected()
	{
		using var set = EphemeralCertificateSet.Generate(Now);

		// Same key material, wrong role: the client leaf does not carry the serverAuth EKU.
		var accepted = PeerCertificateValidation.IsExpectedPeer(
			set.ClientCertificate, set.ClientPublicKeyPin,
			PeerCertificateValidation.ServerAuthenticationEku, Now);

		Assert.False(accepted);
	}

	[Fact]
	public void RejectsTheServerLeafWhenAClientCertificateIsExpected()
	{
		using var set = EphemeralCertificateSet.Generate(Now);

		var accepted = PeerCertificateValidation.IsExpectedPeer(
			set.ServerCertificate, set.ServerPublicKeyPin,
			PeerCertificateValidation.ClientAuthenticationEku, Now);

		Assert.False(accepted);
	}

	[Fact]
	public void RejectsACertificateThatHasExpired()
	{
		// Generated so that its seven-day window closed three days before "now".
		using var set = EphemeralCertificateSet.Generate(Now.AddDays(-10));

		var accepted = PeerCertificateValidation.IsExpectedPeer(
			set.ServerCertificate, set.ServerPublicKeyPin,
			PeerCertificateValidation.ServerAuthenticationEku, Now);

		Assert.False(accepted);
	}

	[Fact]
	public void RejectsANullCertificate()
	{
		using var set = EphemeralCertificateSet.Generate(Now);

		var accepted = PeerCertificateValidation.IsExpectedPeer(
			null, set.ServerPublicKeyPin,
			PeerCertificateValidation.ServerAuthenticationEku, Now);

		Assert.False(accepted);
	}

	[Fact]
	public void ValidityPeriodCoversTheGeneratedWindow()
	{
		using var set = EphemeralCertificateSet.Generate(Now);

		Assert.True(PeerCertificateValidation.IsWithinValidityPeriod(set.ServerCertificate, Now));
		Assert.False(PeerCertificateValidation.IsWithinValidityPeriod(set.ServerCertificate, Now.AddDays(8)));
	}

	[Fact]
	public void ServerLeafCarriesOnlyTheServerEku()
	{
		using var set = EphemeralCertificateSet.Generate(Now);

		Assert.True(PeerCertificateValidation.HasExtendedKeyUsage(set.ServerCertificate, PeerCertificateValidation.ServerAuthenticationEku));
		Assert.False(PeerCertificateValidation.HasExtendedKeyUsage(set.ServerCertificate, PeerCertificateValidation.ClientAuthenticationEku));
	}

	[Fact]
	public void ComputeSubjectPublicKeyInfoPin_UsesSha384DigestOfSpki()
	{
		using var set = EphemeralCertificateSet.Generate(Now);

		var expected = SHA384.HashData(set.ServerCertificate.PublicKey.ExportSubjectPublicKeyInfo());
		var actual = PeerCertificateValidation.ComputeSubjectPublicKeyInfoPin(set.ServerCertificate);

		Assert.Equal(48, actual.Length);
		Assert.Equal(expected, actual);
	}
}
