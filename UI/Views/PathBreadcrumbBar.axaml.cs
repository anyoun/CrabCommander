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
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using UI.Utils;

namespace CrabCommander.UI.Views;

public partial class PathBreadcrumbBar : UserControl
{
    private static readonly ILogger Logger = LoggerFactory.CreateLogger();
    private const double SeparatorWidth = 11;
    private static readonly FontFamily NunitoFont = new("avares://UI/Assets/Fonts#Nunito");

    private PaneViewModel? _boundPane;
    private IReadOnlyList<BreadcrumbSegment> _segments = Array.Empty<BreadcrumbSegment>();
    private readonly List<Button> _childButtons = [];
    private readonly List<Control> _childSeparators = [];
    private readonly List<double> _childWidths = [];
    private double _rootSplitWidth = 56;
    private double _overflowButtonWidth = 28;
    private int _firstVisibleChildIndex;
    private int _contextMenuRequestVersion;

    public PathBreadcrumbBar()
    {
        InitializeComponent();

        BreadcrumbsArea.SizeChanged += (_, _) => UpdateOverflowLayout();
        SizeChanged += (_, _) => UpdateOverflowLayout();
        Loaded += (_, _) =>
        {
            MeasureOverflowButtonWidth();
            RebuildBreadcrumbs();
        };

        AddHandler(PointerPressedEvent, OnPathBarPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(ContextRequestedEvent, OnPathBarContextRequested);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_boundPane is not null)
        {
            _boundPane.PropertyChanged -= OnPanePropertyChanged;
        }

        _boundPane = DataContext as PaneViewModel;

        if (_boundPane is not null)
        {
            _boundPane.PropertyChanged += OnPanePropertyChanged;
        }

        RebuildBreadcrumbs();
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PaneViewModel.Breadcrumbs))
        {
            RebuildBreadcrumbs();
        }
        else if (e.PropertyName == nameof(PaneViewModel.IsEditingPath) && _boundPane?.IsEditingPath == false)
        {
            Dispatcher.UIThread.Post(UpdateOverflowLayout, DispatcherPriority.Loaded);
        }
    }

    private void MeasureOverflowButtonWidth()
    {
        var wasVisible = OverflowButton.IsVisible;
        OverflowButton.IsVisible = true;
        OverflowButton.Measure(Size.Infinity);
        var measuredOverflow = OverflowButton.DesiredSize.Width;
        OverflowButton.IsVisible = wasVisible;

        var dotsText = new FormattedText(
            "...",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(NunitoFont, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal),
            13,
            Brushes.Black);
        _overflowButtonWidth = Math.Max(measuredOverflow, Math.Ceiling(dotsText.Width) + 12);
    }

    private void RebuildBreadcrumbs()
    {
        SegmentsPanel.Children.Clear();
        _childButtons.Clear();
        _childSeparators.Clear();
        _childWidths.Clear();

        _segments = _boundPane?.Breadcrumbs ?? Array.Empty<BreadcrumbSegment>();
        if (_segments.Count == 0)
        {
            RootDriveSplitGroup.IsVisible = false;
            RootTrailingChevron.IsVisible = false;
            OverflowButton.IsVisible = false;
            _firstVisibleChildIndex = 0;
            return;
        }

        MeasureOverflowButtonWidth();

        var rootSegment = _segments[0];
        RootDriveSplitGroup.IsVisible = true;
        RootDriveSegmentButton.Tag = rootSegment;
        RootDriveLabelText.Text = rootSegment.Name;
        RootDriveLabelText.FontWeight = rootSegment.IsCurrent ? FontWeight.SemiBold : FontWeight.Normal;
        RootTrailingChevron.IsVisible = _segments.Count > 1;

        RootDriveSplitGroup.Measure(Size.Infinity);
        var formattedRoot = new FormattedText(
            rootSegment.Name,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(NunitoFont, FontStyle.Normal, RootDriveLabelText.FontWeight, FontStretch.Normal),
            12.5,
            Brushes.Black);
        _rootSplitWidth = Math.Max(RootDriveSplitGroup.DesiredSize.Width, Math.Ceiling(formattedRoot.Width) + 48);

        for (var i = 1; i < _segments.Count; i++)
        {
            var segment = _segments[i];
            var separator = CreateChevronSeparator();

            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = segment.Name,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                Tag = segment,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Focusable = false,
                IsTabStop = false,
                FontWeight = segment.IsCurrent ? FontWeight.SemiBold : FontWeight.Normal,
                IsVisible = true,
            };
            button.Classes.Add("breadcrumbSegment");
            button.Click += OnBreadcrumbButtonClick;

            SegmentsPanel.Children.Add(separator);
            SegmentsPanel.Children.Add(button);

            // Measure after attaching to visual tree so breadcrumb styles resolve cleanly.
            button.Measure(Size.Infinity);
            var formatted = new FormattedText(
                segment.Name,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(NunitoFont, FontStyle.Normal, button.FontWeight, FontStretch.Normal),
                13,
                Brushes.Black);
            var width = Math.Max(button.DesiredSize.Width, Math.Ceiling(formatted.Width) + 12);

            _childSeparators.Add(separator);
            _childButtons.Add(button);
            _childWidths.Add(width);
        }

        UpdateOverflowLayout();
    }

    private static Viewbox CreateChevronSeparator()
    {
        var chevron = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M 4.5,2.5 L 8,6 L 4.5,9.5"),
            StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };
        chevron[!Shape.StrokeProperty] = new DynamicResourceExtension("NavBarForegroundBrush");

        var canvas = new Canvas
        {
            Width = 12,
            Height = 12,
        };
        canvas.Children.Add(chevron);

        return new Viewbox
        {
            Width = 9,
            Height = 9,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1, 0),
            Opacity = 0.38,
            IsHitTestVisible = false,
            Child = canvas,
        };
    }

    private void UpdateOverflowLayout()
    {
        if (_segments.Count <= 1 || _childButtons.Count != _segments.Count - 1)
        {
            OverflowButton.IsVisible = false;
            RootTrailingChevron.IsVisible = false;
            _firstVisibleChildIndex = 0;
            return;
        }

        RootTrailingChevron.IsVisible = true;

        var availableWidth = BreadcrumbsArea.Bounds.Width;
        if (availableWidth <= 0 && Bounds.Width > 0)
        {
            var editWidth = EditPathIconButton.Bounds.Width > 0
                ? EditPathIconButton.Bounds.Width
                : Math.Max(EditPathIconButton.DesiredSize.Width, 24);
            availableWidth = Math.Max(0, Bounds.Width - editWidth);
        }

        if (availableWidth <= 0)
        {
            OverflowButton.IsVisible = false;
            _firstVisibleChildIndex = 0;
            for (var i = 0; i < _childButtons.Count; i++)
            {
                _childButtons[i].IsVisible = true;
                // RootTrailingChevron draws the chevron between RootDriveSplitGroup and child[0].
                _childSeparators[i].IsVisible = i > 0;
            }
            return;
        }

        var rootWidth = RootDriveSplitGroup.Bounds.Width > 0 ? RootDriveSplitGroup.Bounds.Width : _rootSplitWidth;
        var childAvailableWidth = Math.Max(0, availableWidth - rootWidth - SeparatorWidth - 18);

        var overflow = PathBreadcrumbParser.ComputeOverflow(
            _childWidths,
            childAvailableWidth,
            _overflowButtonWidth,
            SeparatorWidth);

        _firstVisibleChildIndex = overflow.FirstVisibleIndex;
        OverflowButton.IsVisible = overflow.HasOverflow;

        for (var i = 0; i < _childButtons.Count; i++)
        {
            var visible = i >= overflow.FirstVisibleIndex;
            _childButtons[i].IsVisible = visible;
            _childButtons[i].MaxWidth = double.PositiveInfinity;
            _childSeparators[i].IsVisible = visible && (i > overflow.FirstVisibleIndex || overflow.HasOverflow);
        }

        if (_childButtons.Count > 0)
        {
            var reservedLeft = overflow.HasOverflow ? _overflowButtonWidth + SeparatorWidth : 0;
            var maxLastWidth = Math.Max(48, childAvailableWidth - reservedLeft);
            if (overflow.FirstVisibleIndex == _childButtons.Count - 1 && _childWidths[^1] > maxLastWidth)
            {
                _childButtons[^1].MaxWidth = maxLastWidth;
            }
        }
    }

    private void OnRootDriveSegmentClick(object? sender, RoutedEventArgs e)
    {
        if (_boundPane is null || RootDriveSegmentButton.Tag is not BreadcrumbSegment segment)
        {
            return;
        }

        e.Handled = true;
        if (segment.IsCurrent)
        {
            _boundPane.Refresh();
            _boundPane.RequestFocus();
            return;
        }

        _boundPane.NavigateToPath(segment.FullPath);
        _boundPane.RequestFocus();
    }

    private void OnRootDrivePickerClick(object? sender, RoutedEventArgs e)
    {
        if (_boundPane is null)
        {
            return;
        }

        e.Handled = true;
        if (_boundPane.OpenDrivePickerCommand.CanExecute(null))
        {
            _boundPane.OpenDrivePickerCommand.Execute(null);
        }
    }

    private void OnBreadcrumbButtonClick(object? sender, RoutedEventArgs e)
    {
        if (_boundPane is null || sender is not Button { Tag: BreadcrumbSegment segment })
        {
            return;
        }

        e.Handled = true;
        if (segment.IsCurrent)
        {
            _boundPane.Refresh();
            _boundPane.RequestFocus();
            return;
        }

        _boundPane.NavigateToPath(segment.FullPath);
        _boundPane.RequestFocus();
    }

    private void OnOverflowButtonClick(object? sender, RoutedEventArgs e)
    {
        if (_boundPane is null || _firstVisibleChildIndex <= 0)
        {
            return;
        }

        e.Handled = true;
        var specs = new List<MenuItemSpec>(_firstVisibleChildIndex);
        for (var i = 1; i <= _firstVisibleChildIndex && i < _segments.Count; i++)
        {
            var seg = _segments[i];
            specs.Add(new MenuItemSpec
            {
                Header = seg.Name,
                IconGlyph = UiIcons.FolderOpen,
                Command = new ActionCommand<object>(_ =>
                {
                    _boundPane.NavigateToPath(seg.FullPath);
                    _boundPane.RequestFocus();
                }),
            });
        }

        MenuBarBuilder.OpenTransientContextMenu(OverflowButton, specs, PlacementMode.BottomEdgeAlignedLeft);
    }

    private void OnEditPathButtonClick(object? sender, RoutedEventArgs e)
    {
        if (_boundPane is null)
        {
            return;
        }

        e.Handled = true;
        _boundPane.BeginEditPath();
    }

    private void OnEmptySpacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_boundPane is null)
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.Source is Visual source && IsInsideButton(source))
        {
            return;
        }

        _boundPane.BeginEditPath();
        e.Handled = true;
    }

    private static bool IsInsideButton(Visual source)
    {
        for (Visual? current = source; current is not null; current = current.GetVisualParent())
        {
            if (current is Button)
            {
                return true;
            }
        }

        return false;
    }

    private void OnPathBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_boundPane is null)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            return;
        }

        e.Handled = true;
        _ = OpenPathBarContextMenuAsync(_boundPane);
    }

    private void OnPathBarContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(this, out _))
        {
            e.Handled = true;
            return;
        }

        if (_boundPane is not null)
        {
            e.Handled = true;
            _ = OpenPathBarContextMenuAsync(_boundPane);
        }
    }

    private async Task OpenPathBarContextMenuAsync(PaneViewModel pane)
    {
        var version = ++_contextMenuRequestVersion;
        try
        {
            var clipboardText = await GetClipboardTextAsync();
            if (version != _contextMenuRequestVersion ||
                !this.IsAttachedToVisualTree() ||
                !IsEffectivelyVisible ||
                !ReferenceEquals(_boundPane, pane))
            {
                return;
            }

            var specs = pane.BuildPathBarContextMenuSpecs(!string.IsNullOrWhiteSpace(clipboardText));
            MenuBarBuilder.OpenTransientContextMenu(this, specs);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to open path bar context menu: {ex.Message}");
        }
    }

    private async Task<string?> GetClipboardTextAsync()
    {
        if (this.FindAncestorOfType<MainView>()?.DataContext is MainViewModel main)
        {
            return await main.ClipboardService.GetTextAsync();
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return null;
        }

        try
        {
            return await clipboard.TryGetTextAsync();
        }
        catch
        {
            return null;
        }
    }
}
