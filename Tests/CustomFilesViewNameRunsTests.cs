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

using System.Linq;
using Avalonia.Media;
using CrabCommander.Common;
using CrabCommander.UI.Views;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class CustomFilesViewNameRunsTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public CustomFilesViewNameRunsTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public void LayoutNameRuns_PreservesTrailingSpacesBeforeHighlightedMatches()
    {
        var (spacedMatchX, unspacedMatchX, trailingSpaceWidth) = _avalonia.OnUiThread(() =>
        {
            var typeface = new Typeface(CustomFilesView.ResolveFontFamily("Nunito"));
            var spacedIndices = FuzzyMatcher.Match("f", "my file.txt");
            var unspacedIndices = FuzzyMatcher.Match("f", "myfile.txt");

            var spacedRuns = CustomFilesView.LayoutNameRuns("my file.txt", spacedIndices, 0, typeface, 12, Brushes.Black);
            var unspacedRuns = CustomFilesView.LayoutNameRuns("myfile.txt", unspacedIndices, 0, typeface, 12, Brushes.Black);

            var spacedMatch = spacedRuns.Single(r => r.Highlighted);
            var unspacedMatch = unspacedRuns.Single(r => r.Highlighted);
            return (spacedMatch.X, unspacedMatch.X, spacedRuns[0].Width);
        });

        Assert.True(spacedMatchX > unspacedMatchX,
            $"Expected 'f' after 'my ' ({spacedMatchX}) to sit further right than after 'my' ({unspacedMatchX}).");
        Assert.True(trailingSpaceWidth > unspacedMatchX);
    }
}
