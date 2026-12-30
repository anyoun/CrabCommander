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

namespace CrabCommander.Common.Settings;

/// <summary>Stable identifiers for built-in file list columns, also used as persistence keys.</summary>
public static class FileColumnIds
{
    public const string Name = "name";
    public const string Location = "location";
    public const string Hits = "hits";
    public const string Size = "size";
    public const string Modified = "modified";
    public const string Extension = "extension";
    public const string Type = "type";
    public const string FileSystem = "filesystem";
    public const string FreeSpace = "freeSpace";
    public const string TotalSize = "totalSize";
}

/// <summary>Sort direction for a pane tab's active column sort.</summary>
public enum SortDirection
{
    Ascending = 0,
    Descending = 1,
}

/// <summary>Immutable per-tab sort state identifying which column is sorted and in which direction.</summary>
public sealed record TabSortSpec(string ColumnId, SortDirection Direction)
{
    /// <summary>Unsorted state — entries appear in the order returned by the file provider.</summary>
    public static TabSortSpec None { get; } = new(string.Empty, SortDirection.Ascending);

    public bool IsSorted => !string.IsNullOrWhiteSpace(ColumnId);

    /// <summary>Reconstructs a <see cref="TabSortSpec"/> from persisted SQLite column fields.</summary>
    public static TabSortSpec FromPersisted(string? columnId, bool descending) =>
        string.IsNullOrWhiteSpace(columnId)
            ? None
            : new(columnId.Trim(), descending ? SortDirection.Descending : SortDirection.Ascending);
}
