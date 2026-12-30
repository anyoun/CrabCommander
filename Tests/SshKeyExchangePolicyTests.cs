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
using System.Linq;
using CrabCommander.Common.Security;
using Renci.SshNet;
using Xunit;

namespace CrabCommander.Tests;

public class SshKeyExchangePolicyTests
{
	[Fact]
	public void ConfigurePostQuantumPreference_ThrowsOnNullConnectionInfo()
	{
		Assert.Throws<ArgumentNullException>(() => SshKeyExchangePolicy.ConfigurePostQuantumPreference(null!));
	}

	[Fact]
	public void ConfigurePostQuantumPreference_HandlesEmptyKeyExchangeAlgorithms()
	{
		var connectionInfo = new ConnectionInfo(
			"127.0.0.1",
			22,
			"user",
			new PasswordAuthenticationMethod("user", "pass"));
		connectionInfo.KeyExchangeAlgorithms.Clear();

		SshKeyExchangePolicy.ConfigurePostQuantumPreference(connectionInfo);

		Assert.Empty(connectionInfo.KeyExchangeAlgorithms);
	}

	[Fact]
	public void ConfigurePostQuantumPreference_PrioritizesHybridPqAndStripsSha1WhileKeepingModernFallbacks()
	{
		var connectionInfo = new ConnectionInfo(
			"127.0.0.1",
			22,
			"user",
			new PasswordAuthenticationMethod("user", "pass"));

		SshKeyExchangePolicy.ConfigurePostQuantumPreference(connectionInfo);

		var kex = connectionInfo.KeyExchangeAlgorithms.Keys.ToList();

		Assert.True(kex.Count >= 4);
		Assert.Equal("mlkem768x25519-sha256", kex[0]);
		Assert.Equal("sntrup761x25519-sha512", kex[1]);
		Assert.Equal("sntrup761x25519-sha512@openssh.com", kex[2]);

		foreach (var deprecated in SshKeyExchangePolicy.DeprecatedKeyExchangeAlgorithms)
		{
			Assert.DoesNotContain(deprecated, kex);
		}

		Assert.Contains("curve25519-sha256", kex);
		Assert.True(kex.IndexOf("curve25519-sha256") > kex.IndexOf("sntrup761x25519-sha512@openssh.com"));
	}

	[Fact]
	public void ConfigurePostQuantumPreference_IsIdempotentAcrossRepeatedCalls()
	{
		var connectionInfo = new ConnectionInfo(
			"127.0.0.1",
			22,
			"user",
			new PasswordAuthenticationMethod("user", "pass"));

		SshKeyExchangePolicy.ConfigurePostQuantumPreference(connectionInfo);
		var firstOrder = connectionInfo.KeyExchangeAlgorithms.Keys.ToList();

		SshKeyExchangePolicy.ConfigurePostQuantumPreference(connectionInfo);
		var secondOrder = connectionInfo.KeyExchangeAlgorithms.Keys.ToList();

		Assert.Equal(firstOrder, secondOrder);
	}

	[Fact]
	public void ConfigurePostQuantumPreference_PreservesClassicalOrderWhenPqAlgorithmsAbsent()
	{
		var connectionInfo = new ConnectionInfo(
			"127.0.0.1",
			22,
			"user",
			new PasswordAuthenticationMethod("user", "pass"));
		var curve = connectionInfo.KeyExchangeAlgorithms["curve25519-sha256"];
		var ecdh = connectionInfo.KeyExchangeAlgorithms["ecdh-sha2-nistp256"];
		var sha1 = connectionInfo.KeyExchangeAlgorithms["diffie-hellman-group14-sha1"];

		connectionInfo.KeyExchangeAlgorithms.Clear();
		connectionInfo.KeyExchangeAlgorithms.Add("diffie-hellman-group14-sha1", sha1);
		connectionInfo.KeyExchangeAlgorithms.Add("ecdh-sha2-nistp256", ecdh);
		connectionInfo.KeyExchangeAlgorithms.Add("curve25519-sha256", curve);

		SshKeyExchangePolicy.ConfigurePostQuantumPreference(connectionInfo);

		Assert.Equal(["ecdh-sha2-nistp256", "curve25519-sha256"], connectionInfo.KeyExchangeAlgorithms.Keys.ToArray());
	}
}
