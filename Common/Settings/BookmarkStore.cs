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
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.Common.Settings;

/// <summary>Snapshot of one persisted folder or saved-search bookmark.</summary>
public sealed record SavedBookmark(
    string Name,
    string Path,
    BookmarkKind Kind = BookmarkKind.Directory,
    string? SerializedSearchJson = null);

/// <summary>JSON DTO stored in <see cref="BookmarkEntry.SerializedSearchJson"/> for saved searches.</summary>
public sealed record SavedSearchPayload(
    string RootPath,
    string RawQuery,
    bool IsContentMode,
    bool IsGrouped = true);

/// <summary>
/// Persists user folder and saved-search bookmarks in the settings database (<c>Bookmarks</c>,
/// schema version 6; extended in schema version 18), isolated per server scope key
/// (<see cref="ServerScopeKey"/>). Falls back to an in-memory cache when constructed without a
/// database or if persistence fails.
/// </summary>
public sealed class BookmarkStore
{
    private static readonly ILogger Logger = LoggerFactory.CreateLogger();
    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly Func<SettingsDbContext>? _dbFactory;
    private readonly Dictionary<string, IReadOnlyList<SavedBookmark>> _cache = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private bool _persistenceDisabled;

    /// <summary>Production constructor — persists into the default settings database.</summary>
    public BookmarkStore() : this(() => new SettingsDbContext())
    {
    }

    public BookmarkStore(Func<SettingsDbContext>? dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public static string SerializeSearchPayload(SavedSearchPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, PayloadJsonOptions);
    }

    public static bool TryDeserializeSearchPayload(string? json, out SavedSearchPayload? payload)
    {
        payload = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<SavedSearchPayload>(json, PayloadJsonOptions);
            if (parsed is null)
            {
                return false;
            }

            payload = parsed with
            {
                RootPath = parsed.RootPath ?? string.Empty,
                RawQuery = parsed.RawQuery ?? string.Empty,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static SavedSearchPayload? DeserializeSearchPayload(string? json) =>
        TryDeserializeSearchPayload(json, out var payload) ? payload : null;

    public bool IsPersistent
    {
        get
        {
            lock (_sync)
            {
                return _dbFactory is not null && !_persistenceDisabled;
            }
        }
    }

    public IReadOnlyList<SavedBookmark> Load(string? serverKey)
    {
        if (string.IsNullOrWhiteSpace(serverKey))
        {
            return [];
        }

        lock (_sync)
        {
            if (_dbFactory is null || _persistenceDisabled)
            {
                return _cache.TryGetValue(serverKey, out var cached) ? cached : [];
            }

            try
            {
                using var db = _dbFactory();
                db.MigrateSchema();

                var list = db.Bookmarks
                    .AsNoTracking()
                    .Where(b => b.ServerKey == serverKey)
                    .OrderBy(b => b.SortOrder)
                    .ThenBy(b => b.Id)
                    .Select(b => new SavedBookmark(b.Name, b.Path, b.BookmarkKind, b.SerializedSearchJson))
                    .ToList();

                _cache[serverKey] = list;
                return list;
            }
            catch (Exception ex)
            {
                DisablePersistence("load", ex);
                return _cache.TryGetValue(serverKey, out var cached) ? cached : [];
            }
        }
    }

    public void Save(string? serverKey, IReadOnlyList<SavedBookmark> bookmarks)
    {
        if (string.IsNullOrWhiteSpace(serverKey))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(bookmarks);

        var cleaned = bookmarks
            .Where(b => !string.IsNullOrWhiteSpace(b.Path))
            .Select(b => new SavedBookmark(
                DefaultDisplayName(b.Name, b.Path),
                b.Path,
                b.Kind,
                b.Kind == BookmarkKind.SavedSearch ? b.SerializedSearchJson : null))
            .ToList();

        lock (_sync)
        {
            _cache[serverKey] = cleaned;

            if (_dbFactory is null || _persistenceDisabled)
            {
                return;
            }

            try
            {
                using var db = _dbFactory();
                db.MigrateSchema();

                using var transaction = db.Database.BeginTransaction();

                var existing = db.Bookmarks.Where(b => b.ServerKey == serverKey).ToList();
                if (existing.Count > 0)
                {
                    db.Bookmarks.RemoveRange(existing);
                }

                for (var i = 0; i < cleaned.Count; i++)
                {
                    var item = cleaned[i];
                    db.Bookmarks.Add(new BookmarkEntry
                    {
                        ServerKey = serverKey,
                        Name = item.Name,
                        Path = item.Path,
                        SortOrder = i,
                        BookmarkKind = item.Kind,
                        SerializedSearchJson = item.SerializedSearchJson,
                    });
                }

                db.SaveChanges();
                transaction.Commit();
            }
            catch (Exception ex)
            {
                DisablePersistence("save", ex);
            }
        }
    }

    private static string DefaultDisplayName(string? name, string path)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name.Trim();
        }

        if (FileSystemPath.IsComputerRoot(path))
        {
            return FileSystemPath.ComputerRootDisplayName;
        }

        var fileName = FileSystemPath.GetFileName(path);
        return string.IsNullOrEmpty(fileName) ? path : fileName;
    }

    private void DisablePersistence(string action, Exception ex)
    {
        _persistenceDisabled = true;
        Logger.Warn($"Bookmarks {action} failed; falling back to memory only for this session: {ex.Message}");
    }
}
