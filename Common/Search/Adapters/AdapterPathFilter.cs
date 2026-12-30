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
using System.IO;
using System.IO.Enumeration;
using System.Linq;

namespace CrabCommander.Common.Search.Adapters;

internal static class AdapterPathFilter
{
    public static bool TryComputeRelativePath(string fullPath, IReadOnlyList<string>? roots, out string relativePath)
    {
        relativePath = string.Empty;
        if (string.IsNullOrEmpty(fullPath) || roots is null || roots.Count == 0)
        {
            return false;
        }

        var normalizedFull = fullPath.Replace('\\', '/');
        var isWindowsPath = FileSystemPath.IsWindowsPath(fullPath);
        var comparison = isWindowsPath ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var bestLen = -1;
        var matched = false;

        foreach (var rawRoot in roots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot) || FileSystemPath.IsComputerRoot(rawRoot))
            {
                continue;
            }

            var normRoot = rawRoot.Trim().Replace('\\', '/').TrimEnd('/');
            if (normRoot.Length == 0)
            {
                normRoot = "/";
            }

            if (normRoot == "/")
            {
                if (normalizedFull.StartsWith('/') && normRoot.Length > bestLen)
                {
                    bestLen = normRoot.Length;
                    relativePath = normalizedFull.TrimStart('/');
                    matched = true;
                }

                continue;
            }

            if (string.Equals(normalizedFull, normRoot, comparison))
            {
                if (normRoot.Length > bestLen)
                {
                    bestLen = normRoot.Length;
                    relativePath = string.Empty;
                    matched = true;
                }
            }
            else if (normalizedFull.StartsWith(normRoot + "/", comparison) && normRoot.Length > bestLen)
            {
                bestLen = normRoot.Length;
                relativePath = normalizedFull[(normRoot.Length + 1)..];
                matched = true;
            }
        }

        return matched;
    }

    public static bool IsHiddenPathOrName(
        string? fullPath,
        string? name,
        uint? winAttributes = null,
        IReadOnlyList<string>? roots = null)
    {
        if (winAttributes.HasValue && ((FileAttributes)winAttributes.Value & FileAttributes.Hidden) != 0)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(name) && name.StartsWith('.'))
        {
            return true;
        }

        if (string.IsNullOrEmpty(fullPath))
        {
            return false;
        }

        var pathToCheck = TryComputeRelativePath(fullPath, roots, out var relPath)
            ? relPath
            : fullPath.Replace('\\', '/');
        if (pathToCheck.Length == 0)
        {
            return false;
        }

        foreach (var segment in pathToCheck.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.StartsWith('.') && segment is not ("." or ".."))
            {
                return true;
            }
        }

        return false;
    }

    public static string NormalizeRootPath(string root)
    {
        var trimmed = root.Trim();
        var isWindowsPath = FileSystemPath.IsWindowsPath(trimmed);
        if (OperatingSystem.IsWindows() ? !isWindowsPath && trimmed.StartsWith('/') : isWindowsPath)
        {
            return trimmed;
        }

        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    public static bool MatchesAnyGlob(string name, IReadOnlyList<string> globs, bool ignoreCase = true)
    {
        foreach (var glob in globs)
        {
            if (string.IsNullOrWhiteSpace(glob))
            {
                continue;
            }

            var effectiveIgnoreCase = ignoreCase || IsPureExtensionGlob(glob);
            if (FileSystemName.MatchesSimpleExpression(glob, name, ignoreCase: effectiveIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool MatchesAnyGlob(string name, IReadOnlyList<string> globs, CaseSensitivityMode caseSensitivity)
    {
        foreach (var glob in globs)
        {
            if (string.IsNullOrWhiteSpace(glob))
            {
                continue;
            }

            var effectiveIgnoreCase = IsPureExtensionGlob(glob) || caseSensitivity switch
            {
                CaseSensitivityMode.Sensitive => false,
                CaseSensitivityMode.Insensitive => true,
                _ => !glob.Any(char.IsUpper),
            };
            if (FileSystemName.MatchesSimpleExpression(glob, name, ignoreCase: effectiveIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPureExtensionGlob(string glob)
    {
        var trimmed = glob.Trim();
        return trimmed.Length >= 3
            && trimmed[0] == '*'
            && trimmed[1] == '.'
            && trimmed.IndexOfAny(['*', '?', '[', '/', '\\'], 2) < 0;
    }

    public static bool IsExcludedByGlobs(
        string path,
        IReadOnlyList<string> excludeGlobs,
        IReadOnlyList<string>? roots = null)
    {
        if (excludeGlobs.Count == 0 || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalizedFull = path.Replace('\\', '/');
        var hasRoot = TryComputeRelativePath(path, roots, out var relPath);
        var target = hasRoot ? relPath : normalizedFull;
        var name = Path.GetFileName(normalizedFull.TrimEnd('/'));
        var isWindowsPath = FileSystemPath.IsWindowsPath(path);
        var comparison = isWindowsPath ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        foreach (var raw in excludeGlobs)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var pattern = raw.Replace('\\', '/').Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            var isRooted = pattern.StartsWith('/');
            if (!isRooted && hasRoot && relPath.Length == 0)
            {
                continue;
            }

            if (pattern.Contains('*') || pattern.Contains('?'))
            {
                var trimmed = pattern.Trim('/');
                var matchTarget = isRooted ? normalizedFull : target;
                var hasSlash = trimmed.Contains('/');
                if (FileSystemName.MatchesSimpleExpression(trimmed, matchTarget, ignoreCase: isWindowsPath)
                    || (!hasSlash && !string.IsNullOrEmpty(name) && FileSystemName.MatchesSimpleExpression(trimmed, name, ignoreCase: isWindowsPath)))
                {
                    return true;
                }

                if (trimmed.StartsWith("**/", StringComparison.Ordinal))
                {
                    var withoutPrefix = trimmed[3..];
                    var suffixHasSlash = withoutPrefix.Contains('/');
                    if (FileSystemName.MatchesSimpleExpression(withoutPrefix, matchTarget, ignoreCase: isWindowsPath)
                        || (!suffixHasSlash && !string.IsNullOrEmpty(name) && FileSystemName.MatchesSimpleExpression(withoutPrefix, name, ignoreCase: isWindowsPath)))
                    {
                        return true;
                    }

                    var slashIdx = matchTarget.IndexOf('/');
                    while (slashIdx >= 0 && slashIdx + 1 < matchTarget.Length)
                    {
                        if (FileSystemName.MatchesSimpleExpression(withoutPrefix, matchTarget.AsSpan(slashIdx + 1), ignoreCase: isWindowsPath))
                        {
                            return true;
                        }

                        slashIdx = matchTarget.IndexOf('/', slashIdx + 1);
                    }
                }

                continue;
            }

            var clean = pattern.Trim('/');
            if (clean.Length == 0)
            {
                continue;
            }

            if (isRooted)
            {
                var rooted = "/" + clean;
                if (string.Equals(normalizedFull, rooted, comparison)
                    || normalizedFull.StartsWith(rooted + "/", comparison))
                {
                    return true;
                }
            }
            else if (hasRoot && clean.Contains('/'))
            {
                if (string.Equals(target, clean, comparison)
                    || target.StartsWith(clean + "/", comparison))
                {
                    return true;
                }
            }
            else if (string.Equals(target, clean, comparison)
                || target.StartsWith(clean + "/", comparison)
                || target.EndsWith("/" + clean, comparison)
                || target.Contains("/" + clean + "/", comparison))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasEffectiveFoldersOnly(SearchFilesQuery query) =>
        query.FoldersOnly || string.Equals(query.TypeFilter, "dirs", StringComparison.OrdinalIgnoreCase);

    public static bool HasPostFilters(SearchFilesQuery query) =>
        query.ExcludeGlobs.Count > 0
        || query.IncludeGlobs.Count > 0
        || query.ExcludeNameGlobs.Count > 0
        || HasEffectiveFoldersOnly(query)
        || !query.IncludeHidden;

    public static void EnsureRootsExist(IReadOnlyList<string> roots, Func<string, bool> directoryExists)
    {
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || FileSystemPath.IsComputerRoot(root))
            {
                continue;
            }

            if (!directoryExists(root))
            {
                throw new DirectoryNotFoundException($"Search root directory not found: '{root}'.");
            }
        }
    }
}
