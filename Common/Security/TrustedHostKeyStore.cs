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
using System.Linq;
using CrabCommander.Common.Settings;

namespace CrabCommander.Common.Security;

/// <summary>
/// App-managed store for trusted SSH server host keys in <c>settings.db</c>.
///
/// Unlike convenience caches, all lookups are <b>fail-closed</b>: if the SQLite database cannot be
/// opened, migrated, or queried, the exception propagates rather than falling back to an empty
/// trust set (which would quietly turn a mismatch or DB corruption into a fresh trust prompt).
/// </summary>
public sealed class TrustedHostKeyStore
{
	private readonly Func<SettingsDbContext> _dbFactory;

	public TrustedHostKeyStore() : this(() => new SettingsDbContext()) { }

	public TrustedHostKeyStore(Func<SettingsDbContext> dbFactory)
	{
		_dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
	}

	public static string NormalizeHost(string host)
	{
		if (string.IsNullOrWhiteSpace(host))
			throw new ArgumentException("Host must not be empty.", nameof(host));

		return host.Trim().ToLowerInvariant();
	}

	/// <summary>
	/// Returns all pinned host-key entries for <paramref name="host"/> and <paramref name="port"/>.
	/// Throws if the database cannot be read or migrated.
	/// </summary>
	public IReadOnlyList<TrustedSshHostKeyEntry> GetForHost(string host, int port)
	{
		var normalizedHost = NormalizeHost(host);
		try
		{
			using var db = _dbFactory();
			db.MigrateSchema();
			return db.TrustedSshHostKeys
				.Where(entry => entry.Host == normalizedHost && entry.Port == port)
				.OrderBy(entry => entry.KeyType)
				.ToList();
		}
		catch (InvalidOperationException)
		{
			throw;
		}
		catch (Exception ex)
		{
			throw new InvalidOperationException(
				$"Could not read trusted SSH host keys for {normalizedHost}:{port} from settings database: {ex.Message}",
				ex);
		}
	}

	/// <summary>
	/// Returns every pinned SSH host key ordered by host, port, and key type.
	/// </summary>
	public IReadOnlyList<TrustedSshHostKeyEntry> GetAll()
	{
		try
		{
			using var db = _dbFactory();
			db.MigrateSchema();
			return db.TrustedSshHostKeys
				.OrderBy(entry => entry.Host)
				.ThenBy(entry => entry.Port)
				.ThenBy(entry => entry.KeyType)
				.ToList();
		}
		catch (InvalidOperationException)
		{
			throw;
		}
		catch (Exception ex)
		{
			throw new InvalidOperationException(
				$"Could not read trusted SSH host keys from settings database: {ex.Message}",
				ex);
		}
	}

	/// <summary>
	/// Inserts or updates a trusted host key for <paramref name="host"/>:<paramref name="port"/>.
	/// </summary>
	public TrustedSshHostKeyEntry Remember(
		string host,
		int port,
		string keyType,
		byte[] publicKeyBlob,
		DateTime? utcNow = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(keyType);
		ArgumentNullException.ThrowIfNull(publicKeyBlob);

		var normalizedHost = NormalizeHost(host);
		var normalizedKeyType = SshHostKeyValidator.NormalizeKeyType(keyType);
		var now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
		var fingerprint = SshHostKeyValidator.FormatSha256Fingerprint(publicKeyBlob);
		var base64 = Convert.ToBase64String(publicKeyBlob);

		using var db = _dbFactory();
		db.MigrateSchema();

		var existing = db.TrustedSshHostKeys.Find(normalizedHost, port, normalizedKeyType);
		if (existing is null)
		{
			existing = new TrustedSshHostKeyEntry
			{
				Host = normalizedHost,
				Port = port,
				KeyType = normalizedKeyType,
				PublicKeyBase64 = base64,
				FingerprintSha256 = fingerprint,
				FirstSeenUtc = now,
				LastVerifiedUtc = now,
			};
			db.TrustedSshHostKeys.Add(existing);
		}
		else
		{
			existing.PublicKeyBase64 = base64;
			existing.FingerprintSha256 = fingerprint;
			existing.LastVerifiedUtc = now;
		}

		db.SaveChanges();
		return existing;
	}

	/// <summary>
	/// Updates <see cref="TrustedSshHostKeyEntry.LastVerifiedUtc"/> after an already-verified match.
	/// </summary>
	public void TouchLastVerified(string host, int port, string keyType, DateTime? utcNow = null)
	{
		var normalizedHost = NormalizeHost(host);
		var normalizedKeyType = SshHostKeyValidator.NormalizeKeyType(keyType);
		var now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();

		using var db = _dbFactory();
		db.MigrateSchema();
		var existing = db.TrustedSshHostKeys.Find(normalizedHost, port, normalizedKeyType);
		if (existing is null)
			return;

		existing.LastVerifiedUtc = now;
		db.SaveChanges();
	}

	/// <summary>
	/// Removes pinned key(s) for <paramref name="host"/>:<paramref name="port"/> (all key types if
	/// <paramref name="keyType"/> is null).
	/// </summary>
	public int Forget(string host, int port, string? keyType = null)
	{
		var normalizedHost = NormalizeHost(host);
		using var db = _dbFactory();
		db.MigrateSchema();

		var query = db.TrustedSshHostKeys.Where(entry => entry.Host == normalizedHost && entry.Port == port);
		if (!string.IsNullOrWhiteSpace(keyType))
		{
			var normalizedKeyType = SshHostKeyValidator.NormalizeKeyType(keyType);
			query = query.Where(entry => entry.KeyType == normalizedKeyType);
		}

		var entries = query.ToList();
		if (entries.Count == 0)
			return 0;

		db.TrustedSshHostKeys.RemoveRange(entries);
		db.SaveChanges();
		return entries.Count;
	}

	/// <summary>Removes every pinned SSH host key from the settings database.</summary>
	public int ForgetAll()
	{
		using var db = _dbFactory();
		db.MigrateSchema();
		var entries = db.TrustedSshHostKeys.ToList();
		if (entries.Count == 0)
			return 0;

		db.TrustedSshHostKeys.RemoveRange(entries);
		db.SaveChanges();
		return entries.Count;
	}
}
