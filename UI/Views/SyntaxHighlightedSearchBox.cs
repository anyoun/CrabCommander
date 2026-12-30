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
using System.Reactive;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using CrabCommander.Common.Search;

namespace CrabCommander.UI.Views;

/// <summary>
/// Plain-text search box rendering live syntax-highlighted runs from <see cref="SearchQueryParser"/>
/// underneath a transparent-foreground <see cref="TextBox"/> so native caret, selection,
/// copy/paste, and undo work without pill widgets.
/// </summary>
public sealed class SyntaxHighlightedSearchBox : UserControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<SyntaxHighlightedSearchBox, string>(
            nameof(Text),
            defaultValue: string.Empty,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<string> PlaceholderTextProperty =
        AvaloniaProperty.Register<SyntaxHighlightedSearchBox, string>(
            nameof(PlaceholderText),
            defaultValue: "Search files or content (e.g. ext:cs content:TODO)...");

    public static readonly StyledProperty<bool> HasValidationErrorProperty =
        AvaloniaProperty.Register<SyntaxHighlightedSearchBox, bool>(nameof(HasValidationError));

    public static readonly StyledProperty<int> CaretIndexProperty =
        AvaloniaProperty.Register<SyntaxHighlightedSearchBox, int>(
            nameof(CaretIndex),
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    private readonly Border _frameBorder;
    private readonly TextBlock _highlightLayer;
    private readonly TranslateTransform _highlightTransform = new();
    private readonly TextBox _inputBox;
    private IDisposable? _scrollOffsetSubscription;
    private bool _syncingText;
    private bool _syncingCaret;

    public SyntaxHighlightedSearchBox()
    {
        _highlightLayer = new TextBlock
        {
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Consolas,Menlo,DejaVu Sans Mono,monospace"),
            FontSize = 12.5,
            IsHitTestVisible = false,
            TextWrapping = TextWrapping.NoWrap,
            RenderTransform = _highlightTransform,
        };

        var highlightClip = new Border
        {
            Margin = new Thickness(8, 0, 8, 0),
            ClipToBounds = true,
            IsHitTestVisible = false,
            Child = _highlightLayer,
        };

        _inputBox = new TextBox
        {
            Background = Brushes.Transparent,
            Foreground = Brushes.Transparent,
            SelectionForegroundBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(0),
            MinHeight = 28,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Consolas,Menlo,DejaVu Sans Mono,monospace"),
            FontSize = 12.5,
            PlaceholderText = PlaceholderText,
        };
        _inputBox.Classes.Add("syntaxSearchInput");
        _inputBox.TemplateApplied += OnInputTemplateApplied;

        Styles.Add(CreateTransparentInputBorderStyle(pseudo: null));
        Styles.Add(CreateTransparentInputBorderStyle(s => s.Class(":pointerover")));
        Styles.Add(CreateTransparentInputBorderStyle(s => s.Class(":focus")));

        var overlay = new Grid();
        overlay.Children.Add(_inputBox);
        overlay.Children.Add(highlightClip);

        _frameBorder = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Child = overlay,
            MinHeight = 30,
        };

        Content = _frameBorder;

        _inputBox.GetObservable(TextBox.TextProperty).Subscribe(Observer.Create<string?>(text =>
        {
            if (_syncingText)
            {
                return;
            }

            _syncingText = true;
            try
            {
                var value = text ?? string.Empty;
                SetCurrentValue(TextProperty, value);
                UpdateHighlightRuns(value);
            }
            finally
            {
                _syncingText = false;
            }
        }));

        _inputBox.GetObservable(TextBox.CaretIndexProperty).Subscribe(Observer.Create<int>(caret =>
        {
            if (!_syncingCaret)
            {
                SetCurrentValue(CaretIndexProperty, caret);
            }
        }));

        _inputBox.GetObservable(TextBox.SelectionStartProperty).Subscribe(Observer.Create<int>(_ =>
        {
            UpdateHighlightRuns(Text);
        }));

        _inputBox.GetObservable(TextBox.SelectionEndProperty).Subscribe(Observer.Create<int>(_ =>
        {
            UpdateHighlightRuns(Text);
        }));

        _inputBox.GotFocus += (_, _) =>
        {
            UpdateSelectionBrush();
            UpdateHighlightRuns(Text);
        };

        _inputBox.LostFocus += (_, _) =>
        {
            UpdateSelectionBrush();
            UpdateHighlightRuns(Text);
        };

        UpdateBorderAndCaret();
        UpdateHighlightRuns(string.Empty);
        ActualThemeVariantChanged += (_, _) =>
        {
            UpdateBorderAndCaret();
            UpdateHighlightRuns(Text);
        };
    }

    private void OnInputTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        _scrollOffsetSubscription?.Dispose();
        _scrollOffsetSubscription = null;

        if (e.NameScope.Find<ScrollViewer>("PART_ScrollViewer") is { } scrollViewer)
        {
            _highlightTransform.X = -scrollViewer.Offset.X;
            _scrollOffsetSubscription = scrollViewer.GetObservable(ScrollViewer.OffsetProperty)
                .Subscribe(Observer.Create<Vector>(offset =>
                {
                    _highlightTransform.X = -offset.X;
                }));
        }
    }

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string PlaceholderText
    {
        get => GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public bool HasValidationError
    {
        get => GetValue(HasValidationErrorProperty);
        set => SetValue(HasValidationErrorProperty, value);
    }

    public int CaretIndex
    {
        get => GetValue(CaretIndexProperty);
        set => SetValue(CaretIndexProperty, value);
    }

    public TextBox InnerTextBox => _inputBox;

    public IReadOnlyList<SearchSyntaxSpan> CurrentSyntaxSpans { get; private set; } = Array.Empty<SearchSyntaxSpan>();

    public IBrush CurrentBorderBrush => _frameBorder.BorderBrush ?? Brushes.Transparent;

    public double CurrentHighlightOffsetX => _highlightTransform.X;

    public IBrush? CurrentSelectionBrush => _inputBox.SelectionBrush;

    internal TextBlock HighlightLayer => _highlightLayer;

    public void FocusInput(bool selectAll = false)
    {
        _inputBox.Focus();
        if (selectAll)
        {
            _inputBox.SelectAll();
        }
    }

    public void SetTextAndCaret(string text, int caretIndex)
    {
        var safeText = text ?? string.Empty;
        var safeCaret = Math.Clamp(caretIndex, 0, safeText.Length);
        Text = safeText;
        CaretIndex = safeCaret;
    }

    private static Style CreateTransparentInputBorderStyle(Func<Selector?, Selector>? pseudo) =>
        new(x =>
        {
            Selector selector = Selectors.OfType(x, typeof(TextBox)).Class("syntaxSearchInput");
            if (pseudo is not null)
            {
                selector = pseudo(selector);
            }

            return selector.Template().OfType<Border>().Name("PART_BorderElement");
        })
        {
            Setters =
            {
                new Setter(Border.BackgroundProperty, Brushes.Transparent),
                new Setter(Border.BorderBrushProperty, Brushes.Transparent),
                new Setter(Border.BorderThicknessProperty, new Thickness(0)),
            },
        };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty && !_syncingText)
        {
            _syncingText = true;
            try
            {
                var value = change.GetNewValue<string>() ?? string.Empty;
                _inputBox.Text = value;
                UpdateHighlightRuns(value);
            }
            finally
            {
                _syncingText = false;
            }
        }
        else if (change.Property == PlaceholderTextProperty)
        {
            _inputBox.PlaceholderText = change.GetNewValue<string>();
        }
        else if (change.Property == HasValidationErrorProperty)
        {
            UpdateBorderAndCaret();
        }
        else if (change.Property == CaretIndexProperty && !_syncingCaret)
        {
            _syncingCaret = true;
            try
            {
                var next = Math.Clamp(change.GetNewValue<int>(), 0, (_inputBox.Text ?? string.Empty).Length);
                if (_inputBox.CaretIndex != next)
                {
                    _inputBox.CaretIndex = next;
                }
            }
            finally
            {
                _syncingCaret = false;
            }
        }
    }

    private void UpdateBorderAndCaret()
    {
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        if (HasValidationError)
        {
            _frameBorder.BorderBrush = new SolidColorBrush(Color.Parse("#C62828"));
            _frameBorder.BorderThickness = new Thickness(1.5);
        }
        else
        {
            _frameBorder.BorderBrush = isDark
                ? new SolidColorBrush(Color.Parse("#525866"))
                : new SolidColorBrush(Color.Parse("#B8C0CC"));
            _frameBorder.BorderThickness = new Thickness(1);
        }

        _frameBorder.Background = isDark
            ? new SolidColorBrush(Color.Parse("#1F232A"))
            : new SolidColorBrush(Color.Parse("#FFFFFF"));
        _inputBox.CaretBrush = isDark
            ? new SolidColorBrush(Color.Parse("#F1F5F9"))
            : new SolidColorBrush(Color.Parse("#111827"));
        UpdateSelectionBrush();
    }

    private void UpdateSelectionBrush()
    {
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        _inputBox.SelectionBrush = _inputBox.IsFocused
            ? GetSelectionBrush(isDark)
            : Brushes.Transparent;
    }

    public static IBrush GetSelectionBrush(bool isDark) =>
        new SolidColorBrush(Color.Parse(isDark ? "#2563EB" : "#1D4ED8"));

    public static IBrush GetSelectionForegroundBrush() => Brushes.White;

    private void UpdateHighlightRuns(string text)
    {
        var inlines = _highlightLayer.Inlines;
        if (inlines is null)
        {
            return;
        }

        inlines.Clear();
        if (string.IsNullOrEmpty(text))
        {
            CurrentSyntaxSpans = Array.Empty<SearchSyntaxSpan>();
            return;
        }

        var parsed = SearchQueryParser.Parse(text);
        CurrentSyntaxSpans = parsed.SyntaxSpans;

        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        var defaultBrush = new SolidColorBrush(Color.Parse(isDark ? "#E5E7EB" : "#111827"));
        var hasVisibleSelection = _inputBox.IsFocused && _inputBox.SelectionStart != _inputBox.SelectionEnd;
        var selStart = Math.Clamp(Math.Min(_inputBox.SelectionStart, _inputBox.SelectionEnd), 0, text.Length);
        var selEnd = Math.Clamp(Math.Max(_inputBox.SelectionStart, _inputBox.SelectionEnd), 0, text.Length);
        var selectionForeground = GetSelectionForegroundBrush();

        var pos = 0;
        foreach (var span in parsed.SyntaxSpans)
        {
            if (span.Start < pos || span.Start >= text.Length || span.Length <= 0)
            {
                continue;
            }

            if (span.Start > pos)
            {
                AddRunsWithSelection(
                    inlines,
                    text,
                    pos,
                    span.Start - pos,
                    defaultBrush,
                    FontWeight.Normal,
                    null,
                    hasVisibleSelection,
                    selStart,
                    selEnd,
                    selectionForeground);
            }

            var len = Math.Min(span.Length, text.Length - span.Start);
            var weight = span.Kind is SearchSyntaxTokenKind.Tag or SearchSyntaxTokenKind.Exclusion or SearchSyntaxTokenKind.AndKeyword
                ? FontWeight.SemiBold
                : FontWeight.Normal;
            var decorations = span.Kind == SearchSyntaxTokenKind.Error
                ? TextDecorations.Underline
                : null;

            AddRunsWithSelection(
                inlines,
                text,
                span.Start,
                len,
                GetTokenBrush(span.Kind, isDark),
                weight,
                decorations,
                hasVisibleSelection,
                selStart,
                selEnd,
                selectionForeground);
            pos = span.Start + len;
        }

        if (pos < text.Length)
        {
            AddRunsWithSelection(
                inlines,
                text,
                pos,
                text.Length - pos,
                defaultBrush,
                FontWeight.Normal,
                null,
                hasVisibleSelection,
                selStart,
                selEnd,
                selectionForeground);
        }
    }

    private static void AddRunsWithSelection(
        InlineCollection inlines,
        string text,
        int start,
        int length,
        IBrush normalBrush,
        FontWeight fontWeight,
        TextDecorationCollection? textDecorations,
        bool hasSelection,
        int selStart,
        int selEnd,
        IBrush selectionForeground)
    {
        if (length <= 0)
        {
            return;
        }

        var end = start + length;
        if (!hasSelection || selEnd <= start || selStart >= end)
        {
            inlines.Add(CreateRun(text.Substring(start, length), normalBrush, fontWeight, textDecorations));
            return;
        }

        var overlapStart = Math.Max(start, selStart);
        var overlapEnd = Math.Min(end, selEnd);

        if (overlapStart > start)
        {
            inlines.Add(CreateRun(text.Substring(start, overlapStart - start), normalBrush, fontWeight, textDecorations));
        }

        if (overlapEnd > overlapStart)
        {
            inlines.Add(CreateRun(text.Substring(overlapStart, overlapEnd - overlapStart), selectionForeground, fontWeight, textDecorations));
        }

        if (overlapEnd < end)
        {
            inlines.Add(CreateRun(text.Substring(overlapEnd, end - overlapEnd), normalBrush, fontWeight, textDecorations));
        }
    }

    private static Run CreateRun(
        string slice,
        IBrush foreground,
        FontWeight fontWeight,
        TextDecorationCollection? textDecorations)
    {
        var run = new Run(slice)
        {
            Foreground = foreground,
            FontWeight = fontWeight,
        };
        if (textDecorations is not null)
        {
            run.TextDecorations = textDecorations;
        }

        return run;
    }

    public static IBrush GetTokenBrush(SearchSyntaxTokenKind kind, bool isDark)
    {
        // High-contrast token colors (>= 4.5:1 on both dark #1F232A and light #FFFFFF backgrounds).
        var hex = (kind, isDark) switch
        {
            (SearchSyntaxTokenKind.Tag, false) => "#0369A1",
            (SearchSyntaxTokenKind.Tag, true) => "#38BDF8",
            (SearchSyntaxTokenKind.Exclusion, false) => "#B91C1C",
            (SearchSyntaxTokenKind.Exclusion, true) => "#FCA5A5",
            (SearchSyntaxTokenKind.Operator, false) => "#6D28D9",
            (SearchSyntaxTokenKind.Operator, true) => "#C4B5FD",
            (SearchSyntaxTokenKind.Value, false) => "#047857",
            (SearchSyntaxTokenKind.Value, true) => "#6EE7B7",
            (SearchSyntaxTokenKind.QuotedPhrase, false) => "#B45309",
            (SearchSyntaxTokenKind.QuotedPhrase, true) => "#FCD34D",
            (SearchSyntaxTokenKind.AndKeyword, false) => "#4338CA",
            (SearchSyntaxTokenKind.AndKeyword, true) => "#A5B4FC",
            (SearchSyntaxTokenKind.Error, false) => "#C62828",
            (SearchSyntaxTokenKind.Error, true) => "#F87171",
            (_, false) => "#111827",
            (_, true) => "#E5E7EB",
        };
        return new SolidColorBrush(Color.Parse(hex));
    }
}
