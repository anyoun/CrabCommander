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
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using CrabCommander.UI.Models;
using CrabCommander.UI.Preview;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views.Layouts;

/// <summary>
/// Immutable per-frame context passed into <see cref="IFileListLayout.Render"/>.
/// </summary>
public sealed record FileListRenderContext(
    IReadOnlyList<FileViewModel> Items,
    Rect Bounds,
    Rect VisibleBounds,
    int CursorIndex,
    Func<int, bool> IsItemSelected,
    Func<FileViewModel, IReadOnlyList<int>?> GetMatchedIndices,
    FileListPalette Palette,
    IReadOnlyList<FileColumnDefinition> Columns,
    Action<double, double[]?, bool> UpdateResolvedColumns,
    Func<IReadOnlyList<ResolvedFileColumn>> GetResolvedColumns,
    ThumbnailGridLoader? ThumbnailLoader,
    int ThumbnailSize,
    bool IsLoading,
    double RenderScaling = 1.0,
    Func<FileViewModel, bool>? IsItemCut = null);

/// <summary>
/// Pluggable layout and rendering strategy for <see cref="CustomFilesView"/> (Details table,
/// Thumbnail Grid with names below, Thumbnail Grid with names overlaid, etc.).
/// </summary>
public interface IFileListLayout
{
    Size Measure(int itemCount, Size availableSize, FileListPalette palette, int thumbnailSize);

    Size ComputeExtent(int itemCount, double viewportWidth, FileListPalette palette, int thumbnailSize);

    int? HitTest(Point point, int itemCount, double viewportWidth, FileListPalette palette, int thumbnailSize);

    Rect GetItemBounds(int index, int itemCount, double viewportWidth, FileListPalette palette, int thumbnailSize);

    /// <summary>
    /// Computes the next cursor index for <paramref name="key"/>, or returns <c>null</c> if the key
    /// is not handled as navigation by this layout (e.g., Left/Right in Details mode).
    /// </summary>
    int? MoveCursor(
        int currentIndex,
        Key key,
        int itemCount,
        double viewportWidth,
        double viewportHeight,
        FileListPalette palette,
        int thumbnailSize);

    void Render(DrawingContext context, FileListRenderContext renderContext);
}
