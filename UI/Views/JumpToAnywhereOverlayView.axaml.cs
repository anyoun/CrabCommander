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
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

/// <summary>
/// TextBlock rendering fuzzy match character highlights from <see cref="MatchedIndices"/>.
/// </summary>
public sealed class JumpHighlightTextBlock : TextBlock
{
    public static readonly StyledProperty<string> SourceTextProperty =
        AvaloniaProperty.Register<JumpHighlightTextBlock, string>(nameof(SourceText), defaultValue: string.Empty);

    public static readonly StyledProperty<IReadOnlyList<int>?> MatchedIndicesProperty =
        AvaloniaProperty.Register<JumpHighlightTextBlock, IReadOnlyList<int>?>(nameof(MatchedIndices));

    static JumpHighlightTextBlock()
    {
        SourceTextProperty.Changed.AddClassHandler<JumpHighlightTextBlock>((tb, _) => tb.RebuildInlines());
        MatchedIndicesProperty.Changed.AddClassHandler<JumpHighlightTextBlock>((tb, _) => tb.RebuildInlines());
    }

    public string SourceText
    {
        get => GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public IReadOnlyList<int>? MatchedIndices
    {
        get => GetValue(MatchedIndicesProperty);
        set => SetValue(MatchedIndicesProperty, value);
    }

    private void RebuildInlines()
    {
        var text = SourceText ?? string.Empty;
        var indices = MatchedIndices;
        if (Inlines is null)
        {
            Text = text;
            return;
        }

        Inlines.Clear();
        if (text.Length == 0)
        {
            return;
        }

        if (indices is null || indices.Count == 0)
        {
            Inlines.Add(new Run(text));
            return;
        }

        var highlighted = new HashSet<int>(indices);
        IBrush? accent = null;
        if (Application.Current is not null && this.TryFindResource("DialogAccentBrush", ActualThemeVariant, out var res) && res is IBrush brush)
        {
            accent = brush;
        }

        var runStart = 0;
        var currentMatch = highlighted.Contains(0);
        for (var i = 1; i <= text.Length; i++)
        {
            var isMatch = i < text.Length && highlighted.Contains(i);
            if (i == text.Length || isMatch != currentMatch)
            {
                var segment = text[runStart..i];
                var run = new Run(segment);
                if (currentMatch)
                {
                    run.FontWeight = FontWeight.Bold;
                    if (accent is not null)
                    {
                        run.Foreground = accent;
                    }
                }

                Inlines.Add(run);
                runStart = i;
                currentMatch = isMatch;
            }
        }
    }
}

public partial class JumpToAnywhereOverlayView : UserControl
{
    private static readonly ILogger Logger = LoggerFactory.CreateLogger();
    private JumpToAnywhereViewModel? _boundVm;
    private IInputElement? _focusBeforeOpen;
    private int _resizeHorizontalSign;
    private bool _resizeBottom;
    private Point _resizeStartPoint;
    private double _resizeStartWidth;
    private double _resizeStartHeight;

    static JumpToAnywhereOverlayView()
    {
        IsVisibleProperty.Changed.AddClassHandler<JumpToAnywhereOverlayView>((view, change) =>
        {
            if (change.NewValue is true)
            {
                view.RememberFocus();
                view.FocusQueryBox();
            }
            else
            {
                view.RestoreFocus();
            }
        });
    }

    public JumpToAnywhereOverlayView()
    {
        InitializeComponent();
        ChromeThemeResources.EnsureInitialized(Resources);
        DataContextChanged += (_, _) => BindViewModel();

        // Tunnel at overlay root so Escape/Tab/Up/Down/Enter work after clicking a result row.
        AddHandler(KeyDownEvent, OnQueryKeyDown, RoutingStrategies.Tunnel);

        OutsideArea.SizeChanged += (_, e) => ClampOverlayToViewport(e.NewSize);

        WireGrip(LeftResizeGrip, horizontalSign: -1, bottom: false);
        WireGrip(RightResizeGrip, horizontalSign: +1, bottom: false);
        WireGrip(BottomResizeGrip, horizontalSign: 0, bottom: true);
        WireGrip(BottomLeftResizeGrip, horizontalSign: -1, bottom: true);
        WireGrip(BottomRightResizeGrip, horizontalSign: +1, bottom: true);
    }

    private void BindViewModel()
    {
        _boundVm = DataContext as JumpToAnywhereViewModel;
    }

    private void FocusQueryBox() =>
        Dispatcher.UIThread.Post(() =>
        {
            JumpQueryBox.Focus();
            JumpQueryBox.SelectAll();
        }, DispatcherPriority.Loaded);

    private void RememberFocus() =>
        _focusBeforeOpen = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();

    private void RestoreFocus()
    {
        var previous = _focusBeforeOpen;
        _focusBeforeOpen = null;

        if (previous is Visual visual
            && visual.IsAttachedToVisualTree()
            && visual.IsEffectivelyVisible
            && previous.Focus())
        {
            return;
        }

        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel main)
        {
            main.ActivePane.RequestFocus();
        }
    }

    private void ClampOverlayToViewport(Size bounds)
    {
        if (bounds.Width > 0)
        {
            OverlayPanel.MaxWidth = Math.Max(200, bounds.Width - 24);
        }

        if (bounds.Height > 0)
        {
            OverlayPanel.MaxHeight = Math.Max(160, bounds.Height - 64);
        }
    }

    private void OnOutsidePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, OutsideArea))
        {
            _boundVm?.Close();
            e.Handled = true;
        }
    }

    private void OnResultsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_boundVm is not null)
        {
            ObserveActivation(_boundVm.ActivateSelectedAsync());
            e.Handled = true;
        }
    }

    private void OnAllModeClick(object? sender, RoutedEventArgs e) => _boundVm?.SetMode(JumpScopeMode.All);
    private void OnFoldersModeClick(object? sender, RoutedEventArgs e) => _boundVm?.SetMode(JumpScopeMode.FoldersOnly);
    private void OnThisFolderModeClick(object? sender, RoutedEventArgs e) => _boundVm?.SetMode(JumpScopeMode.ThisFolder);

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundVm is not { IsOpen: true })
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                _boundVm.Close();
                e.Handled = true;
                break;
            case Key.Tab:
                _boundVm.CycleMode();
                e.Handled = true;
                break;
            case Key.Down:
                _boundVm.MoveSelection(1);
                ScrollSelectedIntoView();
                e.Handled = true;
                break;
            case Key.Up:
                _boundVm.MoveSelection(-1);
                ScrollSelectedIntoView();
                e.Handled = true;
                break;
            case Key.PageDown:
                _boundVm.MoveSelection(8);
                ScrollSelectedIntoView();
                e.Handled = true;
                break;
            case Key.PageUp:
                _boundVm.MoveSelection(-8);
                ScrollSelectedIntoView();
                e.Handled = true;
                break;
            case Key.Enter:
                var inOpposite = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
                var openDirectly = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                var asSearchTab = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
                ObserveActivation(_boundVm.ActivateSelectedAsync(inOpposite, openDirectly, asSearchTab));
                e.Handled = true;
                break;
        }
    }

    private static void ObserveActivation(System.Threading.Tasks.Task task)
    {
        _ = task.ContinueWith(
            t => Logger.Error($"Jump to Anywhere activation failed: {t.Exception?.GetBaseException().Message}"),
            System.Threading.CancellationToken.None,
            System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted,
            System.Threading.Tasks.TaskScheduler.Default);
    }

    private void ScrollSelectedIntoView()
    {
        if (_boundVm?.SelectedItem is { } item)
        {
            JumpResultsList.ScrollIntoView(item);
        }
    }

    private void WireGrip(Control grip, int horizontalSign, bool bottom)
    {
        grip.PointerPressed += (_, e) =>
        {
            if (_boundVm is null || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
            {
                return;
            }

            _resizeHorizontalSign = horizontalSign;
            _resizeBottom = bottom;
            _resizeStartPoint = e.GetPosition(OutsideArea);
            _resizeStartWidth = _boundVm.OverlayWidth;
            _resizeStartHeight = _boundVm.OverlayHeight;
            e.Pointer.Capture(grip);
            e.Handled = true;
        };

        grip.PointerMoved += (_, e) =>
        {
            if (_boundVm is null || (_resizeHorizontalSign == 0 && !_resizeBottom))
            {
                return;
            }

            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
            {
                _resizeHorizontalSign = 0;
                _resizeBottom = false;
                e.Pointer.Capture(null);
                return;
            }

            var current = e.GetPosition(OutsideArea);
            var dx = current.X - _resizeStartPoint.X;
            var dy = current.Y - _resizeStartPoint.Y;

            // Horizontal resize doubles delta so the centered overlay expands/shrinks symmetrically.
            var nextWidth = _resizeHorizontalSign != 0
                ? _resizeStartWidth + (_resizeHorizontalSign * 2.0 * dx)
                : _resizeStartWidth;
            var nextHeight = _resizeBottom
                ? _resizeStartHeight + dy
                : _resizeStartHeight;

            _boundVm.ApplyResize(nextWidth, nextHeight);
            e.Handled = true;
        };

        grip.PointerReleased += (_, e) =>
        {
            if (_resizeHorizontalSign == 0 && !_resizeBottom)
            {
                return;
            }

            _resizeHorizontalSign = 0;
            _resizeBottom = false;
            e.Pointer.Capture(null);
            _boundVm?.CommitSize();
            e.Handled = true;
        };

        grip.PointerCaptureLost += (_, _) =>
        {
            _resizeHorizontalSign = 0;
            _resizeBottom = false;
        };
    }
}
