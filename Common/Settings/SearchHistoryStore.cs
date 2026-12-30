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

namespace CrabCommander.Common.Settings;

/// <summary>
/// Persisted MRU search query history backed by the SQLite <c>SearchHistory</c> table
/// (schema v18), capped at <see cref="MaxEntriesPerKind"/> entries per <c>(ServerKey, Kind)</c>.
/// </summary>
public sealed class SearchHistoryStore
{
    public const int MaxEntriesPerKind = 25;
    public const int KindInlineSearch = 0;
    public const int KindJump = 1;

    private readonly Func<SettingsDbContext>? _dbFactory;
    private readonly Func<DateTime> _utcNow;

    public SearchHistoryStore(Func<SettingsDbContext>? dbFactory, Func<DateTime>? utcNow = null)
    {
        _dbFactory = dbFactory;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public void Record(string serverKey, int kind, string query)
    {
        if (_dbFactory is null || string.IsNullOrWhiteSpace(serverKey))
        {
            return;
        }

        var trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        var nowTicks = _utcNow().Ticks;
        using var db = _dbFactory();
        db.MigrateSchema();
        using var tx = db.Database.BeginTransaction();

        var existing = db.SearchHistory
            .Where(h => h.ServerKey == serverKey && h.Kind == kind && h.Query == trimmed)
            .ToList();
        if (existing.Count > 0)
        {
            db.SearchHistory.RemoveRange(existing);
        }

        db.SearchHistory.Add(new SearchHistoryEntry
        {
            ServerKey = serverKey,
            Kind = kind,
            Query = trimmed,
            LastUsedUtcTicks = nowTicks,
        });
        db.SaveChanges();

        var overflow = db.SearchHistory
            .Where(h => h.ServerKey == serverKey && h.Kind == kind)
            .OrderByDescending(h => h.LastUsedUtcTicks)
            .ThenByDescending(h => h.Id)
            .Skip(MaxEntriesPerKind)
            .ToList();
        if (overflow.Count > 0)
        {
            db.SearchHistory.RemoveRange(overflow);
            db.SaveChanges();
        }

        tx.Commit();
    }

    public IReadOnlyList<string> GetRecent(string serverKey, int kind, int limit = MaxEntriesPerKind)
    {
        if (_dbFactory is null || string.IsNullOrWhiteSpace(serverKey) || limit <= 0)
        {
            return Array.Empty<string>();
        }

        var effectiveLimit = Math.Clamp(limit, 1, MaxEntriesPerKind);
        using var db = _dbFactory();
        db.MigrateSchema();

        return db.SearchHistory
            .Where(h => h.ServerKey == serverKey && h.Kind == kind)
            .OrderByDescending(h => h.LastUsedUtcTicks)
            .ThenByDescending(h => h.Id)
            .Take(effectiveLimit)
            .Select(h => h.Query)
            .ToList();
    }
}
