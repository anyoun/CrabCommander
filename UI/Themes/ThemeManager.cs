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

namespace CrabCommander.UI.Themes;

/// <summary>
/// Owns the selected file list theme: the one that is applied now, the one that is saved for the
/// next start, and the live preview used while the settings dialog is open.
/// </summary>
public class ThemeManager
{
    private readonly ThemeCatalog _catalog;
    private readonly SettingsService? _settings;
    private readonly Action<FileViewTheme> _apply;

    /// <param name="catalog">The themes on offer.</param>
    /// <param name="settings">Where the chosen name is saved; null when there is nowhere to save it.</param>
    /// <param name="apply">Pushes a theme into the views that paint with it.</param>
    public ThemeManager(ThemeCatalog catalog, SettingsService? settings, Action<FileViewTheme> apply)
    {
        _catalog = catalog;
        _settings = settings;
        _apply = apply;
    }

    /// <summary>The names on offer, in the order they should be presented.</summary>
    public IReadOnlyList<string> ThemeNames => _catalog.Names;

    /// <summary>The theme that is applied now.</summary>
    public string ThemeName { get; private set; } = ThemeCatalog.FallbackName;

    /// <summary>Applies the saved theme, falling back to the built-in one if it is no longer there.</summary>
    public void ApplySavedTheme() => Apply(_settings?.Current.ThemeName);

    /// <summary>
    /// Applies a theme without saving it — the live preview in the settings dialog. The preview
    /// deliberately leaves <see cref="ThemeName"/> alone, so <see cref="Revert"/> can put the
    /// saved theme back when the dialog is cancelled.
    /// </summary>
    public void Preview(string name) => _apply(_catalog.Get(_catalog.ResolveName(name)));

    /// <summary>Applies a theme and remembers it for the next start.</summary>
    public void Save(string name)
    {
        Apply(name);
        if (_settings == null) return;

        _settings.Current.ThemeName = ThemeName;
        _settings.Save();
    }

    /// <summary>Applies the saved theme again, undoing a preview.</summary>
    public void Revert() => _apply(_catalog.Get(ThemeName));

    private void Apply(string? name)
    {
        ThemeName = _catalog.ResolveName(name);
        _apply(_catalog.Get(ThemeName));
    }
}
