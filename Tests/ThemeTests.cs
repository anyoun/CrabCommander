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

using CrabCommander.UI.Themes;
using Xunit;

namespace CrabCommander.Tests;

public class ThemeTests
{
    [Fact]
    public void DefaultTheme_IsCorrectlyInitialized()
    {
        var theme = FileViewTheme.Default;
        
        Assert.NotNull(theme);
        Assert.Equal("#FFFFFF", theme.ActiveBackground);
        Assert.Equal("#D3D3D3", theme.InactiveBackground);
        Assert.Equal("#000000", theme.ActiveForeground);
        Assert.Equal("#525252", theme.InactiveForeground);
        Assert.Equal("#B80000", theme.SelectedForeground);
        Assert.Equal("#B8E4FA", theme.CursorBackground);
        Assert.Equal("#005A8D", theme.CursorOutline);
        Assert.Equal("#4DFFC0CB", theme.IsLoadingOverlay);
        Assert.Equal(12, theme.FontSize);
        Assert.Equal(15, theme.RowHeight);
        Assert.Equal(2, theme.ColumnPadding);
    }

    [Fact]
    public void Theme_Properties_CanBeModified()
    {
        var theme = new FileViewTheme
        {
            ActiveBackground = "#FF00FF",
            RowHeight = 20
        };

        Assert.Equal("#FF00FF", theme.ActiveBackground);
        Assert.Equal(20, theme.RowHeight);
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    [InlineData("Solarized")]
    public void SampleThemes_AreValid(string themeName)
    {
        var theme = themeName switch
        {
            "Light" => FileViewTheme.Light,
            "Dark" => FileViewTheme.Dark,
            "Solarized" => FileViewTheme.Solarized,
            _ => throw new ArgumentException()
        };

        Assert.NotNull(theme);
        Assert.StartsWith("#", theme.ActiveBackground);
        Assert.StartsWith("#", theme.ActiveForeground);
        Assert.True(theme.RowHeight > 0);
    }

    [Fact]
    public void YamlSerialization_IsSymmetric()
    {
        var original = FileViewTheme.Solarized;
        var yaml = original.ToYaml();
        var deserialized = FileViewTheme.LoadFromYaml(yaml);

        Assert.Equal(original.ActiveBackground, deserialized.ActiveBackground);
        Assert.Equal(original.ActiveForeground, deserialized.ActiveForeground);
        Assert.Equal(original.RowHeight, deserialized.RowHeight);
        Assert.Equal(original.FontFamily, deserialized.FontFamily);
    }

    [Fact]
    public void LoadFromYaml_CorrectlyParsesCustomYaml()
    {
        var yaml = @"
ActiveBackground: '#123456'
RowHeight: 25
FontFamily: 'Comic Sans MS'
";
        var theme = FileViewTheme.LoadFromYaml(yaml);

        Assert.Equal("#123456", theme.ActiveBackground);
        Assert.Equal(25, theme.RowHeight);
        Assert.Equal("Comic Sans MS", theme.FontFamily);
    }
}
