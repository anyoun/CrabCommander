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

namespace CrabCommander.Common.Search.Internal;

/// <summary>
/// Scores file search hits using exact/prefix/substring bonuses, <see cref="FuzzyMatcher"/>
/// match indices, and proximity to <see cref="SearchFilesQuery.ActiveDirectoryHint"/>.
/// </summary>
public static class SearchRanker
{
    public static (int RankScore, IReadOnlyList<int> MatchedIndices) Score(
        string fullPath,
        string fileName,
        bool isDirectory,
        string? query,
        IReadOnlyList<IReadOnlyList<string>>? nameTermGroups,
        string? activeDirectoryHint)
    {
        var score = 0;
        IReadOnlyList<int> matchedIndices = Array.Empty<int>();

        var primaryTerm = SelectPrimaryTerm(query, nameTermGroups);
        if (!string.IsNullOrEmpty(primaryTerm) && !string.IsNullOrEmpty(fileName))
        {
            if (primaryTerm.Contains('*') || primaryTerm.Contains('?'))
            {
                score += 300;
                var literalStem = ExtractLongestLiteralSegment(primaryTerm);
                if (literalStem.Length > 0)
                {
                    var idx = fileName.IndexOf(literalStem, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        matchedIndices = BuildContiguousIndices(idx, literalStem.Length);
                        if (idx == 0)
                        {
                            score += 150;
                        }
                    }
                }
            }
            else if (string.Equals(fileName, primaryTerm, StringComparison.Ordinal))
            {
                score += 1100;
                matchedIndices = BuildContiguousIndices(0, fileName.Length);
            }
            else if (string.Equals(fileName, primaryTerm, StringComparison.OrdinalIgnoreCase))
            {
                score += 1000;
                matchedIndices = BuildContiguousIndices(0, fileName.Length);
            }
            else if (fileName.StartsWith(primaryTerm, StringComparison.OrdinalIgnoreCase))
            {
                score += 650;
                matchedIndices = BuildContiguousIndices(0, primaryTerm.Length);
            }
            else
            {
                var subIdx = fileName.IndexOf(primaryTerm, StringComparison.OrdinalIgnoreCase);
                if (subIdx >= 0)
                {
                    score += Math.Max(250, 400 - subIdx * 3);
                    matchedIndices = BuildContiguousIndices(subIdx, primaryTerm.Length);
                }
                else if (FuzzyMatcher.TryMatch(primaryTerm, fileName, out var fuzzy))
                {
                    var spread = fuzzy.Count > 1 ? fuzzy[^1] - fuzzy[0] : 0;
                    score += Math.Max(50, 220 - spread * 2 - (fuzzy.Count > 0 ? fuzzy[0] : 0));
                    matchedIndices = fuzzy;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(activeDirectoryHint) && !string.IsNullOrWhiteSpace(fullPath))
        {
            var parent = FileSystemPath.GetParentDirectory(fullPath);
            if (!string.IsNullOrEmpty(parent) && TransferPaths.IsSamePath(parent, activeDirectoryHint))
            {
                score += 250;
            }
            else if (FileSystemPath.IsSameOrDescendantPath(fullPath, activeDirectoryHint))
            {
                var relativeDepth = CountRelativeDepth(fullPath, activeDirectoryHint);
                score += Math.Max(20, 200 - relativeDepth * 20);
            }
        }

        // Mild tie-breaker favoring shorter basenames and directories slightly less noisy
        if (!string.IsNullOrEmpty(fileName))
        {
            score -= Math.Min(fileName.Length, 80);
        }

        if (isDirectory)
        {
            score += 5;
        }

        return (score, matchedIndices);
    }

    private static string? SelectPrimaryTerm(
        string? query,
        IReadOnlyList<IReadOnlyList<string>>? nameTermGroups)
    {
        if (!string.IsNullOrWhiteSpace(query))
        {
            return query;
        }

        if (nameTermGroups is null)
        {
            return null;
        }

        string? fallback = null;
        foreach (var group in nameTermGroups)
        {
            foreach (var term in group)
            {
                if (string.IsNullOrWhiteSpace(term))
                {
                    continue;
                }

                fallback ??= term;
                if (!term.Contains('*') && !term.Contains('?'))
                {
                    return term;
                }
            }
        }

        return fallback;
    }

    private static string ExtractLongestLiteralSegment(string glob)
    {
        var bestStart = 0;
        var bestLen = 0;
        var curStart = 0;

        for (var i = 0; i <= glob.Length; i++)
        {
            var isWild = i == glob.Length || glob[i] == '*' || glob[i] == '?';
            if (isWild)
            {
                var len = i - curStart;
                if (len > bestLen)
                {
                    bestLen = len;
                    bestStart = curStart;
                }

                curStart = i + 1;
            }
        }

        return bestLen > 0 ? glob.Substring(bestStart, bestLen) : string.Empty;
    }

    private static int[] BuildContiguousIndices(int start, int length)
    {
        var indices = new int[length];
        for (var i = 0; i < length; i++)
        {
            indices[i] = start + i;
        }

        return indices;
    }

    private static int CountRelativeDepth(string fullPath, string ancestor)
    {
        var trimAncestor = ancestor.TrimEnd('/', '\\');
        if (fullPath.Length <= trimAncestor.Length)
        {
            return 0;
        }

        var depth = 0;
        for (var i = trimAncestor.Length + 1; i < fullPath.Length; i++)
        {
            if (fullPath[i] is '/' or '\\')
            {
                depth++;
            }
        }

        return depth;
    }
}
