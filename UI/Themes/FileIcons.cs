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

using System.Collections.Generic;
using CrabCommander.Common;

namespace CrabCommander.UI.Themes;

/// <summary>
/// The Font Awesome glyph for every <see cref="FileTypeCategory"/>, and the colours the shipped
/// themes give them. This is the only place a codepoint lives; they all come from the cmap of the
/// bundled <c>UI/Assets/Fonts/fa-solid-900.ttf</c> (Font Awesome 6 Free Solid) and are checked by
/// <c>FileIconTests</c>. It sits in <c>UI/</c> on purpose: <c>Common/</c> is shared with the
/// server projects and has no notion of a font.
/// </summary>
public static class FileIcons
{
	public const string Folder = "\uf07b"; // fa-folder, the directory glyph (unchanged)
	public const string File = "\uf15b";   // fa-file, the fallback for everything unmapped
	public const string UpArrow = "\uf3bf"; // fa-turn-up, the ".." row

	private static readonly Dictionary<FileTypeCategory, string> Glyphs = new()
	{
		{ FileTypeCategory.Directory, Folder },
		{ FileTypeCategory.GenericFile, File },
		{ FileTypeCategory.Image, "\uf1c5" },        // fa-image
		{ FileTypeCategory.Video, "\uf1c8" },        // fa-video
		{ FileTypeCategory.Audio, "\uf1c7" },        // fa-audio
		{ FileTypeCategory.Document, "\uf15c" },     // fa-file-lines
		{ FileTypeCategory.Spreadsheet, "\uf1c3" },  // fa-file-excel
		{ FileTypeCategory.Presentation, "\uf1c4" }, // fa-file-powerpoint
		{ FileTypeCategory.Archive, "\uf1c6" },      // fa-file-zipper
		{ FileTypeCategory.Code, "\uf1c9" },         // fa-file-code
		{ FileTypeCategory.Executable, "\uf120" },   // fa-terminal
		{ FileTypeCategory.Library, "\uf1b2" },      // fa-cube
	};

	/// <summary>The glyph for a category; anything unmapped falls back to the plain file glyph.</summary>
	public static string Glyph(FileTypeCategory category) => Glyphs.GetValueOrDefault(category, File);

	/// <summary>
	/// The default palette, keyed by the category name (the key a theme file's <c>Icons</c>
	/// section uses). Kept as names rather than the enum so a theme file stays readable and a
	/// category this build does not know about is simply never looked up.
	/// </summary>
	public static IReadOnlyDictionary<string, string> DefaultColors { get; } = new Dictionary<string, string>
	{
		{ nameof(FileTypeCategory.Directory), "#D19A00" },
		{ nameof(FileTypeCategory.Image), "#2E8B57" },
		{ nameof(FileTypeCategory.Video), "#8A2BE2" },
		{ nameof(FileTypeCategory.Audio), "#C71585" },
		{ nameof(FileTypeCategory.Document), "#1E6FA8" },
		{ nameof(FileTypeCategory.Spreadsheet), "#1E7B34" },
		{ nameof(FileTypeCategory.Presentation), "#C1440E" },
		{ nameof(FileTypeCategory.Archive), "#8B6F47" },
		{ nameof(FileTypeCategory.Code), "#6A5ACD" },
		{ nameof(FileTypeCategory.Executable), "#0D7C7B" },
		{ nameof(FileTypeCategory.Library), "#5F7D8C" },
	};

	/// <summary>A fresh copy of <see cref="DefaultColors"/>, for a theme that ships its own values.</summary>
	public static Dictionary<string, string> NewDefaultPalette() => new(DefaultColors);

	/// <summary>
	/// The palette a theme actually uses: its own <c>Icons</c> section when the theme file has one,
	/// the shipped defaults when it has none (which is what every theme file written before the
	/// palette existed looks like).
	/// </summary>
	public static IReadOnlyDictionary<string, string> PaletteOf(FileViewTheme theme)
		=> theme.Icons.Count > 0 ? theme.Icons : DefaultColors;
}
