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

using CrabCommander.Common;

namespace CrabCommander.Tests;

/// <summary>
/// The subsequence match behind type-to-filter: a pattern matches a name when its
/// characters appear in order, and the indices it matched are what the list highlights.
/// </summary>
public class FuzzyMatcherTests
{
    [Fact]
    public void EmptyPattern_MatchesEverythingAndHighlightsNothing()
    {
        Assert.True(FuzzyMatcher.TryMatch(string.Empty, "alpha.txt", out var indices));
        Assert.Empty(indices);

        Assert.True(FuzzyMatcher.TryMatch(null, "alpha.txt", out var nullIndices));
        Assert.Empty(nullIndices);
    }

    [Fact]
    public void EveryCharacterOfThePatternHasToBeFound()
    {
        Assert.False(FuzzyMatcher.TryMatch("az", "alpha.txt", out var indices));
        Assert.Empty(indices);
    }

    [Fact]
    public void EmptyNameDoesNotMatchANonEmptyPattern()
    {
        Assert.False(FuzzyMatcher.TryMatch("a", null, out _));
    }

    [Fact]
    public void CharactersDoNotHaveToBeAdjacent()
    {
        // "gamma.log": g(0), a(1), m(2), m(3), a(4) -> "gma" takes the first m and the last a.
        Assert.Equal(new[] { 0, 2, 4 }, FuzzyMatcher.Match("gma", "gamma.log"));
    }

    [Fact]
    public void MatchingIsCaseInsensitive()
    {
        Assert.Equal(new[] { 0, 2, 4 }, FuzzyMatcher.Match("GMA", "Gamma.log"));
    }

    [Fact]
    public void MatchingIsGreedyLeftToRight()
    {
        // "aa" on "banana" takes the first two "a"s, not the last ones.
        Assert.Equal(new[] { 1, 3 }, FuzzyMatcher.Match("aa", "banana"));
    }

    [Fact]
    public void MatchReturnsNullWhenThePatternDoesNotMatch()
    {
        Assert.Null(FuzzyMatcher.Match("xyz", "banana"));
    }

    [Fact]
    public void MatchReturnsTheHighlightIndicesWhenItDoes()
    {
        Assert.Equal(new[] { 2, 4 }, FuzzyMatcher.Match("nn", "banana"));
    }
}
