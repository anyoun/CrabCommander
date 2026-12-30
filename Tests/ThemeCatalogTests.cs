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
using CrabCommander.UI.Themes;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// The catalog reads a themes/ directory next to the executable and one next to settings.db.
/// A file in there that is not a usable theme must be skipped, never take the app down.
/// </summary>
public class ThemeCatalogTests : IDisposable
{
    private readonly string _root;
    private readonly string _shipped;
    private readonly string _user;

    public ThemeCatalogTests()
    {
        _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CrabCommander.Catalog.{Guid.NewGuid():N}");
        _shipped = System.IO.Path.Combine(_root, "shipped");
        _user = System.IO.Path.Combine(_root, "user");
        System.IO.Directory.CreateDirectory(_shipped);
        System.IO.Directory.CreateDirectory(_user);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (System.IO.IOException) { }
    }

    private static string Yaml(string activeBackground) => $"ActiveBackground: '{activeBackground}'\n";

    private static void WriteTheme(string directory, string name, string contents) =>
        System.IO.File.WriteAllText(System.IO.Path.Combine(directory, name + ".yaml"), contents);

    [Fact]
    public void Catalog_OffersTheBuiltInThemeWhenThereAreNoFiles()
    {
        var catalog = new ThemeCatalog();

        Assert.Equal(new[] { "Light" }, catalog.Names);
        Assert.Equal(FileViewTheme.Light.ActiveBackground, catalog.Get(ThemeCatalog.FallbackName).ActiveBackground);
        Assert.Equal("Light", catalog.ResolveName("Light"));
    }

    [Fact]
    public void Catalog_LoadsThemesFromBothDirectories()
    {
        WriteTheme(_shipped, "dark", Yaml("#101010"));
        WriteTheme(_user, "mine", Yaml("#303030"));

        var catalog = new ThemeCatalog(_shipped, _user);

        Assert.Equal(new[] { "Light", "dark", "mine" }, catalog.Names);
        Assert.Equal("#101010", catalog.Get("dark").ActiveBackground);
        Assert.Equal("#303030", catalog.Get("mine").ActiveBackground);
    }

    [Fact]
    public void Catalog_PartialTheme_KeepsTheDefaultForUnsetFields()
    {
        WriteTheme(_shipped, "dark", Yaml("#101010"));

        var catalog = new ThemeCatalog(_shipped, _user);

        var theme = catalog.Get("dark");
        Assert.Equal("#101010", theme.ActiveBackground);
        Assert.Equal(FileViewTheme.Light.CursorBackground, theme.CursorBackground);
        Assert.Equal(FileViewTheme.Light.RowHeight, theme.RowHeight);
    }

    [Fact]
    public void Catalog_UserTheme_ReplacesTheShippedThemeOfTheSameName()
    {
        WriteTheme(_shipped, "dark", Yaml("#101010"));
        WriteTheme(_user, "dark", Yaml("#202020"));

        var catalog = new ThemeCatalog(_shipped, _user);

        Assert.Equal(new[] { "Light", "dark" }, catalog.Names);
        Assert.Equal("#202020", catalog.Get("dark").ActiveBackground);
    }

    [Fact]
    public void Catalog_SkipsFilesThatAreNotUsableThemes()
    {
        WriteTheme(_shipped, "bad-colour", Yaml("not a colour"));
        WriteTheme(_shipped, "empty", "");
        WriteTheme(_shipped, "unparseable", "ActiveBackground: [unclosed\n");
        WriteTheme(_shipped, "good", Yaml("#404040"));

        var catalog = new ThemeCatalog(_shipped, _user);

        Assert.Equal(new[] { "Light", "good" }, catalog.Names);
    }

    [Fact]
    public void Catalog_MissingDirectories_AreIgnored()
    {
        var catalog = new ThemeCatalog("/nonexistent/shipped", "/nonexistent/user");

        Assert.Equal(new[] { "Light" }, catalog.Names);
    }

    [Fact]
    public void Catalog_UnknownName_FallsBackToTheBuiltInTheme()
    {
        WriteTheme(_shipped, "dark", Yaml("#101010"));
        var catalog = new ThemeCatalog(_shipped, _user);

        Assert.False(catalog.Contains("not-there"));
        Assert.Equal(FileViewTheme.Light.ActiveBackground, catalog.Get("not-there").ActiveBackground);
        Assert.Equal("Light", catalog.ResolveName("not-there"));
        Assert.Equal("Light", catalog.ResolveName(null));
    }
}
