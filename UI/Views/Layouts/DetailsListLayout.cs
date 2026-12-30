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
using System.Linq;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using CrabCommander.Common.Search;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views.Layouts;

/// <summary>
/// Classic Norton/Total Commander multi-column details row layout for <see cref="CustomFilesView"/>.
/// </summary>
public sealed class DetailsListLayout : IFileListLayout
{
    public const double ChevronSlotWidth = 14.0;
    private static readonly Typeface MonospaceTypeface = new(
        CustomFilesView.ResolveFontFamily("Fira Code"),
        FontStyle.Normal,
        FontWeight.Normal,
        FontStretch.Normal);

    public static bool TryGetChevronBounds(
        int rowIndex,
        IReadOnlyList<ResolvedFileColumn> resolvedColumns,
        IReadOnlyList<FileColumnDefinition> columns,
        int rowHeight,
        out Rect bounds)
    {
        bounds = default;
        if (rowIndex < 0 || rowHeight <= 0)
        {
            return false;
        }

        var primaryIndex = FindPrimaryNameColumnIndex(columns);
        if (primaryIndex < 0 || primaryIndex >= resolvedColumns.Count)
        {
            return false;
        }

        var span = resolvedColumns[primaryIndex];
        if (span.Width <= 4)
        {
            return false;
        }

        bounds = new Rect(span.X, rowIndex * rowHeight, Math.Min(span.Width, ChevronSlotWidth + 4), rowHeight);
        return true;
    }
    public Size Measure(int itemCount, Size availableSize, FileListPalette palette, int thumbnailSize) =>
        new(availableSize.Width, itemCount * Math.Max(1, palette.RowHeight));

    public Size ComputeExtent(int itemCount, double viewportWidth, FileListPalette palette, int thumbnailSize) =>
        new(viewportWidth, itemCount * Math.Max(1, palette.RowHeight));

    public int? HitTest(Point point, int itemCount, double viewportWidth, FileListPalette palette, int thumbnailSize)
    {
        if (palette.RowHeight <= 0 || itemCount <= 0 || point.Y < 0)
        {
            return null;
        }

        var row = (int)(point.Y / palette.RowHeight);
        return row >= 0 && row < itemCount ? row : null;
    }

    public Rect GetItemBounds(int index, int itemCount, double viewportWidth, FileListPalette palette, int thumbnailSize)
    {
        if (index < 0 || index >= itemCount)
        {
            return default;
        }

        var rowHeight = Math.Max(1, palette.RowHeight);
        return new Rect(0, index * rowHeight, Math.Max(0, viewportWidth), rowHeight);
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

        var rowHeight = Math.Max(1, palette.RowHeight);
        var pageRows = Math.Max(1, (int)Math.Floor(Math.Max(rowHeight, viewportHeight) / rowHeight));
        var current = Math.Clamp(currentIndex, 0, itemCount - 1);

        return key switch
        {
            Key.Up => current > 0 ? current - 1 : current,
            Key.Down => current < itemCount - 1 ? current + 1 : current,
            Key.Home => 0,
            Key.End => itemCount - 1,
            Key.PageUp => Math.Max(0, current - pageRows),
            Key.PageDown => Math.Min(itemCount - 1, current + pageRows),
            _ => null,
        };
    }

    public void Render(DrawingContext context, FileListRenderContext renderContext)
    {
        var items = renderContext.Items;
        var palette = renderContext.Palette;
        if (items.Count == 0)
        {
            renderContext.UpdateResolvedColumns(renderContext.Bounds.Width, null, true);
            return;
        }

        var columns = renderContext.Columns.Count > 0 ? renderContext.Columns : FileColumns.DefaultColumns;
        var primaryNameIndex = FindPrimaryNameColumnIndex(columns);
        var fullBounds = new Rect(new Point(0, 0), renderContext.Bounds.Size);
        var visibleBounds = renderContext.VisibleBounds;

        context.FillRectangle(palette.BackgroundBrush, fullBounds);

        var rowHeight = Math.Max(1, palette.RowHeight);
        var firstRow = Math.Max(0, (int)Math.Floor(visibleBounds.Y / rowHeight));
        var lastRow = Math.Min(items.Count - 1, (int)Math.Ceiling(visibleBounds.Bottom / rowHeight));
        if (firstRow > lastRow)
        {
            return;
        }

        var defaultTextBrush = palette.DefaultTextBrush;
        var rowsToDraw = new List<RowDrawInfo>(lastRow - firstRow + 1);

        for (var rowIndex = firstRow; rowIndex <= lastRow; rowIndex++)
        {
            var rowBounds = new Rect(0, rowIndex * rowHeight, renderContext.Bounds.Width, rowHeight);
            if (!rowBounds.Intersects(visibleBounds))
            {
                continue;
            }

            var f = items[rowIndex];
            var isCursor = rowIndex == renderContext.CursorIndex;
            var isRowSelected = renderContext.IsItemSelected(rowIndex);
            var textBrush = isRowSelected ? palette.SelectedForegroundBrush : defaultTextBrush;

            if (f is SearchMatchLineFileViewModel matchLine)
            {
                rowsToDraw.Add(new RowDrawInfo(
                    rowBounds,
                    matchLine.LineText,
                    Array.Empty<FormattedText>(),
                    null,
                    isRowSelected,
                    isCursor,
                    renderContext.IsItemCut?.Invoke(f) == true,
                    textBrush,
                    null,
                    IsGroupedContentRow: false,
                    IsExpanded: false,
                    IsMatchLine: true,
                    MatchLine: matchLine));
                continue;
            }

            if (f is SearchMoreMatchesRowViewModel moreMatches)
            {
                rowsToDraw.Add(new RowDrawInfo(
                    rowBounds,
                    moreMatches.DisplayText,
                    Array.Empty<FormattedText>(),
                    null,
                    isRowSelected,
                    isCursor,
                    false,
                    palette.InactiveTextBrush,
                    null,
                    IsGroupedContentRow: false,
                    IsExpanded: false,
                    IsMatchLine: false,
                    MatchLine: null,
                    IsMoreMatchesRow: true));
                continue;
            }

            var sr = f as SearchResultFileViewModel;
            var iconBrush = isRowSelected || f is DriveFileViewModel ? textBrush : palette.IconBrush(f.Category, textBrush);
            var matchedIndices = renderContext.GetMatchedIndices(f)
                ?? (sr?.SearchMatchedIndices is { Count: > 0 } ? sr.SearchMatchedIndices : null);
            var nameRuns = FileListRenderPrimitives.BuildNameRuns(f.Name, matchedIndices);
            var cells = new FormattedText[columns.Count];
            for (var c = 0; c < columns.Count; c++)
            {
                cells[c] = new FormattedText(
                    columns[c].FormatCell(f),
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    palette.TextTypeface,
                    palette.FontSize,
                    textBrush);
            }

            rowsToDraw.Add(new RowDrawInfo(
                rowBounds,
                f.Name,
                cells,
                new FormattedText(
                    f.Icon,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    palette.FaTypeface,
                    palette.FontSize,
                    iconBrush),
                isRowSelected,
                isCursor,
                renderContext.IsItemCut?.Invoke(f) == true,
                textBrush,
                nameRuns,
                IsGroupedContentRow: sr?.IsGroupedContentRow == true,
                IsExpanded: sr?.IsExpanded == true,
                IsMatchLine: false,
                MatchLine: null));
        }

        if (rowsToDraw.Count == 0)
        {
            return;
        }

        var maxCellWidths = new double[columns.Count];
        for (var c = 0; c < columns.Count; c++)
        {
            double max = 0;
            foreach (var row in rowsToDraw)
            {
                if (row.IsMatchLine || row.IsMoreMatchesRow)
                {
                    continue;
                }

                if (row.Cells[c].Width > max)
                {
                    max = row.Cells[c].Width;
                }
            }

            maxCellWidths[c] = max;
        }

        double iconColumnWidth = 0;
        foreach (var row in rowsToDraw)
        {
            if (!row.IsMatchLine && !row.IsMoreMatchesRow && row.Icon is not null && row.Icon.Width > iconColumnWidth)
            {
                iconColumnWidth = row.Icon.Width;
            }
        }
        renderContext.UpdateResolvedColumns(renderContext.Bounds.Width, maxCellWidths, true);
        var resolved = renderContext.GetResolvedColumns();
        var cellPad = Math.Max(4.0, palette.ColumnPadding * 2.0);
        Typeface? cachedItalicTypeface = null;

        foreach (var row in rowsToDraw)
        {
            var isCut = row.IsCut;
            using (context.PushClip(row.Bounds))
            {
                if (row.IsCursor)
                {
                    FileListRenderPrimitives.DrawCursorHighlight(context, row.Bounds, palette, cornerRadius: 0);
                }

                if (row.IsMatchLine && row.MatchLine is { } matchLine)
                {
                    using (isCut ? context.PushOpacity(0.45) : default)
                    {
                        DrawMatchLineRow(context, row, matchLine, resolved, primaryNameIndex, palette, rowHeight);
                    }
                    continue;
                }

                if (row.IsMoreMatchesRow)
                {
                    var moreX = (primaryNameIndex >= 0 && primaryNameIndex < resolved.Count ? resolved[primaryNameIndex].X : 0.0) + 22.0;
                    cachedItalicTypeface ??= new Typeface(palette.TextTypeface.FontFamily, FontStyle.Italic, FontWeight.Normal);
                    var moreFt = new FormattedText(
                        row.Text,
                        CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        cachedItalicTypeface.Value,
                        Math.Max(9.0, palette.FontSize - 0.5),
                        palette.InactiveTextBrush);
                    var moreY = row.Bounds.Y + Math.Max(0, (row.Bounds.Height - moreFt.Height) / 2);
                    context.DrawText(moreFt, new Point(moreX, moreY));
                    continue;
                }

                var rowIcon = row.Icon!;
                var textVertOffset = Math.Max(0, (row.Bounds.Height - row.Cells[primaryNameIndex].Height) / 2);
                var iconVertOffset = Math.Max(0, (row.Bounds.Height - rowIcon.Height) / 2);
                var textClipHeight = Math.Max(0, row.Bounds.Height - textVertOffset);
                var iconClipHeight = Math.Max(0, row.Bounds.Height - iconVertOffset);

                using (isCut ? context.PushOpacity(0.45) : default)
                {
                    for (var c = 0; c < resolved.Count; c++)
                    {
                        var span = resolved[c];
                        var cell = row.Cells[c];
                        if (span.Width <= 1)
                        {
                            continue;
                        }

                        if (c == primaryNameIndex)
                        {
                            var iconX = span.X + 3;
                            if (row.IsGroupedContentRow)
                            {
                                var chevronGlyph = row.IsExpanded ? "▾" : "▸";
                                var chevronBrush = row.IsSelected ? row.TextBrush : palette.InactiveTextBrush;
                                var chevronFt = new FormattedText(
                                    chevronGlyph,
                                    CultureInfo.CurrentCulture,
                                    FlowDirection.LeftToRight,
                                    palette.TextTypeface,
                                    palette.FontSize,
                                    chevronBrush);
                                var chevronVertOffset = Math.Max(0, (row.Bounds.Height - chevronFt.Height) / 2);
                                var chevronBounds = new Rect(
                                    span.X + 2,
                                    row.Bounds.Y + chevronVertOffset,
                                    ChevronSlotWidth,
                                    Math.Max(0, row.Bounds.Height - chevronVertOffset));
                                using (context.PushClip(chevronBounds))
                                {
                                    context.DrawText(chevronFt, chevronBounds.Position);
                                }

                                iconX = span.X + 3 + ChevronSlotWidth;
                            }

                            var iconBounds = new Rect(
                                iconX,
                                row.Bounds.Y + iconVertOffset,
                                iconColumnWidth,
                                iconClipHeight);
                            using (context.PushClip(iconBounds))
                            {
                                context.DrawText(rowIcon, iconBounds.Position);
                            }

                            var nameLeft = iconBounds.Right + Math.Max(2, palette.ColumnPadding);
                            var nameWidth = Math.Max(0, span.X + span.Width - cellPad - nameLeft);
                            var nameBounds = new Rect(nameLeft, row.Bounds.Y + textVertOffset, nameWidth, textClipHeight);
                            using (context.PushClip(nameBounds))
                            {
                                if (string.Equals(span.Column.Id, FileColumnIds.Name, StringComparison.OrdinalIgnoreCase))
                                {
                                    FileListRenderPrimitives.DrawSingleLineHighlightedText(
                                        context,
                                        nameBounds,
                                        new Rect(nameBounds.X, row.Bounds.Y + 1, nameBounds.Width, Math.Max(1, rowHeight - 2)),
                                        row.Text,
                                        row.NameRuns,
                                        cell,
                                        palette.TextTypeface,
                                        palette.FontSize,
                                        row.TextBrush,
                                        palette.MatchHighlightBrush);
                                }
                                else
                                {
                                    context.DrawText(cell, nameBounds.Position);
                                }
                            }
                        }
                        else
                        {
                            var cellClip = new Rect(
                                span.X + cellPad,
                                row.Bounds.Y + textVertOffset,
                                Math.Max(0, span.Width - cellPad * 2),
                                textClipHeight);
                            using (context.PushClip(cellClip))
                            {
                                var drawX = span.Column.Alignment == FileColumnAlignment.Right
                                    ? Math.Max(cellClip.X, cellClip.Right - cell.Width)
                                    : cellClip.X;
                                context.DrawText(cell, new Point(drawX, cellClip.Y));
                            }
                        }
                    }
                }
            }
        }

        if (renderContext.IsLoading)
        {
            context.FillRectangle(palette.LoadingOverlayBrush, fullBounds);
        }
    }

    private static void DrawMatchLineRow(
        DrawingContext context,
        RowDrawInfo row,
        SearchMatchLineFileViewModel matchLine,
        IReadOnlyList<ResolvedFileColumn> resolved,
        int primaryNameIndex,
        FileListPalette palette,
        int rowHeight)
    {
        var monoSize = Math.Max(9.0, palette.FontSize - 0.5);
        var baseX = (primaryNameIndex >= 0 && primaryNameIndex < resolved.Count ? resolved[primaryNameIndex].X : 0.0) + 22.0;
        var prefixText = string.Create(CultureInfo.InvariantCulture, $"{matchLine.LineNumber}: ");
        var prefixBrush = row.IsSelected ? palette.SelectedForegroundBrush : palette.InactiveTextBrush;
        var lineBrush = row.IsSelected
            ? palette.SelectedForegroundBrush
            : (matchLine.IsContext ? palette.InactiveTextBrush : row.TextBrush);

        var prefixFormatted = new FormattedText(
            prefixText,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            MonospaceTypeface,
            monoSize,
            prefixBrush);
        var textVertOffset = Math.Max(0, (row.Bounds.Height - prefixFormatted.Height) / 2);
        var clipRect = new Rect(
            baseX,
            row.Bounds.Y + textVertOffset,
            Math.Max(0, row.Bounds.Right - baseX - 4),
            Math.Max(0, row.Bounds.Height - textVertOffset));
        if (clipRect.Width <= 1 || clipRect.Height <= 1)
        {
            return;
        }

        using (context.PushClip(clipRect))
        {
            var x = baseX;
            context.DrawText(prefixFormatted, new Point(x, clipRect.Y));
            x += prefixFormatted.WidthIncludingTrailingWhitespace;

            var lineText = matchLine.LineText;
            if (string.IsNullOrEmpty(lineText))
            {
                return;
            }

            var highlightBand = new Rect(x, row.Bounds.Y + 1, clipRect.Width, Math.Max(1, rowHeight - 2));
            var runs = BuildSubmatchRuns(lineText.Length, matchLine.Submatches);
            if (runs is null)
            {
                var lineFormatted = new FormattedText(
                    lineText,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    MonospaceTypeface,
                    monoSize,
                    lineBrush);
                context.DrawText(lineFormatted, new Point(x, clipRect.Y));
                return;
            }

            foreach (var run in runs)
            {
                if (run.Length <= 0 || run.Start + run.Length > lineText.Length)
                {
                    continue;
                }

                var slice = lineText.Substring(run.Start, run.Length);
                var width = FileListRenderPrimitives.MeasureTextRun(slice, MonospaceTypeface, monoSize, lineBrush, out var formatted);
                if (run.Highlighted)
                {
                    var highlightRect = new Rect(x, highlightBand.Y, width, highlightBand.Height);
                    context.FillRectangle(palette.MatchHighlightBrush, highlightRect);
                    if (row.IsCursor && palette.MatchHighlightBrush is ISolidColorBrush solid)
                    {
                        var borderColor = Color.FromArgb(220, solid.Color.R, solid.Color.G, solid.Color.B);
                        context.DrawRectangle(null, new Pen(new SolidColorBrush(borderColor), 1), highlightRect);
                    }
                }

                context.DrawText(formatted, new Point(x, clipRect.Y));
                x += width;
                if (x >= clipRect.Right)
                {
                    break;
                }
            }
        }
    }

    private static IReadOnlyList<NameRun>? BuildSubmatchRuns(int textLength, IReadOnlyList<Common.Search.SubmatchSpan>? submatches)
    {
        if (textLength <= 0 || submatches is null || submatches.Count == 0)
        {
            return null;
        }

        var normalized = new List<(int Start, int End)>(submatches.Count);
        foreach (var span in submatches)
        {
            if (span.CharLength <= 0 || span.CharStart >= textLength)
            {
                continue;
            }

            var start = Math.Max(0, span.CharStart);
            var end = Math.Min(textLength, span.CharStart + span.CharLength);
            if (end > start)
            {
                normalized.Add((start, end));
            }
        }

        if (normalized.Count == 0)
        {
            return null;
        }

        normalized.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));

        var runs = new List<NameRun>(normalized.Count * 2 + 1);
        var pos = 0;
        var idx = 0;
        while (idx < normalized.Count)
        {
            var curStart = normalized[idx].Start;
            var curEnd = normalized[idx].End;
            idx++;
            while (idx < normalized.Count && normalized[idx].Start <= curEnd)
            {
                if (normalized[idx].End > curEnd)
                {
                    curEnd = normalized[idx].End;
                }
                idx++;
            }

            if (curStart > pos)
            {
                runs.Add(new NameRun(pos, curStart - pos, Highlighted: false));
            }

            runs.Add(new NameRun(curStart, curEnd - curStart, Highlighted: true));
            pos = curEnd;
        }

        if (pos < textLength)
        {
            runs.Add(new NameRun(pos, textLength - pos, Highlighted: false));
        }

        return runs;
    }

    private static int FindPrimaryNameColumnIndex(IReadOnlyList<FileColumnDefinition> columns)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            if (string.Equals(columns[i].Id, FileColumnIds.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        for (var i = 0; i < columns.Count; i++)
        {
            if (columns[i].IsStarSized)
            {
                return i;
            }
        }

        return 0;
    }

    private readonly record struct RowDrawInfo(
        Rect Bounds,
        string Text,
        FormattedText[] Cells,
        FormattedText? Icon,
        bool IsSelected,
        bool IsCursor,
        bool IsCut,
        IBrush TextBrush,
        IReadOnlyList<NameRun>? NameRuns,
        bool IsGroupedContentRow,
        bool IsExpanded,
        bool IsMatchLine,
        SearchMatchLineFileViewModel? MatchLine,
        bool IsMoreMatchesRow = false);
}
