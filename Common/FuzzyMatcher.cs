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

using System.Collections.Generic;

namespace CrabCommander.Common;

/// <summary>
/// The matching behind type-to-filter: a pattern matches a text when every character of the
/// pattern shows up in the text in order, not necessarily next to each other. There is no scoring
/// and no state - a name either matches or it does not - which is all a file list needs, and what
/// keeps this separate from the ranked matcher used by the command palette.
/// </summary>
public static class FuzzyMatcher
{
    /// <summary>
    /// Matches <paramref name="pattern"/> against <paramref name="text"/>, ignoring case. Greedy
    /// left to right: the earliest character that can start the match does, which is enough to
    /// decide match or no match when nothing is scored.
    /// </summary>
    /// <param name="pattern">What was typed. Empty matches everything, and highlights nothing.</param>
    /// <param name="text">The name being filtered.</param>
    /// <param name="matchedIndices">
    /// The indices into <paramref name="text"/> the pattern matched, in order and without repeats;
    /// empty for an empty pattern. Only meaningful when this returns true.
    /// </param>
    /// <returns>True when every character of the pattern was found in order.</returns>
    public static bool TryMatch(string? pattern, string? text, out IReadOnlyList<int> matchedIndices)
    {
        matchedIndices = Array.Empty<int>();

        if (string.IsNullOrEmpty(pattern))
        {
            return true;
        }

        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var indices = new List<int>(pattern.Length);
        var next = 0;
        foreach (var wanted in pattern)
        {
            var found = -1;
            for (var i = next; i < text.Length; i++)
            {
                if (char.ToLowerInvariant(text[i]) == char.ToLowerInvariant(wanted))
                {
                    found = i;
                    break;
                }
            }

            if (found < 0)
            {
                return false;
            }

            indices.Add(found);
            next = found + 1;
        }

        matchedIndices = indices;
        return true;
    }

    /// <summary>
    /// The same match as <see cref="TryMatch"/>, as the indices it matched or null when the pattern
    /// does not match at all.
    /// </summary>
    public static IReadOnlyList<int>? Match(string? pattern, string? text) =>
        TryMatch(pattern, text, out var indices) ? indices : null;
}
