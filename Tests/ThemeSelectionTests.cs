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
using CrabCommander.Common.Settings;
using CrabCommander.UI.Themes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Which theme is applied, which one is saved, and the live preview in between.
/// </summary>
public class ThemeSelectionTests : IDisposable
{
    private const string DarkBackground = "#202020";

    private readonly string _root;
    private readonly string _dbPath;
    private readonly ThemeCatalog _catalog;

    public ThemeSelectionTests()
    {
        _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CrabCommander.Selection.{Guid.NewGuid():N}");
        var themes = System.IO.Path.Combine(_root, "themes");
        System.IO.Directory.CreateDirectory(themes);
        System.IO.File.WriteAllText(
            System.IO.Path.Combine(themes, "dark.yaml"),
            $"ActiveBackground: '{DarkBackground}'\n");
        _dbPath = System.IO.Path.Combine(_root, "settings.db");
        _catalog = new ThemeCatalog(null, themes);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (System.IO.IOException) { }
    }

    private SettingsService CreateService()
    {
        var service = new SettingsService(() => new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options));
        service.Load();
        return service;
    }

    private static ThemeManager CreateManager(SettingsService service, ThemeCatalog catalog, out Func<FileViewTheme> applied)
    {
        var current = FileViewTheme.Light;
        var manager = new ThemeManager(catalog, service, theme => current = theme);
        applied = () => current;
        return manager;
    }

    [Fact]
    public void NothingSaved_AppliesTheBuiltInTheme()
    {
        var manager = CreateManager(CreateService(), _catalog, out var applied);
        manager.ApplySavedTheme();

        Assert.Equal("Light", manager.ThemeName);
        Assert.Equal(FileViewTheme.Light.ActiveBackground, applied().ActiveBackground);
    }

    [Fact]
    public void SavedTheme_IsAppliedOnTheNextStart()
    {
        var manager = CreateManager(CreateService(), _catalog, out var applied);
        manager.ApplySavedTheme();
        manager.Save("dark");

        Assert.Equal("dark", manager.ThemeName);
        Assert.Equal(DarkBackground, applied().ActiveBackground);

        // A later run reads the saved name back from the database.
        var restarted = CreateManager(CreateService(), _catalog, out var appliedAfterRestart);
        restarted.ApplySavedTheme();
        Assert.Equal("dark", restarted.ThemeName);
        Assert.Equal(DarkBackground, appliedAfterRestart().ActiveBackground);
    }

    [Fact]
    public void Preview_ShowsTheThemeWithoutSavingIt()
    {
        var manager = CreateManager(CreateService(), _catalog, out var applied);
        manager.ApplySavedTheme();

        manager.Preview("dark");

        Assert.Equal(DarkBackground, applied().ActiveBackground);
        Assert.Equal("Light", manager.ThemeName);
        Assert.Equal(string.Empty, CreateService().Current.ThemeName);
    }

    [Fact]
    public void Revert_PutsBackTheSavedTheme()
    {
        var manager = CreateManager(CreateService(), _catalog, out var applied);
        manager.ApplySavedTheme();
        manager.Save("dark");

        manager.Preview("Light");
        Assert.Equal(FileViewTheme.Light.ActiveBackground, applied().ActiveBackground);

        manager.Revert();
        Assert.Equal(DarkBackground, applied().ActiveBackground);
        Assert.Equal("dark", manager.ThemeName);
    }

    [Fact]
    public void SavedThemeThatHasGoneMissing_FallsBackToTheBuiltInTheme()
    {
        var service = CreateService();
        service.Current.ThemeName = "theme-that-was-deleted";
        service.Save();

        var manager = CreateManager(CreateService(), _catalog, out var applied);
        manager.ApplySavedTheme();

        Assert.Equal("Light", manager.ThemeName);
        Assert.Equal(FileViewTheme.Light.ActiveBackground, applied().ActiveBackground);
    }

    [Fact]
    public void ThemeNames_ListsTheBuiltInThemeFirst()
    {
        var manager = CreateManager(CreateService(), _catalog, out _);

        Assert.Equal(new List<string> { "Light", "dark" }, manager.ThemeNames);
    }
}
