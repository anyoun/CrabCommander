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
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.Common.Settings;

/// <summary>Snapshot of one persisted tab's directory path, active flag, sort state, view mode, and pin state.</summary>
public sealed record SavedTab(
    string Path,
    bool IsActive,
    string SortColumn = "",
    bool SortDescending = false,
    PaneViewMode ViewMode = PaneViewMode.Details,
    int ThumbnailSize = PaneViewModeCodec.DefaultThumbnailSize,
    bool IsPinned = false);

/// <summary>Snapshot of both panes' open tabs, their ordering, and which pane held focus.</summary>
public sealed record SavedPaneTabs(
    IReadOnlyList<SavedTab> Left,
    IReadOnlyList<SavedTab> Right,
    bool LeftIsFocused);

/// <summary>
/// Persists open pane tabs, their ordering, active tab selection, and focused pane in the
/// settings database (schema version 4, <c>PaneTabs</c>), isolated per server scope key
/// (<see cref="ServerScopeKey"/>).
/// <para>
/// Reads and writes are best-effort: an unreachable database disables persistence and falls back
/// to the in-memory cache rather than failing application startup or browsing.
/// </para>
/// </summary>
public sealed class TabSessionStore
{
    private const string LeftSide = "left";
    private const string RightSide = "right";

    private static readonly ILogger Logger = LoggerFactory.CreateLogger();

    private readonly Func<SettingsDbContext>? _dbFactory;
    private readonly Dictionary<string, SavedPaneTabs> _cache = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private bool _persistenceDisabled;

    /// <summary>Production constructor — persists into the default settings database.</summary>
    public TabSessionStore() : this(() => new SettingsDbContext())
    {
    }

    /// <param name="dbFactory">
    /// How to reach the settings database. <c>null</c> keeps sessions in memory only, which is
    /// used by the design-time view and tests without a database.
    /// </param>
    public TabSessionStore(Func<SettingsDbContext>? dbFactory)
    {
        _dbFactory = dbFactory;
    }

    /// <summary>False when sessions live in memory only or persistence failed.</summary>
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

    /// <summary>
    /// Loads the saved tab session for <paramref name="serverKey"/>, or <c>null</c> if none has
    /// been saved for that server yet.
    /// </summary>
    public SavedPaneTabs? Load(string? serverKey)
    {
        if (string.IsNullOrWhiteSpace(serverKey))
        {
            return null;
        }

        lock (_sync)
        {
            if (_dbFactory is null || _persistenceDisabled)
            {
                return _cache.GetValueOrDefault(serverKey);
            }

            try
            {
                using var db = _dbFactory();
                db.MigrateSchema();

                var rows = db.PaneTabs
                    .AsNoTracking()
                    .Where(t => t.ServerKey == serverKey)
                    .OrderBy(t => t.SortOrder)
                    .ToList();

                if (rows.Count == 0)
                {
                    return null;
                }

                var leftRows = rows.Where(r => r.PaneSide == LeftSide).ToList();
                var rightRows = rows.Where(r => r.PaneSide == RightSide).ToList();
                if (leftRows.Count == 0 && rightRows.Count == 0)
                {
                    return null;
                }

                var leftTabs = leftRows
                    .Select(r => new SavedTab(
                        r.Path,
                        r.IsActive,
                        r.SortColumn,
                        r.SortDescending,
                        PaneViewModeCodec.Parse(r.ViewMode),
                        PaneViewModeCodec.QuantizeThumbnailSize(r.ThumbnailSize),
                        r.IsPinned))
                    .ToList();
                var rightTabs = rightRows
                    .Select(r => new SavedTab(
                        r.Path,
                        r.IsActive,
                        r.SortColumn,
                        r.SortDescending,
                        PaneViewModeCodec.Parse(r.ViewMode),
                        PaneViewModeCodec.QuantizeThumbnailSize(r.ThumbnailSize),
                        r.IsPinned))
                    .ToList();

                var leftFocused = !(rightRows.Any(r => r.IsFocusedPane) && !leftRows.Any(r => r.IsFocusedPane));
                var snapshot = new SavedPaneTabs(leftTabs, rightTabs, leftFocused);
                _cache[serverKey] = snapshot;
                return snapshot;
            }
            catch (Exception ex)
            {
                DisablePersistence("load", ex);
                return _cache.GetValueOrDefault(serverKey);
            }
        }
    }

    /// <summary>
    /// Replaces the saved tabs for <paramref name="serverKey"/> atomically inside a transaction,
    /// leaving all other servers' saved tab rows untouched.
    /// </summary>
    public void Save(string? serverKey, SavedPaneTabs snapshot)
    {
        if (string.IsNullOrWhiteSpace(serverKey))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_sync)
        {
            _cache[serverKey] = snapshot;

            if (_dbFactory is null || _persistenceDisabled)
            {
                return;
            }

            try
            {
                using var db = _dbFactory();
                db.MigrateSchema();

                using var transaction = db.Database.BeginTransaction();

                var existing = db.PaneTabs.Where(t => t.ServerKey == serverKey).ToList();
                if (existing.Count > 0)
                {
                    db.PaneTabs.RemoveRange(existing);
                }

                AddEntries(db, serverKey, LeftSide, snapshot.Left, snapshot.LeftIsFocused);
                AddEntries(db, serverKey, RightSide, snapshot.Right, !snapshot.LeftIsFocused);

                db.SaveChanges();
                transaction.Commit();
            }
            catch (Exception ex)
            {
                DisablePersistence("save", ex);
            }
        }
    }

    private static void AddEntries(
        SettingsDbContext db,
        string serverKey,
        string side,
        IReadOnlyList<SavedTab> tabs,
        bool isFocusedPane)
    {
        for (var i = 0; i < tabs.Count; i++)
        {
            var tab = tabs[i];
            if (string.IsNullOrWhiteSpace(tab.Path))
            {
                continue;
            }

            db.PaneTabs.Add(new PaneTabEntry
            {
                ServerKey = serverKey,
                PaneSide = side,
                SortOrder = i,
                Path = tab.Path,
                IsActive = tab.IsActive,
                IsFocusedPane = isFocusedPane,
                SortColumn = tab.SortColumn ?? string.Empty,
                SortDescending = tab.SortDescending,
                ViewMode = PaneViewModeCodec.ToStorageString(tab.ViewMode),
                ThumbnailSize = PaneViewModeCodec.QuantizeThumbnailSize(tab.ThumbnailSize),
                IsPinned = tab.IsPinned,
            });
        }
    }

    private void DisablePersistence(string operation, Exception ex)
    {
        _persistenceDisabled = true;
        Logger.Error($"Tab session {operation} failed, keeping tabs in memory only: {ex.Message}");
    }
}
