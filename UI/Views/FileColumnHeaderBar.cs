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
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.Themes;

namespace CrabCommander.UI.Views;

/// <summary>
/// Sticky clickable column header strip rendered above a pane's file list. Displays aligned
/// column titles and the active tab's sort direction indicator, and raises
/// <see cref="ColumnClicked"/> when a header cell is clicked.
/// </summary>
public class FileColumnHeaderBar : Control
{
    private const double DefaultFontSize = 12;
    private const double TriangleWidth = 7.0;
    private const double TriangleHeight = 4.5;
    private const double TriangleGap = 5.0;

    private IReadOnlyList<ResolvedFileColumn> _columns = [];
    private TabSortSpec _sort = TabSortSpec.None;
    private bool _isPaneFocused = true;
    private string? _hoveredColumnId;

    private FontFamily _fontFamily = CustomFilesView.ResolveFontFamily("Nunito");
    private Typeface _textTypeface;
    private Typeface _sortedTypeface;
    private double _fontSize = DefaultFontSize;
    private int _columnPadding = 2;
    private int _headerHeight = 24;

    private Color _activeBgColor = Colors.White;
    private Color _inactiveBgColor = Colors.LightGray;
    private Color _activeFgColor = Colors.Black;
    private Color _inactiveFgColor = Colors.DimGray;
    private Color _accentColor = Color.Parse("#005A8D");

    public FileColumnHeaderBar()
    {
        Focusable = false;
        ClipToBounds = true;
        SetTheme(FileViewTheme.Default);
    }

    public int HeaderHeight => _headerHeight;

    /// <summary>Raised when the user left-clicks a column header; passes the clicked column id.</summary>
    public event EventHandler<string>? ColumnClicked;

    public void SetTheme(FileViewTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);

        _activeBgColor = ThemeColorHelper.ParseColor(theme.ActiveBackground, Colors.White);
        _inactiveBgColor = ThemeColorHelper.ParseColor(theme.InactiveBackground, Colors.LightGray);
        _activeFgColor = ThemeColorHelper.ParseColor(theme.ActiveForeground, Colors.Black);
        _inactiveFgColor = ThemeColorHelper.ParseColor(theme.InactiveForeground, Colors.DimGray);
        _accentColor = ThemeColorHelper.ParseColor(theme.CursorOutline, _activeFgColor);

        _fontSize = theme.FontSize > 0 ? theme.FontSize : DefaultFontSize;
        _columnPadding = theme.ColumnPadding;
        _fontFamily = CustomFilesView.ResolveFontFamily(theme.FontFamily);
        _textTypeface = new Typeface(_fontFamily, FontStyle.Normal, FontWeight.Medium, FontStretch.Normal);
        _sortedTypeface = new Typeface(_fontFamily, FontStyle.Normal, FontWeight.SemiBold, FontStretch.Normal);
        _headerHeight = MeasureHeaderHeight();

        InvalidateMeasure();
        InvalidateVisual();
    }

    public void SetPaneFocused(bool isFocused)
    {
        if (_isPaneFocused == isFocused)
        {
            return;
        }

        _isPaneFocused = isFocused;
        InvalidateVisual();
    }

    public void SetColumns(IReadOnlyList<ResolvedFileColumn> columns)
    {
        _columns = columns ?? [];
        InvalidateVisual();
    }

    public void SetSort(TabSortSpec sort)
    {
        var normalized = sort ?? TabSortSpec.None;
        if (_sort == normalized)
        {
            return;
        }

        _sort = normalized;
        InvalidateVisual();
    }

    /// <summary>Returns the clickable bounds of the given column header in local coordinates, or null.</summary>
    public Rect? GetColumnHeaderBounds(string columnId)
    {
        var height = Bounds.Height > 0 ? Bounds.Height : _headerHeight;
        foreach (var resolved in _columns)
        {
            if (string.Equals(resolved.Column.Id, columnId, StringComparison.OrdinalIgnoreCase))
            {
                return new Rect(resolved.X, 0, resolved.Width, height);
            }
        }

        return null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(width, _headerHeight);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var baseBg = _isPaneFocused ? _activeBgColor : _inactiveBgColor;
        var baseFg = _isPaneFocused ? _activeFgColor : _inactiveFgColor;

        var barBgColor = ThemeColorHelper.Blend(baseBg, _activeFgColor, _isPaneFocused ? 0.06 : 0.04);
        var hoverBgColor = ThemeColorHelper.Blend(baseBg, _activeFgColor, 0.14);
        var borderColor = ThemeColorHelper.Blend(baseBg, _activeFgColor, 0.22);
        var dividerColor = ThemeColorHelper.Blend(baseBg, _activeFgColor, 0.16);

        var barRect = new Rect(0, 0, width, height);
        context.FillRectangle(new SolidColorBrush(barBgColor), barRect);

        var textBrush = new SolidColorBrush(baseFg);
        var indicatorBrush = new SolidColorBrush(_isPaneFocused
            ? ThemeColorHelper.PickVisibleAccent(_accentColor, barBgColor, _activeFgColor)
            : baseFg);
        var dividerPen = new Pen(new SolidColorBrush(dividerColor), 1);
        var borderPen = new Pen(new SolidColorBrush(borderColor), 1);

        var cellPad = Math.Max(4.0, _columnPadding * 2.0);
        for (var i = 0; i < _columns.Count; i++)
        {
            var resolved = _columns[i];
            var col = resolved.Column;
            var colRect = new Rect(resolved.X, 0, resolved.Width, height);
            if (colRect.Width <= 1)
            {
                continue;
            }

            if (string.Equals(col.Id, _hoveredColumnId, StringComparison.OrdinalIgnoreCase))
            {
                context.FillRectangle(new SolidColorBrush(hoverBgColor), new Rect(colRect.X, 0, colRect.Width, height - 1));
            }

            if (i < _columns.Count - 1)
            {
                var dividerX = Math.Round(colRect.Right) - 0.5;
                context.DrawLine(dividerPen, new Point(dividerX, 4), new Point(dividerX, Math.Max(4, height - 5)));
            }

            var isSorted = _sort.IsSorted && string.Equals(_sort.ColumnId, col.Id, StringComparison.OrdinalIgnoreCase);
            var typeface = isSorted ? _sortedTypeface : _textTypeface;
            var labelText = new FormattedText(
                col.Title,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                _fontSize,
                textBrush);

            var textY = Math.Max(1, (height - 1 - labelText.Height) / 2.0);
            var indicatorReserve = isSorted ? TriangleWidth + TriangleGap : 0;

            using (context.PushClip(new Rect(colRect.X + cellPad, 0, Math.Max(0, colRect.Width - cellPad * 2), height - 1)))
            {
                if (col.Alignment == FileColumnAlignment.Right)
                {
                    var textX = Math.Max(colRect.X + cellPad + indicatorReserve, colRect.Right - cellPad - labelText.Width);
                    context.DrawText(labelText, new Point(textX, textY));

                    if (isSorted)
                    {
                        var triX = Math.Max(colRect.X + cellPad, textX - TriangleGap - TriangleWidth);
                        DrawSortTriangle(context, indicatorBrush, triX, (height - 1) / 2.0, _sort.Direction);
                    }
                }
                else
                {
                    var textX = colRect.X + cellPad;
                    var maxTextRight = colRect.Right - cellPad - indicatorReserve;
                    context.DrawText(labelText, new Point(textX, textY));

                    if (isSorted && maxTextRight >= textX)
                    {
                        var triX = Math.Min(colRect.Right - cellPad - TriangleWidth, textX + labelText.Width + TriangleGap);
                        if (triX >= colRect.X + cellPad)
                        {
                            DrawSortTriangle(context, indicatorBrush, triX, (height - 1) / 2.0, _sort.Direction);
                        }
                    }
                }
            }
        }

        context.DrawLine(borderPen, new Point(0, height - 0.5), new Point(width, height - 0.5));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        var hovered = HitTestColumnId(e.GetPosition(this).X);
        if (!string.Equals(_hoveredColumnId, hovered, StringComparison.OrdinalIgnoreCase))
        {
            _hoveredColumnId = hovered;
            Cursor = hovered is null ? Cursor.Default : new Cursor(StandardCursorType.Hand);
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);

        if (_hoveredColumnId is not null)
        {
            _hoveredColumnId = null;
            Cursor = Cursor.Default;
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        var columnId = HitTestColumnId(point.Position.X);
        if (columnId is null)
        {
            return;
        }

        e.Handled = true;
        ColumnClicked?.Invoke(this, columnId);
    }

    private string? HitTestColumnId(double x)
    {
        foreach (var resolved in _columns)
        {
            if (x >= resolved.X && x < resolved.X + resolved.Width)
            {
                return resolved.Column.Id;
            }
        }

        return null;
    }

    private static void DrawSortTriangle(
        DrawingContext context,
        IBrush brush,
        double x,
        double centerY,
        SortDirection direction)
    {
        var halfH = TriangleHeight / 2.0;
        var halfW = TriangleWidth / 2.0;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            if (direction == SortDirection.Ascending)
            {
                ctx.BeginFigure(new Point(x + halfW, centerY - halfH), isFilled: true);
                ctx.LineTo(new Point(x + TriangleWidth, centerY + halfH));
                ctx.LineTo(new Point(x, centerY + halfH));
            }
            else
            {
                ctx.BeginFigure(new Point(x, centerY - halfH), isFilled: true);
                ctx.LineTo(new Point(x + TriangleWidth, centerY - halfH));
                ctx.LineTo(new Point(x + halfW, centerY + halfH));
            }

            ctx.EndFigure(isClosed: true);
        }

        context.DrawGeometry(brush, null, geometry);
    }

    private int MeasureHeaderHeight()
    {
        if (Application.Current is null)
        {
            return Math.Max(22, (int)Math.Ceiling(_fontSize * 1.4) + 8);
        }

        try
        {
            _ = FontManager.Current;
        }
        catch (InvalidOperationException)
        {
            return Math.Max(22, (int)Math.Ceiling(_fontSize * 1.4) + 8);
        }

        var sample = new FormattedText(
            "Name",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            _textTypeface,
            _fontSize,
            Brushes.Black);
        return Math.Max(22, (int)Math.Ceiling(sample.Height) + 8);
    }
}
