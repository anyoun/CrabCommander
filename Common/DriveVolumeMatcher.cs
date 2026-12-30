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
/// Shared longest-prefix volume/drive matching helpers used by both
/// <see cref="LocalFileProvider"/> / mock providers and <c>DrivePickerViewModel</c>.
/// </summary>
public static class DriveVolumeMatcher
{
	public static int FindLongestPrefixIndex<T>(
		string? path,
		IReadOnlyList<T> items,
		Func<T, string?> rootPathSelector,
		Func<T, bool>? predicate = null)
	{
		ArgumentNullException.ThrowIfNull(items);
		ArgumentNullException.ThrowIfNull(rootPathSelector);

		if (string.IsNullOrWhiteSpace(path) || items.Count == 0)
		{
			return -1;
		}

		var normalizedPath = NormalizeForPrefixMatch(path);
		var bestIndex = -1;
		var bestLength = -1;

		for (var i = 0; i < items.Count; i++)
		{
			var item = items[i];
			if (predicate is not null && !predicate(item))
			{
				continue;
			}

			var root = rootPathSelector(item);
			if (string.IsNullOrWhiteSpace(root))
			{
				continue;
			}

			var normalizedRoot = NormalizeForPrefixMatch(root);
			var comparison = FileSystemPath.IsWindowsPath(root) || FileSystemPath.IsWindowsPath(path)
				? StringComparison.OrdinalIgnoreCase
				: StringComparison.Ordinal;

			if (!IsPathUnderRoot(normalizedPath, normalizedRoot, comparison))
			{
				continue;
			}

			if (normalizedRoot.Length > bestLength)
			{
				bestLength = normalizedRoot.Length;
				bestIndex = i;
			}
		}

		return bestIndex;
	}

	public static int FindLongestPrefixIndex(string? path, IReadOnlyList<DriveVolume> drives) =>
		FindLongestPrefixIndex(path, drives, static d => d.RootPath);

	public static VolumeSpaceInfo? ResolveVolumeSpaceFromDrives(string? path, IEnumerable<DriveVolume> drives)
	{
		ArgumentNullException.ThrowIfNull(drives);

		if (string.IsNullOrWhiteSpace(path))
		{
			return null;
		}

		var list = drives as IReadOnlyList<DriveVolume> ?? [.. drives];
		var index = FindLongestPrefixIndex(
			path,
			list,
			static d => d.RootPath,
			static d => d.IsReady && d.TotalBytes is > 0 && d.FreeBytes is >= 0);

		if (index < 0)
		{
			return null;
		}

		var bestDrive = list[index];
		var total = bestDrive.TotalBytes!.Value;
		var free = Math.Min(bestDrive.FreeBytes!.Value, total);
		return new VolumeSpaceInfo(bestDrive.RootPath, total, free);
	}

	public static string NormalizeForPrefixMatch(string path)
	{
		var trimmed = path.Trim();
		if (FileSystemPath.IsComputerRoot(trimmed))
		{
			return FileSystemPath.ComputerRootPath;
		}

		if (trimmed == "/" || trimmed == "\\")
		{
			return "/";
		}

		var replaced = trimmed.Replace('\\', '/');
		if (replaced.Length == 2 && char.IsAsciiLetter(replaced[0]) && replaced[1] == ':')
		{
			return replaced + "/";
		}

		if (replaced.Length == 3 && char.IsAsciiLetter(replaced[0]) && replaced[1] == ':' && replaced[2] == '/')
		{
			return replaced;
		}

		var result = replaced.TrimEnd('/');
		return result.Length == 0 ? "/" : result;
	}

	public static bool IsPathUnderRoot(string normalizedPath, string normalizedRoot, StringComparison comparison)
	{
		if (normalizedRoot == "/")
		{
			return normalizedPath.StartsWith("/", StringComparison.Ordinal)
				&& !normalizedPath.StartsWith("//", StringComparison.Ordinal);
		}

		if (normalizedRoot.Length == 3 && char.IsAsciiLetter(normalizedRoot[0]) && normalizedRoot[1] == ':' && normalizedRoot[2] == '/')
		{
			return normalizedPath.Equals(normalizedRoot, comparison)
				|| normalizedPath.StartsWith(normalizedRoot, comparison);
		}

		return normalizedPath.Equals(normalizedRoot, comparison)
			|| normalizedPath.StartsWith(normalizedRoot + "/", comparison);
	}
}
