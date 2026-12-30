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
using System.Globalization;

namespace CrabCommander.Common;

/// <summary>One batched delete or move-to-Trash operation.</summary>
public sealed class DeleteRequest
{
	public required IReadOnlyList<string> FullPaths { get; init; }

	/// <summary>
	/// When <c>true</c>, move targets to the OS Trash / Recycle Bin if supported by the provider;
	/// when <c>false</c>, delete permanently.
	/// </summary>
	public bool UseTrash { get; init; }
}

/// <summary>Live progress report emitted while deleting or trashing items.</summary>
public sealed class DeleteProgress
{
	public string CurrentPath { get; init; } = string.Empty;

	public int ItemsDone { get; init; }

	public int ItemsTotal { get; init; }

	public bool Completed { get; init; }

	public int Percent => ItemsTotal <= 0 ? 0 : (int)Math.Clamp(ItemsDone * 100L / ItemsTotal, 0, 100);
}

/// <summary>One item that failed to delete or move to Trash, keeping the OS reason intact.</summary>
public sealed record DeleteFailure(string Path, string Message);

/// <summary>Final outcome of a delete or move-to-Trash batch.</summary>
public sealed class DeleteResult
{
	public int FilesDeleted { get; init; }

	public int DirectoriesDeleted { get; init; }

	public long BytesDeleted { get; init; }

	public int ItemsTotal { get; init; }

	public bool Cancelled { get; init; }

	public bool UsedTrash { get; init; }

	public IReadOnlyList<DeleteFailure> Failures { get; init; } = Array.Empty<DeleteFailure>();

	/// <summary>Top-level requested paths that were completely removed or moved to Trash.</summary>
	public IReadOnlyList<string> DeletedRootPaths { get; init; } = Array.Empty<string>();

	public bool Failed => Failures.Count > 0;
}

/// <summary>Recursive item and byte count snapshot emitted while sizing directories.</summary>
public sealed record TreeSizeSummary(
	int FilesCount,
	int DirectoriesCount,
	long TotalBytes,
	bool Completed,
	int InaccessibleCount = 0);

/// <summary>Formats byte sizes consistently across Common and UI.</summary>
public static class ByteSizeFormatter
{
	private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

	public static string Format(long bytes)
	{
		if (bytes < 0)
		{
			bytes = 0;
		}

		double value = bytes;
		var unit = 0;
		while (value >= 1024 && unit < Units.Length - 1)
		{
			value /= 1024;
			unit++;
		}

		return unit == 0
			? $"{bytes} B"
			: string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {Units[unit]}");
	}
}
