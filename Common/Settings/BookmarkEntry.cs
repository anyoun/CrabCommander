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

/// <summary>
/// Distinguishes folder bookmarks from saved search bookmarks in the <c>Bookmarks</c> table
/// (added in schema version 18).
/// </summary>
public enum BookmarkKind
{
    Directory = 0,
    SavedSearch = 1,
}

/// <summary>
/// One persisted directory or saved-search bookmark scoped by <see cref="ServerKey"/> in the
/// settings database (schema version 6; extended in schema version 18).
/// </summary>
public class BookmarkEntry
{
    public int Id { get; set; }

    public string ServerKey { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    /// <summary>Zero-based display order within this server's bookmark list.</summary>
    public int SortOrder { get; set; }

    /// <summary>Whether this entry targets a folder or a saved search (schema version 18).</summary>
    public BookmarkKind BookmarkKind { get; set; } = BookmarkKind.Directory;

    /// <summary>Serialized saved-search payload JSON when <see cref="BookmarkKind"/> is <see cref="BookmarkKind.SavedSearch"/>.</summary>
    public string? SerializedSearchJson { get; set; }
}
