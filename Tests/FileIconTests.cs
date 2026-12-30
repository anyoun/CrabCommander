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
using Avalonia.Media;
using CrabCommander.Common;
using CrabCommander.UI.Themes;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// The glyph half of the file-type icons: one glyph per category, pinned codepoints, and the
/// defaults a theme starts from.
/// </summary>
public class FileIconTests
{
    [Fact]
    public void EveryCategoryHasItsOwnGlyph()
    {
        var glyphs = Enum.GetValues<FileTypeCategory>().Select(FileIcons.Glyph).ToArray();

        Assert.DoesNotContain(glyphs, glyph => string.IsNullOrEmpty(glyph));
        Assert.Equal(glyphs.Length, glyphs.Distinct().Count());
    }

    [Fact]
    public void TheGlyphsArePinnedToTheBundledFont()
    {
        // These are the codepoints of UI/Assets/Fonts/fa-solid-900.ttf; changing one is a visual
        // change, so it should break this test first.
        Assert.Equal("\uf07b", FileIcons.Folder);
        Assert.Equal("\uf15b", FileIcons.File);
        Assert.Equal("\uf3bf", FileIcons.UpArrow);
        Assert.Equal("\uf120", FileIcons.Glyph(FileTypeCategory.Executable));
        Assert.Equal(FileIcons.Folder, FileIcons.Glyph(FileTypeCategory.Directory));
        Assert.Equal(FileIcons.File, FileIcons.Glyph(FileTypeCategory.GenericFile));
        Assert.Equal("\uf0a0", UiIcons.HardDrive);
        Assert.Equal("\uf7c2", UiIcons.SdCard);
        Assert.Equal("\uf6ff", UiIcons.NetworkWired);
        Assert.Equal("\uf51f", UiIcons.CompactDisc);
        Assert.Equal("\uf538", UiIcons.Memory);
        Assert.Equal("\uf132", UiIcons.ShieldHalved);
        Assert.Equal("\uf071", UiIcons.TriangleExclamation);
        Assert.Equal("\uf07c", UiIcons.FolderOpen);
        Assert.Equal("\uf65e", UiIcons.FolderPlus);
        Assert.Equal("\ue494", UiIcons.FileCirclePlus);
        Assert.Equal("\uf304", UiIcons.Pen);
        Assert.Equal("\uf044", UiIcons.PenToSquare);
        Assert.Equal("\uf06e", UiIcons.Eye);
        Assert.Equal("\uf2ed", UiIcons.TrashCan);
        Assert.Equal("\uf05a", UiIcons.CircleInfo);
        Assert.Equal("\uf0c4", UiIcons.Scissors);
        Assert.Equal("\uf0c5", UiIcons.Copy);
        Assert.Equal("\uf0ea", UiIcons.Paste);
        Assert.Equal("\uf2f9", UiIcons.RotateRight);
        Assert.Equal("\uf160", UiIcons.ArrowDownWideShort);
        Assert.Equal("\uf53f", UiIcons.Palette);
        Assert.Equal("\uf060", UiIcons.ArrowLeft);
        Assert.Equal("\uf061", UiIcons.ArrowRight);
        Assert.Equal("\uf1da", UiIcons.ClockRotateLeft);
        Assert.Equal("\uf005", UiIcons.Star);
        Assert.Equal("\u002b", UiIcons.Plus);
        Assert.Equal("\uf00d", UiIcons.Xmark);
        Assert.Equal("\uf120", UiIcons.Terminal);
        Assert.Equal("\uf013", UiIcons.Gear);
        Assert.Equal("\uf11c", UiIcons.Keyboard);
        Assert.Equal("\uf002", UiIcons.MagnifyingGlass);
        Assert.Equal("\uf08e", UiIcons.ArrowUpRightFromSquare);
        Assert.Equal("\uf08d", UiIcons.Thumbtack);
    }

    [Fact]
    public void AnUnknownCategoryFallsBackToThePlainFileGlyph() =>
        Assert.Equal(FileIcons.File, FileIcons.Glyph((FileTypeCategory)999));

    [Fact]
    public void TheDefaultPaletteCoversEveryColouredCategoryAndNothingElse()
    {
        foreach (var pair in FileIcons.DefaultColors)
        {
            Assert.True(Enum.TryParse<FileTypeCategory>(pair.Key, out var category), $"unknown category: {pair.Key}");
            Assert.NotEqual(FileTypeCategory.GenericFile, category);
            Assert.True(Color.TryParse(pair.Value, out var colour), $"unusable colour for {pair.Key}: {pair.Value}");
            Assert.NotEqual(default, colour);
        }

        // Everything except the plain file, which keeps the row's text colour.
        var covered = FileIcons.DefaultColors.Keys.ToHashSet();
        var expected = Enum.GetValues<FileTypeCategory>()
            .Where(category => category != FileTypeCategory.GenericFile)
            .Select(category => category.ToString());
        Assert.Equal(expected.OrderBy(name => name), covered.OrderBy(name => name));
        Assert.Equal("#0D7C7B", FileIcons.DefaultColors[nameof(FileTypeCategory.Executable)]);
    }

    [Fact]
    public void TheShippedThemesCarryAPaletteOfTheirOwn()
    {
        foreach (var theme in new[] { FileViewTheme.Light, FileViewTheme.Dark, FileViewTheme.Solarized })
        {
            Assert.Equal(FileIcons.DefaultColors.Count, theme.Icons.Count);
            foreach (var pair in theme.Icons)
            {
                Assert.True(Color.TryParse(pair.Value, out _), $"unusable colour for {pair.Key}: {pair.Value}");
            }
        }
    }

    [Fact]
    public void ThemeFilesWithAndWithoutAPaletteBothLoad()
    {
        var withPalette = FileViewTheme.LoadFromYaml("Icons:\n  Image: '#123456'\n");
        Assert.Equal("#123456", FileIcons.PaletteOf(withPalette)["Image"]);

        // A theme file written before the palette existed carries no section, and keeps the
        // shipped defaults through PaletteOf instead.
        var withoutPalette = FileViewTheme.LoadFromYaml("FontSize: 14\n");
        Assert.Empty(withoutPalette.Icons);
        Assert.Equal(FileIcons.DefaultColors["Directory"], FileIcons.PaletteOf(withoutPalette)["Directory"]);
    }
}

/// <summary>
/// The catalog skips a theme file it cannot use; an unusable icon colour is one of those, and the
/// existing themes keep loading next to it.
/// </summary>
public class FileIconPaletteCatalogTests : IDisposable
{
    private readonly string _root;
    private readonly string _user;

    public FileIconPaletteCatalogTests()
    {
        _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CrabCommander.Icons.{Guid.NewGuid():N}");
        _user = System.IO.Path.Combine(_root, "user");
        System.IO.Directory.CreateDirectory(_user);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (System.IO.IOException) { }
    }

    private void WriteTheme(string name, string contents) =>
        System.IO.File.WriteAllText(System.IO.Path.Combine(_user, name + ".yaml"), contents);

    [Fact]
    public void AnUnusableIconColourMakesTheThemeUnusable()
    {
        WriteTheme("unusable", "Icons:\n  Image: 'not a colour'\n");
        WriteTheme("usable", "Icons:\n  Image: '#123456'\n");

        var catalog = new ThemeCatalog("/nonexistent/shipped", _user);

        Assert.Equal(new[] { ThemeCatalog.FallbackName, "usable" }, catalog.Names);
        Assert.Equal("#123456", catalog.Get("usable").Icons["Image"]);
    }

    [Fact]
    public void ACategoryTheThemeDoesNotNameIsLeftToTheTextColour()
    {
        WriteTheme("partial", "Icons:\n  Code: '#222222'\n");

        var catalog = new ThemeCatalog("/nonexistent/shipped", _user);
        var palette = FileIcons.PaletteOf(catalog.Get("partial"));

        Assert.Equal("#222222", palette["Code"]);
        Assert.False(palette.ContainsKey("Image"));
    }
}
