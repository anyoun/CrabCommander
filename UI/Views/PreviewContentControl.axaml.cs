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

using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CrabCommander.UI.Preview;

namespace CrabCommander.UI.Views;

public partial class PreviewContentControl : UserControl
{
    public static readonly StyledProperty<bool> IsQuickViewProperty =
        AvaloniaProperty.Register<PreviewContentControl, bool>(nameof(IsQuickView));

    private PreviewViewModel? _boundViewModel;

    public PreviewContentControl()
    {
        InitializeComponent();
        UpdateQuickViewChrome();
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);

        DataContextChanged += (_, _) => BindViewModel();
        ImageScrollViewer.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0 && e.NewSize.Height > 0 && _boundViewModel?.IsImageMode == true)
            {
                _boundViewModel.UpdateImageViewportSize(e.NewSize.Width, e.NewSize.Height);
            }
        };
        PdfScrollViewer.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0 && e.NewSize.Height > 0 && _boundViewModel?.IsPdfMode == true)
            {
                _boundViewModel.UpdateImageViewportSize(e.NewSize.Width, e.NewSize.Height);
            }
        };
        VideoFrameScrollViewer.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0 && e.NewSize.Height > 0 && _boundViewModel?.IsVideoExpandedVisible == true)
            {
                _boundViewModel.UpdateImageViewportSize(e.NewSize.Width, e.NewSize.Height);
            }
        };
        VideoGridScrollViewer.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
            {
                _boundViewModel?.UpdateVideoViewportSize(e.NewSize.Width, e.NewSize.Height);
            }
        };
        FindBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && DataContext is PreviewViewModel vm)
            {
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    if (vm.FindPreviousCommand.CanExecute(null))
                    {
                        vm.FindPreviousCommand.Execute(null);
                    }
                }
                else if (vm.FindNextCommand.CanExecute(null))
                {
                    vm.FindNextCommand.Execute(null);
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && DataContext is PreviewViewModel escVm)
            {
                escVm.CloseFindCommand.Execute(null);
                e.Handled = true;
            }
        };
    }

    public bool IsQuickView
    {
        get => GetValue(IsQuickViewProperty);
        set => SetValue(IsQuickViewProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsQuickViewProperty)
        {
            UpdateQuickViewChrome();
        }
    }

    private void UpdateQuickViewChrome()
    {
        var isQuickView = IsQuickView;
        FloatingHeaderInfo.IsVisible = !isQuickView;
        QuickViewHeaderInfo.IsVisible = isQuickView;
        CloseQuickViewButton.IsVisible = isQuickView;
        SandboxBadgeLabel.IsVisible = !isQuickView;
        OpenExternallyFullLabel.IsVisible = !isQuickView;
        OpenExternallyCompactLabel.IsVisible = isQuickView;
    }

    private async void OnCopyPathClick(object? sender, RoutedEventArgs e)
    {
        if (_boundViewModel is null || string.IsNullOrEmpty(_boundViewModel.FullPath))
        {
            return;
        }

        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(_boundViewModel.FullPath);
        }

        _boundViewModel.NotifyPathCopied();
    }

    private void BindViewModel()
    {
        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _boundViewModel = DataContext as PreviewViewModel;
        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged += OnViewModelPropertyChanged;
            if (_boundViewModel.IsPdfMode && PdfScrollViewer.Bounds.Width > 0 && PdfScrollViewer.Bounds.Height > 0)
            {
                _boundViewModel.UpdateImageViewportSize(PdfScrollViewer.Bounds.Width, PdfScrollViewer.Bounds.Height);
            }
            else if (_boundViewModel.IsVideoExpandedVisible && VideoFrameScrollViewer.Bounds.Width > 0 && VideoFrameScrollViewer.Bounds.Height > 0)
            {
                _boundViewModel.UpdateImageViewportSize(VideoFrameScrollViewer.Bounds.Width, VideoFrameScrollViewer.Bounds.Height);
            }
            else
            {
                _boundViewModel.UpdateImageViewportSize(ImageScrollViewer.Bounds.Width, ImageScrollViewer.Bounds.Height);
            }

            if (VideoGridScrollViewer.Bounds.Width > 0 && VideoGridScrollViewer.Bounds.Height > 0)
            {
                _boundViewModel.UpdateVideoViewportSize(VideoGridScrollViewer.Bounds.Width, VideoGridScrollViewer.Bounds.Height);
            }
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && DataContext is PreviewViewModel vm && vm.IsFindSupported)
        {
            var isCommand = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
            if (isCommand && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt))
            {
                if (vm.IsFindBarOpen && FindBox.IsFocused)
                {
                    vm.IsFindBarOpen = false;
                }
                else
                {
                    vm.IsFindBarOpen = true;
                    Dispatcher.UIThread.Post(() =>
                    {
                        FindBox.Focus();
                        FindBox.SelectAll();
                    }, DispatcherPriority.Input);
                }
                e.Handled = true;
            }
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PreviewViewModel.IsFindBarOpen))
        {
            if (_boundViewModel?.IsFindBarOpen == true)
            {
                Dispatcher.UIThread.Post(() => FindBox.Focus(), DispatcherPriority.Loaded);
            }
            else if (FindBox.IsFocused)
            {
                Focus();
            }
        }
        else if (args.PropertyName == nameof(PreviewViewModel.JumpSelectionVersion) && _boundViewModel is not null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                PreviewTextBox.CaretIndex = _boundViewModel.SelectionStart;
                PreviewTextBox.SelectionStart = _boundViewModel.SelectionStart;
                PreviewTextBox.SelectionEnd = _boundViewModel.SelectionEnd;
            }, DispatcherPriority.Input);
        }
        else if (args.PropertyName == nameof(PreviewViewModel.IsVideoExpandedVisible)
                 && _boundViewModel?.IsVideoExpandedVisible == true
                 && VideoFrameScrollViewer.Bounds.Width > 0
                 && VideoFrameScrollViewer.Bounds.Height > 0)
        {
            _boundViewModel.UpdateImageViewportSize(VideoFrameScrollViewer.Bounds.Width, VideoFrameScrollViewer.Bounds.Height);
        }
        else if (args.PropertyName == nameof(PreviewViewModel.IsVideoGridVisible)
                 && _boundViewModel?.IsVideoGridVisible == true
                 && VideoGridScrollViewer.Bounds.Width > 0
                 && VideoGridScrollViewer.Bounds.Height > 0)
        {
            _boundViewModel.UpdateVideoViewportSize(VideoGridScrollViewer.Bounds.Width, VideoGridScrollViewer.Bounds.Height);
        }
    }
}
