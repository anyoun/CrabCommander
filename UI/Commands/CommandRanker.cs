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
using FuzzySharp;

namespace CrabCommander.UI.Commands;

/// <summary>One palette row: the command, its match score, and whether it can run.</summary>
public sealed record RankedCommand(CommandDescriptor Command, int Score)
{
    /// <summary>False for the registered placeholders: listed, greyed out, not runnable.</summary>
    public bool IsEnabled => Command.IsEnabled;

    /// <summary>
    /// How opaque the row is painted: a command that cannot run is dimmed so it reads as
    /// "listed but not available yet" without being hidden.
    /// </summary>
    public double Opacity => IsEnabled ? 1.0 : 0.45;
}

/// <summary>
/// Ranks commands for the palette with FuzzySharp. The whole ranking is a pure function of the
/// query, the registry and the recorded history, so it is testable without a display.
/// </summary>
public static class CommandRanker
{
    /// <summary>
    /// Scores below this are treated as "no match" and left out of the list. FuzzySharp's
    /// partial ratio is generous with short queries, so the cutoff keeps unrelated commands out
    /// of the palette without an exact-match requirement.
    /// </summary>
    public const int MinimumScore = 50;

    /// <summary>Added when the title starts with the query: an exact prefix always wins.</summary>
    private const int PrefixBonus = 1000;

    /// <summary>Added when any word of the title starts with the query.</summary>
    private const int WordPrefixBonus = 500;

    /// <summary>
    /// Orders the registry for a query. An empty query lists everything — most recently used
    /// first, then the rest in registry order. A non-empty query lists the matches best score
    /// first, with recency and then frequency breaking ties.
    /// </summary>
    public static IReadOnlyList<RankedCommand> Rank(
        string? query,
        IReadOnlyList<CommandDescriptor> commands,
        IReadOnlyDictionary<string, CommandUsage>? history = null)
    {
        ArgumentNullException.ThrowIfNull(commands);

        var phrase = (query ?? string.Empty).Trim();
        var results = new List<RankedCommand>(commands.Count);

        for (var index = 0; index < commands.Count; index++)
        {
            var command = commands[index];
            var score = phrase.Length == 0 ? 0 : Score(phrase, command.Title);
            if (phrase.Length != 0 && score < MinimumScore)
            {
                continue;
            }

            results.Add(new RankedCommand(command, score));
        }

        return results
            .Select((ranked, index) => (ranked, index))
            .OrderByDescending(x => x.ranked.Score)
            .ThenByDescending(x => LastUsed(history, x.ranked.Command.Id))
            .ThenByDescending(x => UseCount(history, x.ranked.Command.Id))
            .ThenBy(x => x.index)
            .Select(x => x.ranked)
            .ToList();
    }

    /// <summary>
    /// FuzzySharp's partial ratio plus a bonus for a title or word that starts with the query, so
    /// a prefix ("set" → "Settings") outranks a better-looking scattered match.
    /// </summary>
    public static int Score(string query, string title)
    {
        var phrase = query.Trim().ToLowerInvariant();
        var candidate = title.ToLowerInvariant();

        if (phrase.Length == 0)
        {
            return 0;
        }

        var score = Fuzz.PartialRatio(phrase, candidate);

        if (candidate.StartsWith(phrase, StringComparison.Ordinal))
        {
            score += PrefixBonus;
        }
        else if (candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                     .Any(word => word.StartsWith(phrase, StringComparison.Ordinal)))
        {
            score += WordPrefixBonus;
        }

        return score;
    }

    private static DateTimeOffset LastUsed(IReadOnlyDictionary<string, CommandUsage>? history, string commandId) =>
        history is not null && history.TryGetValue(commandId, out var usage) ? usage.LastUsedUtc : DateTimeOffset.MinValue;

    private static int UseCount(IReadOnlyDictionary<string, CommandUsage>? history, string commandId) =>
        history is not null && history.TryGetValue(commandId, out var usage) ? usage.UseCount : 0;
}
