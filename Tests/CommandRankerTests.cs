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
using CrabCommander.UI.Commands;

namespace CrabCommander.Tests;

/// <summary>
/// Ranking is a pure function of the query, the registry and the history, so it is exercised here
/// without a display: an empty query lists everything in history-then-registry order, a query
/// ranks by match with prefixes winning, and unrelated queries drop out of the list.
/// </summary>
public class CommandRankerTests
{
    private static IReadOnlyList<CommandDescriptor> Sample() =>
    [
        new("copy.files", "Copy files", "File", "F5", () => { }),
        new("palette.show", "Show command palette", "Application", "Ctrl+Shift+P", () => { }),
        new("settings.open", "Open settings", "Application", "F9", () => { }),
        new("files.delete", "Delete", "File", "F8", () => { }, () => false),
    ];

    private static IReadOnlyList<string> Ids(IReadOnlyList<RankedCommand> ranked) =>
        ranked.Select(item => item.Command.Id).ToList();

    [Fact]
    public void AnEmptyQuery_ListsEveryCommandInRegistryOrder()
    {
        var ranked = CommandRanker.Rank(string.Empty, Sample());

        Assert.Equal(new[] { "copy.files", "palette.show", "settings.open", "files.delete" }, Ids(ranked));
        Assert.All(ranked, item => Assert.Equal(0, item.Score));
    }

    [Fact]
    public void AnEmptyQuery_PutsTheMostRecentlyUsedCommandsFirst()
    {
        var history = new Dictionary<string, CommandUsage>
        {
            ["settings.open"] = new("settings.open", 1, new DateTimeOffset(2026, 10, 24, 1, 0, 0, TimeSpan.Zero), "set"),
            ["copy.files"] = new("copy.files", 9, new DateTimeOffset(2026, 10, 24, 0, 0, 0, TimeSpan.Zero), ""),
        };

        var ranked = CommandRanker.Rank(null, Sample(), history);

        // Recency beats frequency, and everything without history keeps registry order.
        Assert.Equal(new[] { "settings.open", "copy.files", "palette.show", "files.delete" }, Ids(ranked));
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("SETTINGS")]
    [InlineData("Settings")]
    public void AQuery_IsCaseInsensitiveAndPutsTheMatchingCommandFirst(string query)
    {
        var ranked = CommandRanker.Rank(query, Sample());

        Assert.Equal("settings.open", ranked[0].Command.Id);
    }

    [Fact]
    public void APrefixMatch_OutranksAMatchThatOnlyAppearsInsideTheTitle()
    {
        var ranked = CommandRanker.Rank("copy", Sample());

        Assert.Equal("copy.files", ranked[0].Command.Id);
    }

    [Fact]
    public void AnUnrelatedQuery_LeavesTheListEmpty()
    {
        var ranked = CommandRanker.Rank("zzzzzzzz", Sample());

        Assert.Empty(ranked);
    }

    [Fact]
    public void ADisabledCommand_IsRankedButReportedAsNotRunnable()
    {
        var ranked = CommandRanker.Rank("delete", Sample());

        var entry = Assert.Single(ranked, item => item.Command.Id == "files.delete");
        Assert.False(entry.IsEnabled);
        Assert.True(entry.Opacity < 1.0);
    }

    [Fact]
    public void Ranking_LeavesTheRegistryAloneAndRepeatsItself()
    {
        var commands = Sample();

        var first = CommandRanker.Rank("copy", commands);
        var second = CommandRanker.Rank("copy", commands);

        Assert.Equal(Ids(first), Ids(second));
        Assert.Equal(new[] { "copy.files", "palette.show", "settings.open", "files.delete" }, commands.Select(c => c.Id));
    }
}
