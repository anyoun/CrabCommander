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
using System.IO;
using System.Linq;
using Avalonia.Media;
using CrabCommander.Common;
using CrabCommander.Common.Settings;

namespace CrabCommander.UI.Themes;

/// <summary>
/// The themes the app can offer: the ones shipped in a <c>themes/</c> subdirectory next to the
/// executable, then the user's own files in a <c>themes/</c> subdirectory next to settings.db.
/// A user file with the same name as a shipped one wins. A file that cannot be read as a theme is
/// logged and skipped rather than failing startup, and the built-in
/// <see cref="FileViewTheme.Light"/> is always available as the fallback.
/// </summary>
public class ThemeCatalog
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();

    /// <summary>Name of the built-in theme: always offered, and used when nothing else is chosen.</summary>
    public const string FallbackName = "Light";

    private readonly List<string> _names = [];
    private readonly Dictionary<string, FileViewTheme> _themes = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="shippedDirectory">Directory of the themes that ship with the app.</param>
    /// <param name="userDirectory">Directory of the user's own themes.</param>
    public ThemeCatalog(string? shippedDirectory = null, string? userDirectory = null)
    {
        Register(FallbackName, FileViewTheme.Light);
        LoadDirectory(shippedDirectory);
        LoadDirectory(userDirectory);
    }

    /// <summary>The default locations: next to the executable, and next to settings.db.</summary>
    public static ThemeCatalog CreateDefault() => new(
        System.IO.Path.Combine(AppContext.BaseDirectory, "themes"),
        System.IO.Path.Combine(GetSettingsDirectory(), "themes"));

    /// <summary>The names on offer, in the order they should be presented: built-in first.</summary>
    public IReadOnlyList<string> Names => _names;

    public bool Contains(string? name) => name != null && _themes.ContainsKey(name);

    /// <summary>The named theme, or the built-in Light when the name is unknown.</summary>
    public FileViewTheme Get(string? name) =>
        name != null && _themes.TryGetValue(name, out var theme) ? theme : FileViewTheme.Light;

    /// <summary>The name to use for a theme the app asked for: the name itself, or the fallback.</summary>
    public string ResolveName(string? name) => Contains(name) ? name! : FallbackName;

    private static string GetSettingsDirectory() =>
        System.IO.Path.GetDirectoryName(SettingsDbContext.DbPath) ?? AppContext.BaseDirectory;

    private void LoadDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory)) return;

        foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.yaml").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                Register(System.IO.Path.GetFileNameWithoutExtension(file), ReadTheme(file));
            }
            catch (Exception ex)
            {
                Logger.Warn($"Skipping theme file \"{file}\": {ex.Message}");
            }
        }
    }

    private static FileViewTheme ReadTheme(string file)
    {
        var theme = FileViewTheme.LoadFromYaml(File.ReadAllText(file));
        foreach (var (field, value) in Colors(theme))
        {
            if (!Color.TryParse(value, out _))
            {
                throw new InvalidDataException($"{field} \"{value}\" is not a colour.");
            }
        }

        return theme;
    }

    private static IEnumerable<(string Field, string Value)> Colors(FileViewTheme theme)
    {
        yield return (nameof(theme.ActiveBackground), theme.ActiveBackground);
        yield return (nameof(theme.InactiveBackground), theme.InactiveBackground);
        yield return (nameof(theme.ActiveForeground), theme.ActiveForeground);
        yield return (nameof(theme.InactiveForeground), theme.InactiveForeground);
        yield return (nameof(theme.SelectedForeground), theme.SelectedForeground);
        yield return (nameof(theme.CursorBackground), theme.CursorBackground);
        yield return (nameof(theme.CursorOutline), theme.CursorOutline);
        yield return (nameof(theme.IsLoadingOverlay), theme.IsLoadingOverlay);
        yield return (nameof(theme.MatchHighlight), theme.MatchHighlight);
        foreach (var (category, colour) in theme.Icons)
        {
            yield return ($"{nameof(theme.Icons)}.{category}", colour);
        }
    }

    private void Register(string name, FileViewTheme theme)
    {
        if (!_themes.ContainsKey(name))
        {
            _names.Add(name);
        }

        // A user file replaces a shipped theme of the same name, keeping its place in the list.
        _themes[name] = theme;
    }
}
