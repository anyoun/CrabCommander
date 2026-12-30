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
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CrabCommander.Common;

namespace CrabCommander.UI.Views.Layouts;

/// <summary>A slice of a file name and whether the pane's quick-filter matched it.</summary>
public readonly record struct NameRun(int Start, int Length, bool Highlighted);

/// <summary>Measured horizontal run layout for a single-line file name.</summary>
public readonly record struct NameRunLayout(string Text, bool Highlighted, double X, double Width);

/// <summary>
/// Resolved theme brushes, pens, typefaces, and metrics passed from <see cref="CustomFilesView"/>
/// to layout and drawing helpers.
/// </summary>
public sealed class FileListPalette
{
    public required IBrush ActiveBackgroundBrush { get; init; }
    public required IBrush InactiveBackgroundBrush { get; init; }
    public required IBrush ActiveTextBrush { get; init; }
    public required IBrush InactiveTextBrush { get; init; }
    public required IBrush SelectedForegroundBrush { get; init; }
    public required IBrush CursorBackgroundBrush { get; init; }
    public required IPen CursorOutlinePen { get; init; }
    public required IBrush LoadingOverlayBrush { get; init; }
    public required IBrush MatchHighlightBrush { get; init; }
    public required IBrush AccentBrush { get; init; }
    public required IBrush ThumbnailHairlineBrush { get; init; }
    public required IPen ThumbnailHairlinePen { get; init; }
    public required IBrush ThumbnailLoadingBrush { get; init; }
    public required IBrush OverlayScrimBrush { get; init; }
    public required IBrush OverlayTextBrush { get; init; }
    public required IBrush BadgeBackgroundBrush { get; init; }
    public required IBrush BadgeTextBrush { get; init; }
    public required IReadOnlyDictionary<FileTypeCategory, IBrush> IconBrushes { get; init; }
    public required Typeface TextTypeface { get; init; }
    public required Typeface BoldTextTypeface { get; init; }
    public required Typeface FaTypeface { get; init; }
    public required double FontSize { get; init; }
    public required int RowHeight { get; init; }
    public required int ColumnPadding { get; init; }
    public required bool IsFocused { get; init; }

    public IBrush DefaultTextBrush => IsFocused ? ActiveTextBrush : InactiveTextBrush;

    public IBrush BackgroundBrush => IsFocused ? ActiveBackgroundBrush : InactiveBackgroundBrush;

    public IBrush IconBrush(FileTypeCategory category, IBrush fallback) =>
        IconBrushes.TryGetValue(category, out var brush) ? brush : fallback;
}

/// <summary>
/// Pure, layout-agnostic drawing primitives shared across <see cref="DetailsListLayout"/>,
/// <see cref="ThumbnailGridLayout"/>, and any future file-list view modes.
/// </summary>
public static class FileListRenderPrimitives
{
    private const string FontAwesomeCheck = "\uf00c";
    private const string FontAwesomePlay = "\uf04b";

    /// <summary>
    /// Splits <paramref name="name"/> into contiguous matched and unmatched runs from sorted
    /// <paramref name="matchedIndices"/>, or returns <c>null</c> when no filter is active.
    /// </summary>
    public static IReadOnlyList<NameRun>? BuildNameRuns(string name, IReadOnlyList<int>? matchedIndices)
    {
        if (string.IsNullOrEmpty(name) || matchedIndices is not { Count: > 0 } matched)
        {
            return null;
        }

        var runs = new List<NameRun>();
        var index = 0;
        var matchedIndex = 0;
        while (index < name.Length)
        {
            var highlighted = matchedIndex < matched.Count && matched[matchedIndex] == index;
            var start = index;
            while (index < name.Length)
            {
                var isMatch = matchedIndex < matched.Count && matched[matchedIndex] == index;
                if (isMatch != highlighted)
                {
                    break;
                }

                if (isMatch)
                {
                    matchedIndex += 1;
                }

                index += 1;
            }

            runs.Add(new NameRun(start, index - start, highlighted));
        }

        return runs;
    }

    public static IReadOnlyList<NameRunLayout> LayoutNameRuns(
        string name,
        IReadOnlyList<int>? matchedIndices,
        double startX,
        Typeface typeface,
        double fontSize,
        IBrush brush)
    {
        var runs = BuildNameRuns(name, matchedIndices);
        if (runs is null || runs.Count == 0)
        {
            return Array.Empty<NameRunLayout>();
        }

        var layouts = new List<NameRunLayout>(runs.Count);
        var x = startX;
        foreach (var run in runs)
        {
            if (run.Length <= 0 || run.Start + run.Length > name.Length)
            {
                continue;
            }

            var width = MeasureTextRun(name.Substring(run.Start, run.Length), typeface, fontSize, brush, out _);
            layouts.Add(new NameRunLayout(name.Substring(run.Start, run.Length), run.Highlighted, x, width));
            x += width;
        }

        return layouts;
    }

    public static double MeasureTextRun(
        string slice,
        Typeface typeface,
        double fontSize,
        IBrush brush,
        out FormattedText formatted)
    {
        formatted = new FormattedText(
            slice,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    public static void DrawCursorHighlight(
        DrawingContext context,
        Rect bounds,
        FileListPalette palette,
        double cornerRadius = 0)
    {
        DrawCursorBackground(context, bounds, palette, cornerRadius);
        DrawCursorOutline(context, bounds, palette, cornerRadius);
    }

    public static void DrawCursorBackground(
        DrawingContext context,
        Rect bounds,
        FileListPalette palette,
        double cornerRadius = 0)
    {
        if (!palette.IsFocused)
        {
            return;
        }

        if (cornerRadius <= 0)
        {
            context.FillRectangle(palette.CursorBackgroundBrush, bounds);
        }
        else
        {
            context.DrawRectangle(palette.CursorBackgroundBrush, null, bounds, cornerRadius, cornerRadius);
        }
    }

    public static void DrawCursorOutline(
        DrawingContext context,
        Rect bounds,
        FileListPalette palette,
        double cornerRadius = 0)
    {
        if (cornerRadius <= 0)
        {
            context.DrawRectangle(palette.CursorOutlinePen, bounds);
        }
        else
        {
            context.DrawRectangle(null, palette.CursorOutlinePen, bounds, cornerRadius, cornerRadius);
        }
    }

    public static void DrawSelectionCheckBadge(
        DrawingContext context,
        Point topLeft,
        FileListPalette palette)
    {
        var badgeRect = new Rect(topLeft.X, topLeft.Y, 16, 16);
        var borderPen = new Pen(Brushes.White, 1);
        context.DrawRectangle(palette.AccentBrush, borderPen, badgeRect, 4, 4);

        var glyph = new FormattedText(
            FontAwesomeCheck,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            palette.FaTypeface,
            9,
            Brushes.White);
        var gx = badgeRect.X + Math.Max(0, (badgeRect.Width - glyph.Width) / 2);
        var gy = badgeRect.Y + Math.Max(0, (badgeRect.Height - glyph.Height) / 2);
        context.DrawText(glyph, new Point(gx, gy));
    }

    public static void DrawSingleLineHighlightedText(
        DrawingContext context,
        Rect textBounds,
        Rect highlightVerticalBand,
        string text,
        IReadOnlyList<NameRun>? runs,
        FormattedText? fallbackFormatted,
        Typeface typeface,
        double fontSize,
        IBrush textBrush,
        IBrush matchHighlightBrush)
    {
        if (runs is not { Count: > 0 })
        {
            if (fallbackFormatted is not null)
            {
                context.DrawText(fallbackFormatted, textBounds.Position);
            }
            else
            {
                var ft = new FormattedText(
                    text,
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    fontSize,
                    textBrush);
                context.DrawText(ft, textBounds.Position);
            }
            return;
        }

        var x = textBounds.X;
        foreach (var run in runs)
        {
            if (run.Length <= 0 || run.Start + run.Length > text.Length)
            {
                continue;
            }

            var runWidth = MeasureTextRun(text.Substring(run.Start, run.Length), typeface, fontSize, textBrush, out var formatted);
            if (run.Highlighted)
            {
                context.FillRectangle(
                    matchHighlightBrush,
                    new Rect(x, highlightVerticalBand.Y, runWidth, highlightVerticalBand.Height));
            }

            context.DrawText(formatted, new Point(x, textBounds.Y));
            x += runWidth;
        }
    }

    /// <summary>
    /// Computes the uniform aspect-fit destination rectangle inside <paramref name="mediaBox"/>
    /// without stretching or cropping, optionally bottom-aligned and snapped to integer pixels.
    /// </summary>
    public static Rect ComputeAspectFitRect(Rect mediaBox, double sourceWidth, double sourceHeight, bool alignBottom = false)
    {
        if (mediaBox.Width <= 0 || mediaBox.Height <= 0 || sourceWidth <= 0 || sourceHeight <= 0)
        {
            return mediaBox;
        }

        var scale = Math.Min(mediaBox.Width / sourceWidth, mediaBox.Height / sourceHeight);
        var w = Math.Max(1.0, sourceWidth * scale);
        var h = Math.Max(1.0, sourceHeight * scale);
        var x = Math.Round(mediaBox.X + (mediaBox.Width - w) / 2.0);
        var wPx = Math.Max(1.0, Math.Round(w));
        if (alignBottom)
        {
            var y = Math.Round(mediaBox.Bottom - h);
            var hPx = Math.Max(1.0, mediaBox.Bottom - y);
            return new Rect(x, y, wPx, hPx);
        }

        var centeredY = Math.Round(mediaBox.Y + (mediaBox.Height - h) / 2.0);
        var centeredH = Math.Max(1.0, Math.Round(h));
        return new Rect(x, centeredY, wPx, centeredH);
    }

    /// <summary>
    /// Draws <paramref name="bitmap"/> aspect-fitted inside <paramref name="mediaBox"/> with an
    /// optional 1px hairline around the fitted image rectangle, returning that rectangle.
    /// </summary>
    public static Rect DrawAspectFitThumbnail(
        DrawingContext context,
        Rect mediaBox,
        Bitmap bitmap,
        IPen? hairlinePen,
        bool alignBottom = false)
    {
        var px = bitmap.PixelSize;
        var dest = ComputeAspectFitRect(mediaBox, px.Width, px.Height, alignBottom);
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
        {
            context.DrawImage(bitmap, dest);
        }

        if (hairlinePen is not null && dest.Width >= 4 && dest.Height >= 4)
        {
            context.DrawRectangle(null, hairlinePen, dest.Deflate(0.5));
        }

        return dest;
    }

    public static void DrawCenteredCategoryGlyph(
        DrawingContext context,
        Rect mediaBox,
        string glyph,
        Typeface faTypeface,
        double glyphSize,
        IBrush brush)
    {
        var ft = new FormattedText(
            glyph,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            faTypeface,
            glyphSize,
            brush);
        var x = mediaBox.X + Math.Max(0, (mediaBox.Width - ft.Width) / 2.0);
        var y = mediaBox.Y + Math.Max(0, (mediaBox.Height - ft.Height) / 2.0);
        context.DrawText(ft, new Point(x, y));
    }

    public static void DrawLoadingPlaceholder(
        DrawingContext context,
        Rect mediaBox,
        FileListPalette palette,
        string fallbackGlyph,
        double glyphSize)
    {
        var box = mediaBox.Deflate(Math.Min(6, mediaBox.Width * 0.1));
        if (box.Width > 8 && box.Height > 8)
        {
            context.DrawRectangle(palette.ThumbnailLoadingBrush, null, box, 4, 4);
        }

        DrawCenteredCategoryGlyph(
            context,
            mediaBox,
            fallbackGlyph,
            palette.FaTypeface,
            glyphSize,
            palette.InactiveTextBrush);
    }

    public static void DrawMediaCornerBadge(
        DrawingContext context,
        Rect anchorRect,
        bool isVideo,
        bool anchorTopRight,
        FileListPalette palette)
    {
        if (anchorRect.Width < 26 || anchorRect.Height < 22)
        {
            return;
        }

        const double margin = 3.0;
        const double badgeH = 14.0;
        var badgeW = isVideo ? 18.0 : 25.0;
        var bx = anchorRect.Right - margin - badgeW;
        var by = anchorTopRight
            ? anchorRect.Y + margin
            : anchorRect.Bottom - margin - badgeH;
        var badgeRect = new Rect(bx, by, badgeW, badgeH);

        context.DrawRectangle(palette.BadgeBackgroundBrush, null, badgeRect, 3, 3);

        var ft = isVideo
            ? new FormattedText(FontAwesomePlay, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, palette.FaTypeface, 8, palette.BadgeTextBrush)
            : new FormattedText("PDF", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, palette.BoldTextTypeface, 8.5, palette.BadgeTextBrush);

        var tx = badgeRect.X + Math.Max(0, (badgeRect.Width - ft.Width) / 2.0);
        var ty = badgeRect.Y + Math.Max(0, (badgeRect.Height - ft.Height) / 2.0);
        context.DrawText(ft, new Point(tx, ty));
    }

    /// <summary>
    /// Wraps <paramref name="text"/> into up to <paramref name="maxLines"/> centered lines within
    /// <paramref name="bounds"/>, truncates overflow with an ellipsis, draws per-character filter
    /// <paramref name="matchedIndices"/> highlights, and optionally paints a contrasting scrim.
    /// </summary>
    public static void DrawWrappedCenteredLabel(
        DrawingContext context,
        Rect bounds,
        string text,
        IReadOnlyList<int>? matchedIndices,
        Typeface typeface,
        double fontSize,
        IBrush textBrush,
        IBrush matchHighlightBrush,
        int maxLines = 2,
        IBrush? scrimBrush = null,
        bool anchorBottom = false,
        double? minScrimWidth = null)
    {
        if (string.IsNullOrEmpty(text) || bounds.Width <= 4 || bounds.Height <= 4)
        {
            return;
        }

        var lines = WrapLinesWithOriginalIndices(text, bounds.Width - 4, typeface, fontSize, maxLines);
        if (lines.Count == 0)
        {
            return;
        }

        var lineWidths = new double[lines.Count];
        var lineHeights = new double[lines.Count];
        double totalHeight = 0;
        double maxLineWidth = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var measured = new FormattedText(
                lines[i].DisplayText,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                textBrush);
            lineWidths[i] = measured.Width;
            lineHeights[i] = measured.Height;
            totalHeight += measured.Height;
            if (measured.Width > maxLineWidth)
            {
                maxLineWidth = measured.Width;
            }
        }

        var startY = anchorBottom
            ? Math.Max(bounds.Y, bounds.Bottom - totalHeight - 1.5)
            : bounds.Y;

        if (scrimBrush is not null)
        {
            var scrimW = Math.Min(bounds.Width, Math.Max(minScrimWidth ?? 0.0, maxLineWidth + 8.0));
            var scrimX = Math.Round(bounds.X + Math.Max(0, (bounds.Width - scrimW) / 2.0));
            var scrimY = Math.Max(bounds.Y, Math.Floor(startY - 1.5));
            var scrimH = Math.Max(0.0, bounds.Bottom - scrimY);
            var scrimWidthPx = Math.Min(bounds.Width - (scrimX - bounds.X), Math.Ceiling(scrimW));
            if (scrimWidthPx > 4 && scrimH > 2)
            {
                context.FillRectangle(scrimBrush, new Rect(scrimX, scrimY, scrimWidthPx, scrimH));
            }
        }

        var matchedSet = matchedIndices is { Count: > 0 }
            ? new HashSet<int>(matchedIndices)
            : null;

        var y = startY;
        using (context.PushClip(bounds))
        {
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                var x = bounds.X + Math.Max(0, (bounds.Width - lineWidths[i]) / 2.0);
                if (matchedSet is null)
                {
                    var ft = new FormattedText(
                        line.DisplayText,
                        CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        typeface,
                        fontSize,
                        textBrush);
                    context.DrawText(ft, new Point(x, y));
                }
                else
                {
                    DrawWrappedLineWithHighlights(
                        context,
                        x,
                        y,
                        lineHeights[i],
                        line,
                        matchedSet,
                        typeface,
                        fontSize,
                        textBrush,
                        matchHighlightBrush);
                }

                y += lineHeights[i];
            }
        }
    }

    private readonly record struct WrappedLine(string DisplayText, int SourceStart, int SourceLength, bool HasEllipsis);

    private static List<WrappedLine> WrapLinesWithOriginalIndices(
        string text,
        double maxWidth,
        Typeface typeface,
        double fontSize,
        int maxLines)
    {
        var result = new List<WrappedLine>(maxLines);
        if (maxLines <= 0 || maxWidth <= 2 || string.IsNullOrEmpty(text))
        {
            return result;
        }

        var pos = 0;
        for (var lineIdx = 0; lineIdx < maxLines && pos < text.Length; lineIdx++)
        {
            var isLastLine = lineIdx == maxLines - 1;
            if (!isLastLine)
            {
                var fitLen = MeasureFittingPrefix(text, pos, maxWidth, typeface, fontSize);
                if (pos + fitLen >= text.Length)
                {
                    result.Add(new WrappedLine(text[pos..], pos, text.Length - pos, false));
                    pos = text.Length;
                    break;
                }

                // Prefer breaking cleanly at whitespace or punctuation if not too short.
                var breakLen = fitLen;
                for (var k = fitLen; k > Math.Max(1, fitLen / 2); k--)
                {
                    var ch = text[pos + k - 1];
                    if (char.IsWhiteSpace(ch) || ch is '_' or '-' or '.')
                    {
                        breakLen = k;
                        break;
                    }
                }

                result.Add(new WrappedLine(text.Substring(pos, breakLen), pos, breakLen, false));
                pos += breakLen;
                while (pos < text.Length && char.IsWhiteSpace(text[pos]))
                {
                    pos++;
                }
            }
            else
            {
                var remaining = text[pos..];
                if (MeasureWidth(remaining, typeface, fontSize) <= maxWidth)
                {
                    result.Add(new WrappedLine(remaining, pos, remaining.Length, false));
                }
                else
                {
                    const string ellipsis = "…";
                    var ellipsisWidth = MeasureWidth(ellipsis, typeface, fontSize);
                    var fitLen = MeasureFittingPrefix(text, pos, Math.Max(1, maxWidth - ellipsisWidth), typeface, fontSize);
                    var slice = text.Substring(pos, fitLen) + ellipsis;
                    result.Add(new WrappedLine(slice, pos, fitLen, true));
                }
                pos = text.Length;
            }
        }

        return result;
    }

    private static int MeasureFittingPrefix(
        string text,
        int start,
        double maxWidth,
        Typeface typeface,
        double fontSize)
    {
        var maxLen = text.Length - start;
        if (maxLen <= 1)
        {
            return maxLen;
        }

        var lo = 1;
        var hi = maxLen;
        var best = 1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var w = MeasureWidth(text.Substring(start, mid), typeface, fontSize);
            if (w <= maxWidth)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    private static double MeasureWidth(string text, Typeface typeface, double fontSize) =>
        new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            Brushes.Black).Width;

    private static void DrawWrappedLineWithHighlights(
        DrawingContext context,
        double x,
        double y,
        double lineHeight,
        WrappedLine line,
        HashSet<int> matchedSet,
        Typeface typeface,
        double fontSize,
        IBrush textBrush,
        IBrush matchHighlightBrush)
    {
        var cursorX = x;
        var i = 0;
        while (i < line.SourceLength)
        {
            var isMatch = matchedSet.Contains(line.SourceStart + i);
            var runStart = i;
            while (i < line.SourceLength && matchedSet.Contains(line.SourceStart + i) == isMatch)
            {
                i++;
            }

            var slice = line.DisplayText.Substring(runStart, i - runStart);
            var w = MeasureTextRun(slice, typeface, fontSize, textBrush, out var ft);
            if (isMatch)
            {
                context.FillRectangle(matchHighlightBrush, new Rect(cursorX, y, w, lineHeight));
            }
            context.DrawText(ft, new Point(cursorX, y));
            cursorX += w;
        }

        if (line.HasEllipsis && line.DisplayText.Length > line.SourceLength)
        {
            var ell = line.DisplayText[line.SourceLength..];
            var ft = new FormattedText(
                ell,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                textBrush);
            context.DrawText(ft, new Point(cursorX, y));
        }
    }
}
