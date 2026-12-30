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
using System.Globalization;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using CrabCommander.Common;
using CrabCommander.Common.Settings;

namespace CrabCommander.UI.Views.Layouts;

/// <summary>
/// Responsive, virtualized thumbnail grid layout supporting both <c>Names Below</c> and
/// <c>Names Overlay</c> borderless frameless tiles with tight 2px gutters.
/// </summary>
public sealed class ThumbnailGridLayout : IFileListLayout
{
    public const double TileGutter = 2.0;
    public const double OuterPadding = 2.0;
    public const double TileInnerPadding = 0.0;
    private const double CursorCornerRadius = 2.0;

    private readonly bool _overlayLabels;

    public ThumbnailGridLayout(bool overlayLabels)
    {
        _overlayLabels = overlayLabels;
    }

    public bool OverlayLabels => _overlayLabels;

    public readonly record struct GridMetrics(
        int Columns,
        double CellWidth,
        double CellHeight,
        double MediaHeight,
        double LabelHeight,
        double LabelFontSize,
        int BucketSize);

    public GridMetrics ComputeMetrics(double viewportWidth, FileListPalette palette, int thumbnailSize)
    {
        var bucket = PaneViewModeCodec.QuantizeThumbnailSize(thumbnailSize);
        var labelFontSize = bucket <= 64
            ? Math.Max(10.0, palette.FontSize - 1.5)
            : Math.Min(12.5, palette.FontSize);
        var lineHeight = MeasureSingleLineHeight(palette.TextTypeface, labelFontSize);
        var labelHeight = _overlayLabels
            ? Math.Ceiling(lineHeight * 2.0) + 3.0
            : Math.Ceiling(lineHeight) + 2.0;

        var minCellWidth = bucket + TileInnerPadding * 2.0;
        var effectiveWidth = double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0
            ? minCellWidth * 3 + TileGutter * 2 + OuterPadding * 2
            : viewportWidth;
        var availWidth = Math.Max(minCellWidth, effectiveWidth - OuterPadding * 2.0);
        var columns = Math.Max(1, (int)Math.Floor((availWidth + TileGutter) / (minCellWidth + TileGutter)));
        var cellWidth = Math.Max(minCellWidth, (availWidth - (columns - 1) * TileGutter) / columns);

        var mediaHeight = Math.Round(Math.Min(cellWidth, bucket * 1.35));
        var cellHeight = _overlayLabels
            ? mediaHeight + TileInnerPadding * 2.0
            : mediaHeight + labelHeight + TileInnerPadding * 2.0 + 1.0;

        return new GridMetrics(columns, cellWidth, cellHeight, mediaHeight, labelHeight, labelFontSize, bucket);
    }

    public Size Measure(int itemCount, Size availableSize, FileListPalette palette, int thumbnailSize) =>
        ComputeExtent(itemCount, availableSize.Width, palette, thumbnailSize);

    public Size ComputeExtent(int itemCount, double viewportWidth, FileListPalette palette, int thumbnailSize)
    {
        var m = ComputeMetrics(viewportWidth, palette, thumbnailSize);
        var rows = itemCount <= 0 ? 0 : (itemCount + m.Columns - 1) / m.Columns;
        var totalHeight = rows <= 0
            ? 0
            : OuterPadding * 2.0 + rows * m.CellHeight + (rows - 1) * TileGutter;
        var totalWidth = double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) ? 0 : Math.Max(0, viewportWidth);
        return new Size(totalWidth, totalHeight);
    }

    public Rect GetItemBounds(int index, int itemCount, double viewportWidth, FileListPalette palette, int thumbnailSize)
    {
        if (index < 0 || index >= itemCount)
        {
            return default;
        }

        var m = ComputeMetrics(viewportWidth, palette, thumbnailSize);
        var row = index / m.Columns;
        var col = index % m.Columns;
        var x = OuterPadding + col * (m.CellWidth + TileGutter);
        var y = OuterPadding + row * (m.CellHeight + TileGutter);
        return new Rect(x, y, m.CellWidth, m.CellHeight);
    }

    public int? HitTest(Point point, int itemCount, double viewportWidth, FileListPalette palette, int thumbnailSize)
    {
        if (itemCount <= 0 || point.X < OuterPadding || point.Y < OuterPadding)
        {
            return null;
        }

        var m = ComputeMetrics(viewportWidth, palette, thumbnailSize);
        var colPitch = m.CellWidth + TileGutter;
        var rowPitch = m.CellHeight + TileGutter;

        var relX = point.X - OuterPadding;
        var relY = point.Y - OuterPadding;
        var col = (int)Math.Floor(relX / colPitch);
        var row = (int)Math.Floor(relY / rowPitch);
        if (col < 0 || col >= m.Columns || row < 0)
        {
            return null;
        }

        // Reject hits that fall inside the 2px gutter between tiles.
        if (relX - col * colPitch > m.CellWidth || relY - row * rowPitch > m.CellHeight)
        {
            return null;
        }

        var index = row * m.Columns + col;
        return index >= 0 && index < itemCount ? index : null;
    }

    public int? MoveCursor(
        int currentIndex,
        Key key,
        int itemCount,
        double viewportWidth,
        double viewportHeight,
        FileListPalette palette,
        int thumbnailSize)
    {
        if (itemCount <= 0)
        {
            return null;
        }

        var m = ComputeMetrics(viewportWidth, palette, thumbnailSize);
        var rowPitch = Math.Max(1.0, m.CellHeight + TileGutter);
        var visibleRows = Math.Max(1, (int)Math.Floor(Math.Max(rowPitch, viewportHeight) / rowPitch));
        var current = Math.Clamp(currentIndex, 0, itemCount - 1);

        return key switch
        {
            Key.Left => current > 0 ? current - 1 : current,
            Key.Right => current < itemCount - 1 ? current + 1 : current,
            Key.Up => current - m.Columns >= 0 ? current - m.Columns : current,
            Key.Down => current + m.Columns < itemCount ? current + m.Columns : current,
            Key.Home => 0,
            Key.End => itemCount - 1,
            Key.PageUp => Math.Max(0, current - visibleRows * m.Columns),
            Key.PageDown => Math.Min(itemCount - 1, current + visibleRows * m.Columns),
            _ => null,
        };
    }

    public void Render(DrawingContext context, FileListRenderContext renderContext)
    {
        var items = renderContext.Items;
        var palette = renderContext.Palette;
        if (items.Count == 0)
        {
            return;
        }

        var fullBounds = new Rect(new Point(0, 0), renderContext.Bounds.Size);
        context.FillRectangle(palette.BackgroundBrush, fullBounds);

        var m = ComputeMetrics(renderContext.Bounds.Width, palette, renderContext.ThumbnailSize);
        var rowPitch = m.CellHeight + TileGutter;
        var totalRows = (items.Count + m.Columns - 1) / m.Columns;
        var visible = renderContext.VisibleBounds;

        var firstRow = Math.Max(0, (int)Math.Floor((visible.Y - OuterPadding) / rowPitch));
        var lastRow = Math.Min(totalRows - 1, (int)Math.Ceiling((visible.Bottom - OuterPadding) / rowPitch));
        if (firstRow > lastRow)
        {
            return;
        }

        var firstVisible = Math.Clamp(firstRow * m.Columns, 0, items.Count - 1);
        var lastVisible = Math.Clamp((lastRow + 1) * m.Columns - 1, firstVisible, items.Count - 1);
        var requestBucket = PaneViewModeCodec.ResolveRequestBucketSize(m.BucketSize, renderContext.RenderScaling);

        renderContext.ThumbnailLoader?.RequestVisibleAndPrefetch(
            items,
            firstVisible,
            lastVisible,
            prefetchMargin: m.Columns * 2,
            requestBucket);

        var defaultTextBrush = palette.DefaultTextBrush;

        for (var index = firstVisible; index <= lastVisible; index++)
        {
            var row = index / m.Columns;
            var col = index % m.Columns;
            var rawX = OuterPadding + col * (m.CellWidth + TileGutter);
            var tileX = Math.Round(rawX);
            var tileRight = Math.Round(rawX + m.CellWidth);
            var tileY = Math.Round(OuterPadding + row * rowPitch);
            var tileRect = new Rect(
                tileX,
                tileY,
                Math.Max(1.0, tileRight - tileX),
                Math.Round(m.CellHeight));

            if (!tileRect.Intersects(visible))
            {
                continue;
            }

            var item = items[index];
            var isCursor = index == renderContext.CursorIndex;
            var isSelected = renderContext.IsItemSelected(index);
            var isCut = renderContext.IsItemCut?.Invoke(item) == true;
            var matched = renderContext.GetMatchedIndices(item);
            var textBrush = isSelected ? palette.SelectedForegroundBrush : defaultTextBrush;

            using (context.PushClip(tileRect))
            {
                if (isCursor)
                {
                    FileListRenderPrimitives.DrawCursorBackground(context, tileRect, palette, CursorCornerRadius);
                }

                var mediaBox = new Rect(
                    tileRect.X + TileInnerPadding,
                    tileRect.Y + TileInnerPadding,
                    Math.Max(1, tileRect.Width - TileInnerPadding * 2),
                    Math.Max(1, m.MediaHeight));

                var hasThumb = false;
                var isLoading = false;
                Rect fittedRect = default;
                CrabCommander.UI.Preview.BitmapL1Cache.BitmapLease? lease = null;
                if (renderContext.ThumbnailLoader is { } loader)
                {
                    hasThumb = loader.TryAcquireThumbnail(item, requestBucket, out lease, out isLoading);
                }

                using (lease)
                {
                    using (isCut ? context.PushOpacity(0.45) : default)
                    {
                        var isVideo = item.Category == FileTypeCategory.Video;
                        var isPdf = string.Equals(item.Extension, "pdf", StringComparison.OrdinalIgnoreCase);

                        if (hasThumb && lease is not null)
                        {
                            fittedRect = FileListRenderPrimitives.DrawAspectFitThumbnail(
                                context,
                                mediaBox,
                                lease.Bitmap,
                                palette.ThumbnailHairlinePen,
                                alignBottom: false);

                            if (isVideo || isPdf)
                            {
                                FileListRenderPrimitives.DrawMediaCornerBadge(
                                    context,
                                    fittedRect,
                                    isVideo,
                                    anchorTopRight: _overlayLabels,
                                    palette);
                            }
                        }
                        else
                        {
                            // In overlay mode, reserve only a slim bottom clearance so non-media glyphs stay
                            // visually centered while still clearing the single-line bottom caption.
                            var overlayBottomReserve = _overlayLabels
                                ? Math.Min(Math.Round(m.LabelFontSize * 0.95), mediaBox.Height * 0.12)
                                : 0.0;
                            var glyphBox = new Rect(
                                mediaBox.X,
                                mediaBox.Y,
                                mediaBox.Width,
                                Math.Max(16, mediaBox.Height - overlayBottomReserve));
                            var glyphSize = Math.Clamp(Math.Min(glyphBox.Width, glyphBox.Height) * 0.56, 28, 280);
                            var iconBrush = isSelected ? textBrush : palette.IconBrush(item.Category, textBrush);

                            if (isLoading)
                            {
                                FileListRenderPrimitives.DrawLoadingPlaceholder(
                                    context,
                                    glyphBox,
                                    palette,
                                    item.Icon,
                                    glyphSize * 0.62);
                            }
                            else
                            {
                                FileListRenderPrimitives.DrawCenteredCategoryGlyph(
                                    context,
                                    glyphBox,
                                    item.Icon,
                                    palette.FaTypeface,
                                    glyphSize,
                                    iconBrush);
                            }
                        }

                        if (isSelected)
                        {
                            FileListRenderPrimitives.DrawSelectionCheckBadge(
                                context,
                                new Point(tileRect.X + 4, tileRect.Y + 4),
                                palette);
                        }

                        if (_overlayLabels)
                        {
                            var labelBox = hasThumb
                                ? new Rect(
                                    tileRect.X,
                                    Math.Max(tileRect.Y, fittedRect.Bottom - Math.Min(m.LabelHeight, fittedRect.Height)),
                                    tileRect.Width,
                                    Math.Min(m.LabelHeight, fittedRect.Height))
                                : new Rect(
                                    tileRect.X + 1,
                                    Math.Max(tileRect.Y, tileRect.Bottom - TileInnerPadding - m.LabelHeight),
                                    Math.Max(1, tileRect.Width - 2),
                                    m.LabelHeight);
                            var labelTextBrush = hasThumb ? palette.OverlayTextBrush : textBrush;
                            var scrimBrush = hasThumb ? palette.OverlayScrimBrush : null;

                            FileListRenderPrimitives.DrawWrappedCenteredLabel(
                                context,
                                labelBox,
                                item.Name,
                                matched,
                                palette.TextTypeface,
                                m.LabelFontSize,
                                labelTextBrush,
                                palette.MatchHighlightBrush,
                                maxLines: 2,
                                scrimBrush: scrimBrush,
                                anchorBottom: true,
                                minScrimWidth: hasThumb ? fittedRect.Width : null);
                        }
                        else
                        {
                            var labelBox = new Rect(
                                tileRect.X + 1,
                                mediaBox.Bottom + 1,
                                Math.Max(1, tileRect.Width - 2),
                                m.LabelHeight);

                            FileListRenderPrimitives.DrawWrappedCenteredLabel(
                                context,
                                labelBox,
                                item.Name,
                                matched,
                                palette.TextTypeface,
                                m.LabelFontSize,
                                textBrush,
                                palette.MatchHighlightBrush,
                                maxLines: 1,
                                scrimBrush: null,
                                anchorBottom: false);
                        }
                    }

                    if (isCursor)
                    {
                        FileListRenderPrimitives.DrawCursorOutline(context, tileRect.Deflate(0.5), palette, CursorCornerRadius);
                    }
                }
            }
        }

        if (renderContext.IsLoading)
        {
            context.FillRectangle(palette.LoadingOverlayBrush, fullBounds);
        }
    }

    private static double MeasureSingleLineHeight(Typeface typeface, double fontSize)
    {
        if (Application.Current is null)
        {
            return fontSize * 1.35;
        }

        try
        {
            return new FormattedText(
                "Agjpqy",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                Brushes.Black).Height;
        }
        catch (InvalidOperationException)
        {
            return fontSize * 1.35;
        }
    }
}
