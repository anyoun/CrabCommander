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
/// One persisted tab inside a pane, scoped by <see cref="ServerKey"/> and <see cref="PaneSide"/>
/// in the settings database (schema version 4).
/// </summary>
public class PaneTabEntry
{
    public int Id { get; set; }

    public string ServerKey { get; set; } = string.Empty;

    /// <summary><c>"left"</c> or <c>"right"</c>.</summary>
    public string PaneSide { get; set; } = string.Empty;

    /// <summary>Zero-based tab order within the pane.</summary>
    public int SortOrder { get; set; }

    public string Path { get; set; } = string.Empty;

    public bool IsActive { get; set; }

    /// <summary>Whether this side's pane was the active/focused pane in the window.</summary>
    public bool IsFocusedPane { get; set; }

    /// <summary>Column id sorted in this tab, or empty when using the provider's order.</summary>
    public string SortColumn { get; set; } = string.Empty;

    /// <summary>True when <see cref="SortColumn"/> is sorted descending.</summary>
    public bool SortDescending { get; set; }

    /// <summary>Persisted view mode (<c>details</c>, <c>thumbnails</c>, or <c>thumbnails-overlay</c>).</summary>
    public string ViewMode { get; set; } = string.Empty;

    /// <summary>Persisted thumbnail bucket size in pixels (64, 128, 256, or 512).</summary>
    public int ThumbnailSize { get; set; } = PaneViewModeCodec.DefaultThumbnailSize;

    /// <summary>True when the tab is pinned to the left side of the tab strip.</summary>
    public bool IsPinned { get; set; }
}
