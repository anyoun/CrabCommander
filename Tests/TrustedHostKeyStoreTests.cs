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
using CrabCommander.Common.Security;
using CrabCommander.Common.Settings;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

public sealed class TrustedHostKeyStoreTests : IDisposable
{
	private readonly string _root;
	private readonly string _dbPath;

	public TrustedHostKeyStoreTests()
	{
		_root = Path.Combine(Path.GetTempPath(), $"CrabCommander.TrustedHosts.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(_root);
		_dbPath = Path.Combine(_root, "settings.db");
	}

	public void Dispose()
	{
		try { System.IO.Directory.Delete(_root, true); } catch { }
	}

	private TrustedHostKeyStore CreateStore() =>
		new(() => new SettingsDbContext(
			new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options));

	[Fact]
	public void Remember_GetForHost_Touch_And_Forget_RoundTrip()
	{
		var store = CreateStore();
		var t1 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
		var t2 = t1.AddHours(4);
		var key = new byte[] { 10, 20, 30, 40, 50 };

		var saved = store.Remember("Example.COM ", 2222, "rsa-sha2-512", key, t1);
		Assert.Equal("example.com", saved.Host);
		Assert.Equal(2222, saved.Port);
		Assert.Equal("ssh-rsa", saved.KeyType);
		Assert.Equal(SshHostKeyValidator.FormatSha256Fingerprint(key), saved.FingerprintSha256);
		Assert.Equal(t1, saved.FirstSeenUtc);
		Assert.Equal(t1, saved.LastVerifiedUtc);

		store.TouchLastVerified("example.com", 2222, "ssh-rsa", t2);
		var loaded = Assert.Single(store.GetForHost("EXAMPLE.COM", 2222));
		Assert.Equal(t1, loaded.FirstSeenUtc);
		Assert.Equal(t2, loaded.LastVerifiedUtc);

		Assert.Equal(1, store.Forget("example.com", 2222, "ssh-rsa"));
		Assert.Empty(store.GetForHost("example.com", 2222));
	}

	[Fact]
	public void GetForHost_FailsClosedWhenDatabaseIsCorruptedOrUnreadable()
	{
		var badStore = new TrustedHostKeyStore(() => throw new IOException("disk I/O error"));

		var ex = Assert.Throws<InvalidOperationException>(() => badStore.GetForHost("example.com", 22));
		Assert.Contains("Could not read trusted SSH host keys", ex.Message);
		Assert.Throws<InvalidOperationException>(() => badStore.GetAll());
	}

	[Fact]
	public void ForgetAll_ClearsAllEntriesAcrossHosts()
	{
		var store = CreateStore();
		store.Remember("host-a", 22, "ssh-ed25519", [1, 2, 3]);
		store.Remember("host-b", 2222, "ssh-ed25519", [4, 5, 6]);

		Assert.Equal(2, store.GetAll().Count);
		Assert.Equal(2, store.ForgetAll());
		Assert.Empty(store.GetAll());
	}
}
