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
/// Persists per-remote-server settings (such as <c>AllowUnsandboxedThumbnails</c>) in <c>settings.db</c>,
/// isolated from client-local settings. Reads are fail-closed (<c>false</c>) on errors or non-remote keys.
/// </summary>
public sealed class ServerPreferencesStore
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();

    private readonly Func<SettingsDbContext>? _dbFactory;
    private readonly Dictionary<string, ServerPreferenceEntry> _memory = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public ServerPreferencesStore(Func<SettingsDbContext>? dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public static string? TryNormalizeRemoteServerKey(string? serverKey)
    {
        if (string.IsNullOrWhiteSpace(serverKey))
        {
            return null;
        }

        var trimmed = serverKey.Trim();
        if (!trimmed.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var authority = trimmed[6..];
        if (string.IsNullOrWhiteSpace(authority))
        {
            return null;
        }

        var atIndex = authority.LastIndexOf('@');
        if (atIndex >= 0)
        {
            var user = authority[..atIndex].Trim();
            var hostPort = authority[(atIndex + 1)..].Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(hostPort))
            {
                return null;
            }

            return string.IsNullOrEmpty(user)
                ? $"ssh://{hostPort}"
                : $"ssh://{user}@{hostPort}";
        }

        var normalizedHostPort = authority.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(normalizedHostPort)
            ? null
            : $"ssh://{normalizedHostPort}";
    }

    public static bool IsRemoteServerKey(string? serverKey) =>
        TryNormalizeRemoteServerKey(serverKey) is not null;

    public bool GetAllowUnsandboxedThumbnails(string? serverKey)
    {
        var normalizedKey = TryNormalizeRemoteServerKey(serverKey);
        if (normalizedKey is null)
        {
            return false;
        }
        if (_dbFactory is null)
        {
            lock (_gate)
            {
                return _memory.TryGetValue(normalizedKey, out var entry) && entry.AllowUnsandboxedThumbnails;
            }
        }

        try
        {
            using var db = _dbFactory();
            db.MigrateSchema();
            var entry = db.ServerPreferences.Find(normalizedKey);
            return entry?.AllowUnsandboxedThumbnails == true;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to read server sandbox preference for '{normalizedKey}'; failing closed: {ex.Message}");
            return false;
        }
    }

    public void SetAllowUnsandboxedThumbnails(string serverKey, bool allow)
    {
        var normalizedKey = TryNormalizeRemoteServerKey(serverKey)
            ?? throw new ArgumentException($"Per-server sandbox preferences apply only to remote ssh:// keys (got '{serverKey}').", nameof(serverKey));

        var now = DateTime.UtcNow;
        if (_dbFactory is null)
        {
            lock (_gate)
            {
                _memory[normalizedKey] = new ServerPreferenceEntry
                {
                    ServerKey = normalizedKey,
                    AllowUnsandboxedThumbnails = allow,
                    UpdatedUtc = now,
                };
            }
            return;
        }

        using var db = _dbFactory();
        db.MigrateSchema();
        var existing = db.ServerPreferences.Find(normalizedKey);
        if (existing is null)
        {
            db.ServerPreferences.Add(new ServerPreferenceEntry
            {
                ServerKey = normalizedKey,
                AllowUnsandboxedThumbnails = allow,
                UpdatedUtc = now,
            });
        }
        else
        {
            existing.AllowUnsandboxedThumbnails = allow;
            existing.UpdatedUtc = now;
        }

        db.SaveChanges();
    }

    public IReadOnlyList<ServerPreferenceEntry> GetAllUnsandboxedServers()
    {
        if (_dbFactory is null)
        {
            lock (_gate)
            {
                return _memory.Values
                    .Where(e => e.AllowUnsandboxedThumbnails)
                    .OrderBy(e => e.ServerKey, StringComparer.Ordinal)
                    .ToList();
            }
        }

        try
        {
            using var db = _dbFactory();
            db.MigrateSchema();
            return db.ServerPreferences
                .Where(e => e.AllowUnsandboxedThumbnails)
                .OrderBy(e => e.ServerKey)
                .ToList();
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to enumerate unsandboxed servers: {ex.Message}");
            return Array.Empty<ServerPreferenceEntry>();
        }
    }

    public bool RevokeUnsandboxedThumbnails(string serverKey)
    {
        var normalizedKey = TryNormalizeRemoteServerKey(serverKey);
        if (normalizedKey is null)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        if (_dbFactory is null)
        {
            lock (_gate)
            {
                if (_memory.TryGetValue(normalizedKey, out var entry) && entry.AllowUnsandboxedThumbnails)
                {
                    entry.AllowUnsandboxedThumbnails = false;
                    entry.UpdatedUtc = now;
                    return true;
                }
                return false;
            }
        }

        using var db = _dbFactory();
        db.MigrateSchema();
        var existing = db.ServerPreferences.Find(normalizedKey);
        if (existing is null || !existing.AllowUnsandboxedThumbnails)
        {
            return false;
        }

        existing.AllowUnsandboxedThumbnails = false;
        existing.UpdatedUtc = now;
        db.SaveChanges();
        return true;
    }
}
