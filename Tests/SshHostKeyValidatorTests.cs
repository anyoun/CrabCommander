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
using CrabCommander.Common.Security;
using CrabCommander.Common.Settings;
using Renci.SshNet;
using Xunit;

namespace CrabCommander.Tests;

public sealed class SshHostKeyValidatorTests
{
	private static readonly byte[] Ed25519KeyA = [1, 2, 3, 4, 5, 6];
	private static readonly byte[] Ed25519KeyB = [9, 8, 7, 6, 5, 4];
	private static readonly byte[] RsaKey = [20, 21, 22, 23];

	private static KnownHostsLookupResult EmptyKnownHosts => new([], [], []);

	[Fact]
	public void Evaluate_ReturnsUnknownWhenNeitherStoreHasEntries()
	{
		var result = SshHostKeyValidator.Evaluate("ssh-ed25519", Ed25519KeyA, [], EmptyKnownHosts);

		Assert.Equal(HostKeyVerdict.Unknown, result.Verdict);
		Assert.Equal(SshHostKeyValidator.FormatSha256Fingerprint(Ed25519KeyA), result.PresentedFingerprintSha256);
	}

	[Fact]
	public void Evaluate_MatchesExactKeyInAppSettingsOrKnownHosts()
	{
		var appEntry = new TrustedSshHostKeyEntry
		{
			Host = "example.com",
			Port = 22,
			KeyType = "ssh-ed25519",
			PublicKeyBase64 = Convert.ToBase64String(Ed25519KeyA),
			FingerprintSha256 = SshHostKeyValidator.FormatSha256Fingerprint(Ed25519KeyA),
		};

		var fromApp = SshHostKeyValidator.Evaluate("ssh-ed25519", Ed25519KeyA, [appEntry], EmptyKnownHosts);
		Assert.Equal(HostKeyVerdict.Match, fromApp.Verdict);
		Assert.True(fromApp.MatchedInAppSettings);

		var kh = new KnownHostsLookupResult(
			[new KnownHostKeyRecord("/home/user/.ssh/known_hosts", 3, "ssh-rsa", RsaKey, SshHostKeyValidator.FormatSha256Fingerprint(RsaKey))],
			[],
			["/home/user/.ssh/known_hosts"]);
		var fromKnownHosts = SshHostKeyValidator.Evaluate("rsa-sha2-512", RsaKey, [], kh);
		Assert.Equal(HostKeyVerdict.Match, fromKnownHosts.Verdict);
		Assert.False(fromKnownHosts.MatchedInAppSettings);
	}

	[Fact]
	public void Evaluate_DetectsMismatchAndAlgorithmDowngrade()
	{
		var appEntry = new TrustedSshHostKeyEntry
		{
			Host = "example.com",
			Port = 22,
			KeyType = "ssh-ed25519",
			PublicKeyBase64 = Convert.ToBase64String(Ed25519KeyA),
			FingerprintSha256 = SshHostKeyValidator.FormatSha256Fingerprint(Ed25519KeyA),
		};

		// Same key type, different key blob -> Mismatch.
		var differentKey = SshHostKeyValidator.Evaluate("ssh-ed25519", Ed25519KeyB, [appEntry], EmptyKnownHosts);
		Assert.Equal(HostKeyVerdict.Mismatch, differentKey.Verdict);
		Assert.Equal(HostKeyMismatchSource.AppSettings, differentKey.MismatchSource);

		// Different key algorithm when host already has a pin -> Mismatch (not Unknown).
		var downgradedAlgo = SshHostKeyValidator.Evaluate("ssh-rsa", RsaKey, [appEntry], EmptyKnownHosts);
		Assert.Equal(HostKeyVerdict.Mismatch, downgradedAlgo.Verdict);
		Assert.Equal(HostKeyMismatchSource.AppSettings, downgradedAlgo.MismatchSource);
	}

	[Fact]
	public void Evaluate_RejectsRevokedKeyEvenIfInAppSettings()
	{
		var appEntry = new TrustedSshHostKeyEntry
		{
			Host = "example.com",
			Port = 22,
			KeyType = "ssh-ed25519",
			PublicKeyBase64 = Convert.ToBase64String(Ed25519KeyA),
			FingerprintSha256 = SshHostKeyValidator.FormatSha256Fingerprint(Ed25519KeyA),
		};
		var kh = new KnownHostsLookupResult(
			[],
			[new KnownHostKeyRecord("/etc/ssh/ssh_known_hosts", 1, "ssh-ed25519", Ed25519KeyA, SshHostKeyValidator.FormatSha256Fingerprint(Ed25519KeyA))],
			["/etc/ssh/ssh_known_hosts"]);

		var result = SshHostKeyValidator.Evaluate("ssh-ed25519", Ed25519KeyA, [appEntry], kh);
		Assert.Equal(HostKeyVerdict.Revoked, result.Verdict);
	}

	[Fact]
	public void RestrictHostKeyAlgorithms_LimitsToPinnedAlgorithms()
	{
		var connectionInfo = new ConnectionInfo("127.0.0.1", 22, "user", new PasswordAuthenticationMethod("user", "pass"));
		Assert.True(connectionInfo.HostKeyAlgorithms.Count > 1);

		SshHostKeyValidator.RestrictHostKeyAlgorithms(connectionInfo, ["ssh-ed25519"]);
		Assert.Equal(["ssh-ed25519"], new List<string>(connectionInfo.HostKeyAlgorithms.Keys));

		var rsaInfo = new ConnectionInfo("127.0.0.1", 22, "user", new PasswordAuthenticationMethod("user", "pass"));
		SshHostKeyValidator.RestrictHostKeyAlgorithms(rsaInfo, ["ssh-rsa"]);
		Assert.All(rsaInfo.HostKeyAlgorithms.Keys, k => Assert.Contains(k, new[] { "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa" }));
		Assert.NotEmpty(rsaInfo.HostKeyAlgorithms);
	}
}
