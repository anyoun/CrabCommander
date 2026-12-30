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
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using CrabCommander.DecoderWorker;

namespace CrabCommander.UI.Views;

/// <summary>
/// Transparent interactive overlay positioned over the rendered PDF page image. Maps normalized
/// [0..1] <see cref="PdfCharRun"/> coordinates into control coordinates to support drag-selection,
/// <c>Ctrl+C</c> clipboard copy, and search-hit highlighting.
/// </summary>
public sealed class PdfTextSelectionOverlay : Control
{
    public readonly static StyledProperty<IReadOnlyList<PdfCharRun>?> TextRunsProperty =
        AvaloniaProperty.Register<PdfTextSelectionOverlay, IReadOnlyList<PdfCharRun>?>(nameof(TextRuns));

    public readonly static StyledProperty<string?> SearchQueryProperty =
        AvaloniaProperty.Register<PdfTextSelectionOverlay, string?>(nameof(SearchQuery));

    public readonly static StyledProperty<string?> SelectedTextProperty =
        AvaloniaProperty.Register<PdfTextSelectionOverlay, string?>(
            nameof(SelectedText),
            defaultBindingMode: BindingMode.TwoWay);

    public readonly static StyledProperty<int> ActiveMatchRunIndexProperty =
        AvaloniaProperty.Register<PdfTextSelectionOverlay, int>(nameof(ActiveMatchRunIndex), -1);

    private readonly static IBrush SelectionFill = new SolidColorBrush(Color.FromArgb(95, 51, 153, 255));
    private readonly static IBrush SearchMatchFill = new SolidColorBrush(Color.FromArgb(115, 255, 212, 0));
    private readonly static IBrush ActiveSearchMatchFill = new SolidColorBrush(Color.FromArgb(165, 255, 140, 0));

    private readonly HashSet<int> _selectedRunIndices = [];
    private Point? _dragStart;
    private Point? _dragCurrent;

    static PdfTextSelectionOverlay()
    {
        AffectsRender<PdfTextSelectionOverlay>(TextRunsProperty, SearchQueryProperty, SelectedTextProperty, ActiveMatchRunIndexProperty);
    }

    public PdfTextSelectionOverlay()
    {
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
    }

    public IReadOnlyList<PdfCharRun>? TextRuns
    {
        get => GetValue(TextRunsProperty);
        set => SetValue(TextRunsProperty, value);
    }

    public string? SearchQuery
    {
        get => GetValue(SearchQueryProperty);
        set => SetValue(SearchQueryProperty, value);
    }

    public string? SelectedText
    {
        get => GetValue(SelectedTextProperty);
        set => SetValue(SelectedTextProperty, value);
    }

    public int ActiveMatchRunIndex
    {
        get => GetValue(ActiveMatchRunIndexProperty);
        set => SetValue(ActiveMatchRunIndexProperty, value);
    }

    /// <summary>Selects runs whose normalized [0..1] bounding box intersects the given normalized rectangle.</summary>
    public string SelectRunsInNormalizedRect(float x0, float y0, float x1, float y1)
    {
        _selectedRunIndices.Clear();
        var runs = TextRuns;
        if (runs is null || runs.Count == 0)
        {
            SelectedText = string.Empty;
            InvalidateVisual();
            return string.Empty;
        }

        var left = Math.Min(x0, x1);
        var right = Math.Max(x0, x1);
        var top = Math.Min(y0, y1);
        var bottom = Math.Max(y0, y1);

        var picked = new List<string>();
        for (var i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            if (r.X + r.W >= left && r.X <= right && r.Y + r.H >= top && r.Y <= bottom)
            {
                _selectedRunIndices.Add(i);
                picked.Add(r.Text);
            }
        }

        var joined = string.Join(" ", picked).Trim();
        SelectedText = joined;
        InvalidateVisual();
        return joined;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextRunsProperty)
        {
            _selectedRunIndices.Clear();
            SelectedText = string.Empty;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Focus();
        var pt = e.GetPosition(this);
        _dragStart = pt;
        _dragCurrent = pt;
        e.Pointer.Capture(this);
        UpdateSelectionFromDrag();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragStart is null)
        {
            return;
        }

        _dragCurrent = e.GetPosition(this);
        UpdateSelectionFromDrag();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragStart is not null)
        {
            _dragCurrent = e.GetPosition(this);
            UpdateSelectionFromDrag();
            _dragStart = null;
            _dragCurrent = null;
            if (ReferenceEquals(e.Pointer.Captured, this))
            {
                e.Pointer.Capture(null);
            }
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragStart = null;
        _dragCurrent = null;
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.C && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            if (!string.IsNullOrEmpty(SelectedText))
            {
                try
                {
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard is not null)
                    {
                        await clipboard.SetTextAsync(SelectedText);
                    }
                }
                catch
                {
                }
                e.Handled = true;
            }
        }
    }

    private void UpdateSelectionFromDrag()
    {
        if (_dragStart is not { } s || _dragCurrent is not { } c || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        SelectRunsInNormalizedRect(
            (float)(s.X / Bounds.Width),
            (float)(s.Y / Bounds.Height),
            (float)(c.X / Bounds.Width),
            (float)(c.Y / Bounds.Height));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        var runs = TextRuns;
        if (runs is null || runs.Count == 0 || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var query = SearchQuery;
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            var rect = new Rect(
                run.X * Bounds.Width,
                run.Y * Bounds.Height,
                Math.Max(2, run.W * Bounds.Width),
                Math.Max(2, run.H * Bounds.Height));

            if (!string.IsNullOrEmpty(query) && run.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                context.FillRectangle(i == ActiveMatchRunIndex ? ActiveSearchMatchFill : SearchMatchFill, rect);
            }

            if (_selectedRunIndices.Contains(i))
            {
                context.FillRectangle(SelectionFill, rect);
            }
        }
    }
}
