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
using System.Security.Cryptography;
using System.Text;
using CrabCommander.Common.Security;
using Xunit;

namespace CrabCommander.Tests;

public sealed class KnownHostsReaderTests : IDisposable
{
	private readonly string _root;

	public KnownHostsReaderTests()
	{
		_root = Path.Combine(Path.GetTempPath(), $"CrabCommander.KnownHosts.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(_root);
	}

	public void Dispose()
	{
		try { System.IO.Directory.Delete(_root, true); } catch { }
	}

	private string WriteKnownHosts(string name, string contents)
	{
		var path = Path.Combine(_root, name);
		File.WriteAllText(path, contents);
		return path;
	}

	[Fact]
	public void Lookup_ParsesPlainNonStandardPortWildcardsAndNegations()
	{
		var keyA = new byte[] { 1, 2, 3, 4, 5 };
		var keyB = new byte[] { 6, 7, 8, 9, 10 };
		var path = WriteKnownHosts("known_hosts", $"""
			# Comment line

			build.example.com,192.0.2.10 ssh-ed25519 {Convert.ToBase64String(keyA)} comment
			[alt.example.com]:2222 ecdsa-sha2-nistp256 {Convert.ToBase64String(keyB)}
			*.internal.example,!db.internal.example ssh-ed25519 {Convert.ToBase64String(keyA)}
			@cert-authority *.example.com ssh-ed25519 {Convert.ToBase64String(keyA)}
			""");

		var reader = new KnownHostsReader([path]);

		var plain = reader.Lookup("BUILD.EXAMPLE.COM", 22);
		Assert.Single(plain.MatchingEntries);
		Assert.Equal(keyA, plain.MatchingEntries[0].PublicKeyBlob);
		Assert.Equal("ssh-ed25519", plain.MatchingEntries[0].KeyType);

		var customPort = reader.Lookup("alt.example.com", 2222);
		Assert.Single(customPort.MatchingEntries);
		Assert.Equal(keyB, customPort.MatchingEntries[0].PublicKeyBlob);

		Assert.Empty(reader.Lookup("alt.example.com", 22).MatchingEntries);
		Assert.Single(reader.Lookup("app.internal.example", 22).MatchingEntries);
		Assert.Empty(reader.Lookup("db.internal.example", 22).MatchingEntries);
	}

	[Fact]
	public void Lookup_MatchesHashedOpenSshEntries()
	{
		var key = new byte[] { 11, 22, 33, 44 };
		var salt = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 };
		var hashedHost22 = FormatHashedHost("bastion.example.com", 22, salt);
		var hashedHost2222 = FormatHashedHost("bastion.example.com", 2222, salt);

		var path = WriteKnownHosts("known_hosts_hashed", $"""
			{hashedHost22} ssh-ed25519 {Convert.ToBase64String(key)}
			{hashedHost2222} ssh-ed25519 {Convert.ToBase64String(key)}
			""");

		var reader = new KnownHostsReader([path]);
		Assert.Single(reader.Lookup("bastion.example.com", 22).MatchingEntries);
		Assert.Single(reader.Lookup("bastion.example.com", 2222).MatchingEntries);
		Assert.Empty(reader.Lookup("bastion.example.com", 2200).MatchingEntries);
		Assert.Empty(reader.Lookup("other.example.com", 22).MatchingEntries);
	}

	[Fact]
	public void Lookup_DetectsRevokedEntriesByHostOrResolvedIp()
	{
		var revokedKey = new byte[] { 99, 98, 97, 96 };
		var path = WriteKnownHosts("known_hosts_revoked", $"""
			@revoked 198.51.100.42 ssh-ed25519 {Convert.ToBase64String(revokedKey)}
			""");

		var reader = new KnownHostsReader([path]);
		var result = reader.Lookup("app.example.com", 22, resolvedIp: "198.51.100.42");

		Assert.Empty(result.MatchingEntries);
		Assert.Single(result.RevokedEntries);
		Assert.Equal(revokedKey, result.RevokedEntries[0].PublicKeyBlob);
	}

	private static string FormatHashedHost(string host, int port, byte[] salt)
	{
		var candidate = port == 22 ? host : $"[{host}]:{port}";
		var hash = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(candidate));
		return $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(hash)}";
	}
}
