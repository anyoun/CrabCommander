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

namespace CrabCommander.Common.Search;

/// <summary>
/// Hard-ignore filter applied by Jump to Anywhere (<c>Ctrl/Cmd+P</c>) to exclude noisy
/// VCS, build, cache, and OS system directories.
/// </summary>
public sealed class JumpNoiseFilter
{
    public const string DefaultRawList = @".git;node_modules;bin;obj;.vs;.cache;__pycache__;/usr/lib;/System;Windows\WinSxS";

    private readonly string[] _segmentNames;
    private readonly string[] _pathPrefixes;

    public JumpNoiseFilter(string? semicolonDelimitedDirs)
    {
        var names = new List<string>();
        var prefixes = new List<string>();
        var effective = semicolonDelimitedDirs ?? DefaultRawList;

        foreach (var raw in effective.Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = raw.Replace('\\', '/').TrimEnd('/');
            if (normalized.Length == 0)
            {
                continue;
            }

            if (normalized.Contains('/'))
            {
                prefixes.Add(normalized);
            }
            else
            {
                names.Add(normalized);
            }
        }

        _segmentNames = names.ToArray();
        _pathPrefixes = prefixes.ToArray();
    }

    public static JumpNoiseFilter Default { get; } = new(DefaultRawList);

    public IReadOnlyList<string> SegmentNames => _segmentNames;

    public IReadOnlyList<string> PathPrefixes => _pathPrefixes;

    public IReadOnlyList<string> ToExcludeGlobs()
    {
        var list = new List<string>(_segmentNames.Length + _pathPrefixes.Length);
        list.AddRange(_segmentNames);
        list.AddRange(_pathPrefixes);
        return list;
    }

    public bool IsIgnored(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        var normalized = fullPath.Replace('\\', '/');
        var isWindowsPath = FileSystemPath.IsWindowsPath(fullPath);
        var comparison = isWindowsPath ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        foreach (var prefix in _pathPrefixes)
        {
            var prefixComparison = isWindowsPath || !prefix.StartsWith('/')
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (normalized.StartsWith(prefix, prefixComparison)
                && (normalized.Length == prefix.Length || normalized[prefix.Length] == '/'))
            {
                return true;
            }

            // Also match relative system prefixes like "Windows/WinSxS" inside "C:/Windows/WinSxS/..."
            if (!prefix.StartsWith('/'))
            {
                var token = "/" + prefix;
                var idx = normalized.IndexOf(token, prefixComparison);
                if (idx >= 0)
                {
                    var end = idx + token.Length;
                    if (end == normalized.Length || normalized[end] == '/')
                    {
                        return true;
                    }
                }
            }
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            foreach (var ignored in _segmentNames)
            {
                if (string.Equals(segment, ignored, comparison))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
