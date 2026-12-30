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
using System.Text.RegularExpressions;

namespace CrabCommander.Common;

/// <summary>
/// Validation and unique-name generation rules shared across single-entry operations such as
/// creating a new folder (F7) and renaming an entry.
/// </summary>
public static partial class FileNameRules
{
	public const string DefaultNewFolderName = "New folder";

	private static readonly char[] WindowsForbiddenChars = ['<', '>', ':', '"', '|', '?', '*'];

	private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
	{
		"CON", "PRN", "AUX", "NUL",
		"COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
		"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
	};

	[GeneratedRegex(@"^(?<stem>.+?)\s+\((?<num>\d+)\)$", RegexOptions.CultureInvariant)]
	private static partial Regex NumberedSuffixRegex();

	/// <summary>
	/// Validates a single directory or file entry name before invoking a provider.
	/// Returns a user-facing error message, or <c>null</c> when the name is valid.
	/// </summary>
	public static string? ValidateEntryName(string? name, bool isWindows)
	{
		if (string.IsNullOrWhiteSpace(name))
		{
			return "Name cannot be empty.";
		}

		if (name is "." or "..")
		{
			return "'.' and '..' are reserved names.";
		}

		if (name.Contains('/') || name.Contains('\\'))
		{
			return "Name cannot contain path separators ('/' or '\\').";
		}

		if (name.Contains('\0'))
		{
			return "Name contains an invalid control character.";
		}

		foreach (var ch in name)
		{
			if (ch < 0x20)
			{
				return "Name contains an invalid control character.";
			}
		}

		if (isWindows)
		{
			foreach (var ch in name)
			{
				if (Array.IndexOf(WindowsForbiddenChars, ch) >= 0)
				{
					return "Name contains characters not allowed on Windows (< > : \" | ? *).";
				}
			}

			if (name[^1] is ' ' or '.')
			{
				return "Name cannot end with a space or period on Windows.";
			}

			var dotIndex = name.IndexOf('.');
			var stem = (dotIndex >= 0 ? name[..dotIndex] : name).TrimEnd(' ');
			if (WindowsReservedNames.Contains(stem))
			{
				return $"'{name}' is a reserved name on Windows.";
			}
		}

		return null;
	}

	/// <summary>
	/// Suggests a unique folder name based on the item under the cursor (if any), falling back to
	/// <see cref="DefaultNewFolderName"/> when nothing or <c>".."</c> is focused.
	/// </summary>
	public static string MakeUniqueFolderName(
		string? cursorItemName,
		bool cursorIsDirectory,
		Func<string, bool> taken,
		bool isWindows = false)
	{
		ArgumentNullException.ThrowIfNull(taken);

		string baseName;
		if (string.IsNullOrWhiteSpace(cursorItemName) || cursorItemName is "." or "..")
		{
			baseName = DefaultNewFolderName;
		}
		else if (cursorIsDirectory)
		{
			baseName = cursorItemName;
		}
		else
		{
			var withoutExt = Path.GetFileNameWithoutExtension(cursorItemName);
			baseName = string.IsNullOrWhiteSpace(withoutExt) ? cursorItemName : withoutExt;
		}

		if (ValidateEntryName(baseName, isWindows) is not null)
		{
			baseName = DefaultNewFolderName;
		}

		return MakeUniqueFolderName(baseName, taken);
	}

	/// <summary>
	/// Returns <paramref name="baseName"/> if untaken, otherwise appends or increments a <c> (N)</c>
	/// suffix starting at <c>2</c> (or <c>N + 1</c> if <paramref name="baseName"/> already ends with
	/// <c> (N)</c>).
	/// </summary>
	public static string MakeUniqueFolderName(string baseName, Func<string, bool> taken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(baseName);
		ArgumentNullException.ThrowIfNull(taken);

		if (!taken(baseName))
		{
			return baseName;
		}

		var stem = baseName;
		long startIndex = 2;

		var match = NumberedSuffixRegex().Match(baseName);
		if (match.Success
			&& !string.IsNullOrWhiteSpace(match.Groups["stem"].Value)
			&& long.TryParse(match.Groups["num"].Value, out var parsed)
			&& parsed >= 1
			&& parsed < long.MaxValue)
		{
			stem = match.Groups["stem"].Value;
			startIndex = parsed + 1;
		}

		for (var index = startIndex; ; index++)
		{
			var candidate = $"{stem} ({index})";
			if (!taken(candidate))
			{
				return candidate;
			}
		}
	}

	/// <summary>
	/// Returns the number of leading characters to pre-select when renaming <paramref name="name"/>:
	/// the stem before the final extension for regular files (e.g. <c>"report"</c> in
	/// <c>"report.txt"</c>), and the full name for folders, extensionless files, and dotfiles.
	/// </summary>
	public static int GetStemSelectionLength(string? name, bool isDirectory)
	{
		if (string.IsNullOrEmpty(name))
		{
			return 0;
		}

		if (isDirectory || name.StartsWith('.'))
		{
			return name.Length;
		}

		var lastDot = name.LastIndexOf('.');
		if (lastDot <= 0 || lastDot == name.Length - 1)
		{
			return name.Length;
		}

		return lastDot;
	}
}
