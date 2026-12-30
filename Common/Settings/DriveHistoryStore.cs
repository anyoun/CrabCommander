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
using System.Globalization;
using System.Linq;
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.Common.Settings;

/// <summary>How often, how recently, and with which filter query a drive was opened.</summary>
public sealed record DriveUsage(string RootPath, int UseCount, DateTimeOffset LastUsedUtc, string LastQueryPhrase);

/// <summary>
/// Per-server drive/volume selection history kept in the settings database (schema version 7).
/// Best-effort: database failures fall back to an in-memory map rather than blocking navigation.
/// </summary>
public sealed class DriveHistoryStore
{
    private static readonly ILogger Logger = LoggerFactory.CreateLogger();

    private readonly Func<SettingsDbContext>? _dbFactory;
    private readonly Dictionary<(string ServerKey, string RootPath), DriveUsage> _cache = [];
    private readonly HashSet<string> _loadedServers = new(StringComparer.Ordinal);
    private bool _persistenceDisabled;

    public DriveHistoryStore() : this(() => new SettingsDbContext())
    {
    }

    public DriveHistoryStore(Func<SettingsDbContext>? dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public bool IsPersistent => _dbFactory is not null && !_persistenceDisabled;

    public IReadOnlyDictionary<string, DriveUsage> Load(string serverKey)
    {
        var key = NormalizeServerKey(serverKey);
        if (_dbFactory is not null && !_persistenceDisabled && !_loadedServers.Contains(key))
        {
            try
            {
                using var db = _dbFactory();
                db.MigrateSchema();

                foreach (var row in db.DriveHistory.AsNoTracking().Where(e => e.ServerKey == key).ToList())
                {
                    _cache[(key, row.RootPath)] = ToUsage(row);
                }

                _loadedServers.Add(key);
            }
            catch (Exception ex)
            {
                _persistenceDisabled = true;
                Logger.Warn($"Drive history disabled on load for '{key}': {ex.Message}");
            }
        }

        var result = new Dictionary<string, DriveUsage>(StringComparer.OrdinalIgnoreCase);
        foreach (var ((entryServer, rootPath), usage) in _cache)
        {
            if (string.Equals(entryServer, key, StringComparison.Ordinal))
            {
                result[rootPath] = usage;
            }
        }

        return result;
    }

    public void Record(string serverKey, string rootPath, string? queryPhrase = null, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return;
        }

        var key = NormalizeServerKey(serverKey);
        _ = Load(key);

        var timestamp = now ?? DateTimeOffset.UtcNow;
        var phrase = queryPhrase ?? string.Empty;

        var existingKey = _cache.Keys.FirstOrDefault(k =>
            string.Equals(k.ServerKey, key, StringComparison.Ordinal) &&
            string.Equals(k.RootPath, rootPath, StringComparison.OrdinalIgnoreCase));

        var canonicalRoot = existingKey.RootPath ?? rootPath;
        var previousCount = existingKey.RootPath is not null ? _cache[existingKey].UseCount : 0;
        var updated = new DriveUsage(canonicalRoot, previousCount + 1, timestamp, phrase);
        _cache[(key, canonicalRoot)] = updated;

        if (_dbFactory is null || _persistenceDisabled)
        {
            return;
        }

        try
        {
            using var db = _dbFactory();
            db.MigrateSchema();

            var row = db.DriveHistory.FirstOrDefault(e => e.ServerKey == key && e.RootPath == canonicalRoot);
            if (row is null)
            {
                row = new DriveHistoryEntry
                {
                    ServerKey = key,
                    RootPath = canonicalRoot,
                };
                db.DriveHistory.Add(row);
            }

            row.UseCount = updated.UseCount;
            row.LastUsedUtc = updated.LastUsedUtc.ToString("O", CultureInfo.InvariantCulture);
            row.LastQueryPhrase = phrase;
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            _persistenceDisabled = true;
            Logger.Warn($"Drive history disabled on record for '{key}': {ex.Message}");
        }
    }

    private static string NormalizeServerKey(string? serverKey) =>
        string.IsNullOrWhiteSpace(serverKey) ? ServerScopeKey.Local : serverKey;

    private static DriveUsage ToUsage(DriveHistoryEntry row)
    {
        var parsed = DateTimeOffset.TryParse(
            row.LastUsedUtc,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var dto)
            ? dto
            : DateTimeOffset.MinValue;
        return new DriveUsage(row.RootPath, row.UseCount, parsed, row.LastQueryPhrase);
    }
}
