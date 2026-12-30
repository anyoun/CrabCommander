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
/// Partition scope for <see cref="JumpFrecencyStore"/>.
/// <see cref="All"/> and <see cref="FoldersOnly"/> share the global scope (<c>ScopeRoot = ""</c>),
/// while <see cref="ThisFolder"/> partitions frecency per active directory.
/// </summary>
public enum JumpScopeMode
{
    All = 0,
    FoldersOnly = 1,
    ThisFolder = 2,
}

public sealed record JumpFrecencyRecord(
    string ServerKey,
    JumpScopeMode ScopeMode,
    string ScopeRoot,
    string TargetPath,
    int VisitCount,
    long LastVisitedUtcTicks,
    double Score,
    bool IsDirectory = false);

/// <summary>
/// Persisted scope-aware frecency store backed by the SQLite <c>JumpFrecency</c> table (schema v18/v19).
/// </summary>
public sealed class JumpFrecencyStore
{
    public const double HalfLifeDays = 14.0;
    private static readonly double DecayLambda = Math.Log(2.0) / HalfLifeDays;

    private readonly Func<SettingsDbContext>? _dbFactory;
    private readonly Func<DateTime> _utcNow;

    public JumpFrecencyStore(Func<SettingsDbContext>? dbFactory, Func<DateTime>? utcNow = null)
    {
        _dbFactory = dbFactory;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static string NormalizeScopeRoot(JumpScopeMode scopeMode, string? activeDirectory)
    {
        if (scopeMode != JumpScopeMode.ThisFolder || string.IsNullOrWhiteSpace(activeDirectory))
        {
            return string.Empty;
        }

        return NormalizePath(activeDirectory);
    }

    public static double ComputeScore(int visitCount, long lastVisitedUtcTicks, DateTime utcNow)
    {
        if (visitCount <= 0)
        {
            return 0.0;
        }

        var lastUtc = lastVisitedUtcTicks > 0 && lastVisitedUtcTicks <= DateTime.MaxValue.Ticks
            ? new DateTime(lastVisitedUtcTicks, DateTimeKind.Utc)
            : utcNow;

        var ageDays = Math.Max(0.0, (utcNow - lastUtc).TotalDays);
        var decay = Math.Exp(-DecayLambda * ageDays);
        return visitCount * decay;
    }

    public void RecordVisit(string serverKey, JumpScopeMode scopeMode, string? scopeRoot, string targetPath, bool isDirectory = false)
    {
        if (_dbFactory is null || string.IsNullOrWhiteSpace(serverKey) || string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        var normalizedRoot = NormalizeScopeRoot(scopeMode, scopeRoot);
        var normalizedTarget = NormalizePath(targetPath);
        var modeInt = (int)scopeMode;
        var nowTicks = _utcNow().Ticks;

        using var db = _dbFactory();
        db.MigrateSchema();

        var existing = db.JumpFrecency.Find(serverKey, modeInt, normalizedRoot, normalizedTarget);
        if (existing is null)
        {
            db.JumpFrecency.Add(new JumpFrecencyEntry
            {
                ServerKey = serverKey,
                ScopeMode = modeInt,
                ScopeRoot = normalizedRoot,
                TargetPath = normalizedTarget,
                VisitCount = 1,
                LastVisitedUtcTicks = nowTicks,
                IsDirectory = isDirectory,
            });
        }
        else
        {
            existing.VisitCount = Math.Min(int.MaxValue - 1, existing.VisitCount + 1);
            existing.LastVisitedUtcTicks = nowTicks;
            existing.IsDirectory = isDirectory;
        }

        db.SaveChanges();
    }

    public void RemoveTarget(string serverKey, string targetPath)
    {
        if (_dbFactory is null || string.IsNullOrWhiteSpace(serverKey) || string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        var normalizedTarget = NormalizePath(targetPath);
        using var db = _dbFactory();
        db.MigrateSchema();

        var matches = db.JumpFrecency
            .Where(e => e.ServerKey == serverKey && e.TargetPath == normalizedTarget)
            .ToList();
        if (matches.Count == 0)
        {
            return;
        }

        db.JumpFrecency.RemoveRange(matches);
        db.SaveChanges();
    }

    public IReadOnlyList<JumpFrecencyRecord> GetEntries(
        string serverKey,
        JumpScopeMode scopeMode,
        string? scopeRoot,
        int limit = 200)
    {
        if (_dbFactory is null || string.IsNullOrWhiteSpace(serverKey) || limit <= 0)
        {
            return Array.Empty<JumpFrecencyRecord>();
        }

        var normalizedRoot = NormalizeScopeRoot(scopeMode, scopeRoot);
        var modeInt = (int)scopeMode;
        var now = _utcNow();

        using var db = _dbFactory();
        db.MigrateSchema();

        var rows = db.JumpFrecency
            .Where(e => e.ServerKey == serverKey && e.ScopeMode == modeInt && e.ScopeRoot == normalizedRoot)
            .ToList();

        return rows
            .Select(r => new JumpFrecencyRecord(
                r.ServerKey,
                (JumpScopeMode)r.ScopeMode,
                r.ScopeRoot,
                r.TargetPath,
                r.VisitCount,
                r.LastVisitedUtcTicks,
                ComputeScore(r.VisitCount, r.LastVisitedUtcTicks, now),
                r.IsDirectory))
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.LastVisitedUtcTicks)
            .Take(limit)
            .ToList();
    }

    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length > 1 && (trimmed.EndsWith('/') || trimmed.EndsWith('\\')))
        {
            if (!(trimmed.Length == 3 && trimmed[1] == ':' && trimmed[2] == '\\'))
            {
                trimmed = trimmed.TrimEnd('/', '\\');
            }
        }

        return trimmed;
    }
}
