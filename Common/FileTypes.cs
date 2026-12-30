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

namespace CrabCommander.Common;

/// <summary>
/// The extension -> <see cref="FileTypeCategory"/> database: one line per extension on purpose, so
/// that extending it stays a one-line change and nothing else has to know about the categories.
/// Keys are lower-cased extensions with the leading dot (".png"); the comparer is case-insensitive
/// so a caller that forgot to lower-case is still answered.
/// </summary>
/// <remarks>
/// The executable/library split is platform-shaped (see <see cref="FileTyper.GetCategory"/>):
/// "executable" means "double-clicking it launches something", which on Windows is a property of
/// the extension and on Linux/macOS is the executable bit. Extensions that are *loaded* rather
/// than launched (shared libraries) are listed here because that holds on every platform.
/// </remarks>
public static class FileTypes
{
	private static readonly Dictionary<string, FileTypeCategory> Categories = new(StringComparer.OrdinalIgnoreCase)
	{
		// Image
		{ ".png", FileTypeCategory.Image },
		{ ".jpg", FileTypeCategory.Image },
		{ ".jpeg", FileTypeCategory.Image },
		{ ".gif", FileTypeCategory.Image },
		{ ".bmp", FileTypeCategory.Image },
		{ ".webp", FileTypeCategory.Image },
		{ ".svg", FileTypeCategory.Image },
		{ ".ico", FileTypeCategory.Image },
		{ ".tif", FileTypeCategory.Image },
		{ ".tiff", FileTypeCategory.Image },
		{ ".heic", FileTypeCategory.Image },

		// Video
		{ ".mp4", FileTypeCategory.Video },
		{ ".mkv", FileTypeCategory.Video },
		{ ".avi", FileTypeCategory.Video },
		{ ".mov", FileTypeCategory.Video },
		{ ".webm", FileTypeCategory.Video },
		{ ".m4v", FileTypeCategory.Video },
		{ ".mpg", FileTypeCategory.Video },
		{ ".mpeg", FileTypeCategory.Video },

		// Audio
		{ ".mp3", FileTypeCategory.Audio },
		{ ".flac", FileTypeCategory.Audio },
		{ ".wav", FileTypeCategory.Audio },
		{ ".ogg", FileTypeCategory.Audio },
		{ ".m4a", FileTypeCategory.Audio },
		{ ".aac", FileTypeCategory.Audio },
		{ ".opus", FileTypeCategory.Audio },
		{ ".wma", FileTypeCategory.Audio },

		// Document
		{ ".pdf", FileTypeCategory.Document },
		{ ".doc", FileTypeCategory.Document },
		{ ".docx", FileTypeCategory.Document },
		{ ".odt", FileTypeCategory.Document },
		{ ".rtf", FileTypeCategory.Document },
		{ ".txt", FileTypeCategory.Document },
		{ ".md", FileTypeCategory.Document },
		{ ".log", FileTypeCategory.Document },
		{ ".epub", FileTypeCategory.Document },

		// Spreadsheet
		{ ".xls", FileTypeCategory.Spreadsheet },
		{ ".xlsx", FileTypeCategory.Spreadsheet },
		{ ".ods", FileTypeCategory.Spreadsheet },
		{ ".csv", FileTypeCategory.Spreadsheet },
		{ ".tsv", FileTypeCategory.Spreadsheet },

		// Presentation
		{ ".ppt", FileTypeCategory.Presentation },
		{ ".pptx", FileTypeCategory.Presentation },
		{ ".odp", FileTypeCategory.Presentation },

		// Archive
		{ ".zip", FileTypeCategory.Archive },
		{ ".tar", FileTypeCategory.Archive },
		{ ".gz", FileTypeCategory.Archive },
		{ ".tgz", FileTypeCategory.Archive },
		{ ".bz2", FileTypeCategory.Archive },
		{ ".xz", FileTypeCategory.Archive },
		{ ".7z", FileTypeCategory.Archive },
		{ ".rar", FileTypeCategory.Archive },
		{ ".deb", FileTypeCategory.Archive },
		{ ".rpm", FileTypeCategory.Archive },
		{ ".pkg", FileTypeCategory.Archive },
		{ ".dmg", FileTypeCategory.Archive },

		// Code
		{ ".cs", FileTypeCategory.Code },
		{ ".js", FileTypeCategory.Code },
		{ ".mjs", FileTypeCategory.Code },
		{ ".cjs", FileTypeCategory.Code },
		{ ".ts", FileTypeCategory.Code },
		{ ".py", FileTypeCategory.Code },
		{ ".c", FileTypeCategory.Code },
		{ ".h", FileTypeCategory.Code },
		{ ".cpp", FileTypeCategory.Code },
		{ ".hpp", FileTypeCategory.Code },
		{ ".java", FileTypeCategory.Code },
		{ ".go", FileTypeCategory.Code },
		{ ".rs", FileTypeCategory.Code },
		{ ".rb", FileTypeCategory.Code },
		{ ".pl", FileTypeCategory.Code },
		{ ".php", FileTypeCategory.Code },
		{ ".lua", FileTypeCategory.Code },
		{ ".awk", FileTypeCategory.Code },
		{ ".json", FileTypeCategory.Code },
		{ ".xml", FileTypeCategory.Code },
		{ ".yml", FileTypeCategory.Code },
		{ ".yaml", FileTypeCategory.Code },
		{ ".html", FileTypeCategory.Code },
		{ ".css", FileTypeCategory.Code },
		{ ".sh", FileTypeCategory.Code },
		{ ".bash", FileTypeCategory.Code },
		{ ".zsh", FileTypeCategory.Code },
		{ ".fish", FileTypeCategory.Code },
		{ ".ksh", FileTypeCategory.Code },
		{ ".csh", FileTypeCategory.Code },
		{ ".command", FileTypeCategory.Code },
		{ ".ps1", FileTypeCategory.Code },
		{ ".sql", FileTypeCategory.Code },
		{ ".csproj", FileTypeCategory.Code },
		{ ".props", FileTypeCategory.Code },
	};

	/// <summary>
	/// Script extensions (<see cref="FileTypeCategory.Code"/> when non-executable) that can
	/// legitimately become <see cref="FileTypeCategory.Executable"/> when marked executable
	/// (<c>+x</c> on Unix or a script launcher on Windows). Other known categories — images,
	/// documents, archives, compiled source, config files — keep their extension category even
	/// when a stray <c>+x</c> bit is present.
	/// </summary>
	private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".sh",
		".bash",
		".zsh",
		".fish",
		".ksh",
		".csh",
		".command",
		".py",
		".rb",
		".pl",
		".php",
		".js",
		".mjs",
		".cjs",
		".ts",
		".lua",
		".awk",
		".ps1",
	};

	/// <summary>
	/// Extensions that are loaded by something else rather than launched by a double-click.
	/// A shared library keeps this category even where it carries the executable bit, because
	/// double-clicking a <c>.so</c> does not run anything.
	/// </summary>
	private static readonly HashSet<string> LibraryExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".so",
		".dylib",
		".dll",
		".a",
		".lib",
		".o",
		".obj",
	};

	/// <summary>
	/// The extensions Windows launches when the file is double-clicked (a script host counts:
	/// double-clicking a <c>.cmd</c> or <c>.ps1</c> does run something). Only consulted on
	/// Windows; on Linux/macOS the executable bit decides instead.
	/// </summary>
	private static readonly HashSet<string> WindowsExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
	{
		".exe",
		".com",
		".bat",
		".cmd",
		".msi",
		".msc",
		".ps1",
		".vbs",
		".wsf",
		".appref-ms",
	};

	private static readonly Dictionary<string, FileTypeCategory>.AlternateLookup<ReadOnlySpan<char>> CategoriesLookup =
		Categories.GetAlternateLookup<ReadOnlySpan<char>>();

	private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> ScriptExtensionsLookup =
		ScriptExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

	private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> LibraryExtensionsLookup =
		LibraryExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

	private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> WindowsExecutableExtensionsLookup =
		WindowsExecutableExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

	/// <summary>The category of an extension (leading dot included), or <see cref="FileTypeCategory.GenericFile"/>.</summary>
	public static FileTypeCategory FromExtension(string extension) =>
		FromExtension(extension.AsSpan());

	/// <summary>Zero-allocation span overload of <see cref="FromExtension(string)"/>.</summary>
	public static FileTypeCategory FromExtension(ReadOnlySpan<char> extension) =>
		CategoriesLookup.TryGetValue(extension, out var category) ? category : FileTypeCategory.GenericFile;

	/// <summary>Whether the extension is a shared library on any platform.</summary>
	public static bool IsLibraryExtension(string extension) => IsLibraryExtension(extension.AsSpan());

	/// <summary>Zero-allocation span overload of <see cref="IsLibraryExtension(string)"/>.</summary>
	public static bool IsLibraryExtension(ReadOnlySpan<char> extension) => LibraryExtensionsLookup.Contains(extension);

	/// <summary>Whether the extension is a runnable script that becomes executable when marked <c>+x</c>.</summary>
	public static bool IsScriptExtension(string extension) => IsScriptExtension(extension.AsSpan());

	/// <summary>Zero-allocation span overload of <see cref="IsScriptExtension(string)"/>.</summary>
	public static bool IsScriptExtension(ReadOnlySpan<char> extension) => ScriptExtensionsLookup.Contains(extension);

	/// <summary>Whether double-clicking a file with this extension launches it on Windows.</summary>
	public static bool IsWindowsExecutableExtension(string extension) =>
		IsWindowsExecutableExtension(extension.AsSpan());

	/// <summary>Zero-allocation span overload of <see cref="IsWindowsExecutableExtension(string)"/>.</summary>
	public static bool IsWindowsExecutableExtension(ReadOnlySpan<char> extension) =>
		WindowsExecutableExtensionsLookup.Contains(extension);
}
