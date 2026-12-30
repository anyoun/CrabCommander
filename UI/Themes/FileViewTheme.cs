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
using Avalonia.Media;
using SharpYaml.Serialization;

namespace CrabCommander.UI.Themes;

public class FileViewTheme
{
    public string ActiveBackground { get; set; } = "#FFFFFF";
    public string InactiveBackground { get; set; } = "#D3D3D3";
    public string ActiveForeground { get; set; } = "#000000";
    public string InactiveForeground { get; set; } = "#525252";
    public string SelectedForeground { get; set; } = "#B80000";
    public string CursorBackground { get; set; } = "#B8E4FA";
    public string CursorOutline { get; set; } = "#005A8D";
    public string IsLoadingOverlay { get; set; } = "#4DFFC0CB"; // Pink with ~0.3 opacity
    // Behind the characters a filter matched in a name. Semi-transparent, so the name stays readable
    // on every background; optional in a theme file, where a missing key keeps this value.
    public string MatchHighlight { get; set; } = "#66FFC107";

    // The colour of each file-type icon, keyed by the FileTypeCategory name ("Image", "Code",
    // ...). Optional in a theme file: an empty section (or no section at all, which is what a
    // theme file written before this existed has) means the shipped defaults are used, and a
    // category missing from a section keeps the row's text colour. It must stay empty by default:
    // the yaml reader adds the section's entries to this instance, so a pre-filled dictionary
    // would collide with the file's keys.
    public Dictionary<string, string> Icons { get; set; } = new();

    public string FontFamily { get; set; } = "Inter";
    public double FontSize { get; set; } = 12;
    public int RowHeight { get; set; } = 15;
    public int ColumnPadding { get; set; } = 2;

    public static FileViewTheme Default => Light;

    public static FileViewTheme Light => new()
    {
        ActiveBackground = "#FFFFFF",
        InactiveBackground = "#D3D3D3",
        ActiveForeground = "#000000",
        InactiveForeground = "#525252",
        SelectedForeground = "#B80000",
        CursorBackground = "#B8E4FA",
        CursorOutline = "#005A8D",
        IsLoadingOverlay = "#4DFFC0CB", // Pink with opacity
        MatchHighlight = "#66FFC107",
        Icons = FileIcons.NewDefaultPalette(),
        FontFamily = "Nunito",
        FontSize = 12,
        RowHeight = 15,
        ColumnPadding = 2
    };

    public static FileViewTheme Dark => new()
    {
        ActiveBackground = "#1E1E1E",
        InactiveBackground = "#2D2D2D",
        ActiveForeground = "#D4D4D4",
        InactiveForeground = "#969696",
        SelectedForeground = "#7CC4FF",
        CursorBackground = "#1F3B57",
        CursorOutline = "#7CC4FF",
        IsLoadingOverlay = "#661E1E1E", // Dark background with opacity
        MatchHighlight = "#78D97706",
        Icons = new()
        {
            { "Directory", "#FFD166" },
            { "Image", "#6FCF97" },
            { "Video", "#C39BF5" },
            { "Audio", "#F48FB1" },
            { "Document", "#82B1FF" },
            { "Spreadsheet", "#8BC34A" },
            { "Presentation", "#FFAB70" },
            { "Archive", "#C9A66B" },
            { "Code", "#9FA8DA" },
            { "Executable", "#2DD4BF" },
            { "Library", "#9BB7C4" },
        },
        FontFamily = "Nunito",
        FontSize = 12,
        RowHeight = 15,
        ColumnPadding = 2
    };

    public static FileViewTheme Solarized => new()
    {
        ActiveBackground = "#002B36",
        InactiveBackground = "#073642",
        ActiveForeground = "#AAB8B8",
        InactiveForeground = "#8A9C9E",
        SelectedForeground = "#E8B800",
        CursorBackground = "#0B4358",
        CursorOutline = "#268BD2",
        IsLoadingOverlay = "#66002B36", // Solarized background with opacity
        MatchHighlight = "#446C71C4",
        Icons = new()
        {
            { "Directory", "#B58900" },
            { "Image", "#859900" },
            { "Video", "#6C71C4" },
            { "Audio", "#D33682" },
            { "Document", "#268BD2" },
            { "Spreadsheet", "#859900" },
            { "Presentation", "#CB4B16" },
            { "Archive", "#93A1A1" },
            { "Code", "#2AA198" },
            { "Executable", "#26C6B8" },
            { "Library", "#586E75" },
        },
        FontFamily = "Nunito",
        FontSize = 12,
        RowHeight = 15,
        ColumnPadding = 2
    };

    public static FileViewTheme LoadFromYaml(string yaml)
    {
        var serializer = new Serializer();
        FileViewTheme? theme;
        try
        {
            theme = serializer.Deserialize<FileViewTheme>(yaml);
        }
        catch (Exception e)
        {
            throw new Exception($"Failed to deserialize theme.", e);
        }
        return theme ?? throw new Exception("Failed to deserialize theme");
    }

    public string ToYaml()
    {
        var serializer = new Serializer();
        return serializer.Serialize(this);
    }
}
