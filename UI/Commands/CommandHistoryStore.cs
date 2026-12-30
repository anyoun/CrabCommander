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
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.UI.Commands;

/// <summary>How often, how recently and with which filter text a command was last run.</summary>
public sealed record CommandUsage(string CommandId, int UseCount, DateTimeOffset LastUsedUtc, string LastQueryPhrase)
{
    /// <summary>A command that has never been run.</summary>
    public static CommandUsage Never(string commandId) => new(commandId, 0, DateTimeOffset.MinValue, string.Empty);
}

/// <summary>
/// The palette's usage history, kept in the settings database (schema version 3,
/// <c>CommandHistory</c>). Every entry records the command id, the run count, the last run time
/// and the filter text that was active at the time — the phrase is stored for a later ranking
/// algorithm and is not scored in this version.
/// <para>
/// Reads and writes are best-effort: a database that cannot be opened must not take the palette
/// (or the app) down, so failures are logged and the palette falls back to the in-memory view it
/// already has.
/// </para>
/// </summary>
public sealed class CommandHistoryStore
{
    private static readonly ILogger Logger = LoggerFactory.CreateLogger();

    private readonly Func<SettingsDbContext>? _dbFactory;

    private readonly Dictionary<string, CommandUsage> _usage = new(StringComparer.Ordinal);

    private bool _loaded;

    private bool _persistenceDisabled;

    /// <summary>Production constructor — persists into the default settings database.</summary>
    public CommandHistoryStore() : this(() => new SettingsDbContext())
    {
    }

    /// <param name="dbFactory">
    /// How to reach the settings database. <c>null</c> keeps the history in memory only, which is
    /// what the design-time view and the tests without a database use.
    /// </param>
    public CommandHistoryStore(Func<SettingsDbContext>? dbFactory)
    {
        _dbFactory = dbFactory;
    }

    /// <summary>False when the history lives only in memory (no database is configured).</summary>
    public bool IsPersistent => _dbFactory is not null && !_persistenceDisabled;

    /// <summary>A snapshot of every command with history, keyed by command id.</summary>
    public IReadOnlyDictionary<string, CommandUsage> Usage => _usage;

    /// <summary>
    /// Reads the stored history once. Safe to call before every use; a failure is logged and the
    /// in-memory history is left as it is.
    /// </summary>
    public void Load()
    {
        if (_loaded || _dbFactory is null || _persistenceDisabled)
        {
            _loaded = true;
            return;
        }

        try
        {
            using var db = _dbFactory();
            db.MigrateSchema();

            _usage.Clear();
            foreach (var row in db.CommandHistory.AsNoTracking().ToList())
            {
                _usage[row.CommandId] = ToUsage(row);
            }

            _loaded = true;
            Logger.Info($"Command history loaded ({_usage.Count} command(s)).");
        }
        catch (Exception ex)
        {
            // Keep the in-memory view: the palette still works, it just starts empty next time.
            _loaded = true;
            DisablePersistence("load", ex);
        }
    }

    /// <summary>
    /// Records that a command was run from the palette: count + 1, now, and the filter text that
    /// was active. Persisted when a database is configured.
    /// </summary>
    public void Record(string commandId, string queryPhrase)
    {
        if (string.IsNullOrWhiteSpace(commandId))
        {
            throw new ArgumentException("A history entry needs a command id.", nameof(commandId));
        }

        Load();

        var previous = _usage.TryGetValue(commandId, out var existing)
            ? existing
            : CommandUsage.Never(commandId);

        var updated = new CommandUsage(
            commandId,
            previous.UseCount + 1,
            DateTimeOffset.UtcNow,
            queryPhrase ?? string.Empty);

        _usage[commandId] = updated;
        Save(updated);
    }

    /// <summary>The recorded history for a command, or null when it has none.</summary>
    public CommandUsage? Find(string commandId) => _usage.GetValueOrDefault(commandId);

    /// <summary>How many times a command was run from the palette; 0 when it never was.</summary>
    public int UseCount(string commandId) => Find(commandId)?.UseCount ?? 0;

    /// <summary>When a command was last run, or null when it never was.</summary>
    public DateTimeOffset? LastUsed(string commandId)
    {
        var usage = Find(commandId);
        return usage is null || usage.UseCount == 0 ? null : usage.LastUsedUtc;
    }

    /// <summary>The filter text that was active when the command was last run.</summary>
    public string LastQueryPhrase(string commandId) => Find(commandId)?.LastQueryPhrase ?? string.Empty;

    private void Save(CommandUsage usage)
    {
        if (_dbFactory is null || _persistenceDisabled)
        {
            return;
        }

        try
        {
            using var db = _dbFactory();
            db.MigrateSchema();

            var row = db.CommandHistory.Find(usage.CommandId);
            if (row is null)
            {
                db.CommandHistory.Add(new CommandHistoryEntry
                {
                    CommandId = usage.CommandId,
                    UseCount = usage.UseCount,
                    LastUsedUtc = Format(usage.LastUsedUtc),
                    LastQueryPhrase = usage.LastQueryPhrase,
                });
            }
            else
            {
                row.UseCount = usage.UseCount;
                row.LastUsedUtc = Format(usage.LastUsedUtc);
                row.LastQueryPhrase = usage.LastQueryPhrase;
            }

            db.SaveChanges();
        }
        catch (Exception ex)
        {
            DisablePersistence("save", ex);
        }
    }

    private void DisablePersistence(string operation, Exception ex)
    {
        _persistenceDisabled = true;
        Logger.Error($"Command history {operation} failed, keeping the history in memory only: {ex.Message}");
    }

    private static CommandUsage ToUsage(CommandHistoryEntry row) => new(
        row.CommandId,
        row.UseCount,
        Parse(row.LastUsedUtc),
        row.LastQueryPhrase);

    private static string Format(DateTimeOffset value) =>
        value == DateTimeOffset.MinValue ? string.Empty : value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;
}
