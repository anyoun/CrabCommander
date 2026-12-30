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
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

/// <summary>
/// Hotlist overlay (<c>Ctrl+D</c> / <c>Cmd+D</c>) for filtering, opening, reordering,
/// renaming, and deleting per-server bookmarks without losing keyboard focus in the active pane.
/// </summary>
public partial class BookmarksOverlayView : UserControl
{
    private IInputElement? _focusBeforeOpen;
    private BookmarksViewModel? _boundViewModel;

    static BookmarksOverlayView()
    {
        IsVisibleProperty.Changed.AddClassHandler<BookmarksOverlayView>((view, change) =>
        {
            if (change.NewValue is true)
            {
                view.RememberFocus();
                view.FocusFilterBox();
            }
            else
            {
                view.RestoreFocus();
            }
        });
    }

    public BookmarksOverlayView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => RebindViewModel(DataContext as BookmarksViewModel);
        RebindViewModel(DataContext as BookmarksViewModel);
    }

    private BookmarksViewModel? ViewModel => DataContext as BookmarksViewModel;

    private void RebindViewModel(BookmarksViewModel? next)
    {
        if (ReferenceEquals(_boundViewModel, next))
        {
            return;
        }

        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _boundViewModel = next;
        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BookmarksViewModel.IsRenaming))
        {
            if (ViewModel?.IsRenaming == true)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    RenameBox.Focus();
                    RenameBox.SelectAll();
                }, DispatcherPriority.Loaded);
            }
            else if (ViewModel?.IsOpen == true)
            {
                FocusFilterBox();
            }
        }
    }

    private void FocusFilterBox() =>
        Dispatcher.UIThread.Post(() => FilterBox.Focus(), DispatcherPriority.Loaded);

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

    private void OnOutsidePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && IsInside(source, BookmarksPanel))
        {
            return;
        }

        if (ViewModel is { IsOpen: true } vm)
        {
            vm.Close();
        }
    }

    private void OnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                vm.Close();
                e.Handled = true;
                break;
            case Key.Up:
                vm.MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Down:
                vm.MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Enter:
                vm.RunSelected(openInNewTab: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                e.Handled = true;
                break;
        }
    }

    private void OnRenameKeyDown(object? sender, KeyEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            vm.CommitRename();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.CancelRename();
            e.Handled = true;
        }
    }

    private void OnListDoubleTapped(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }

        ViewModel?.RunSelected();
    }

    private static bool IsInside(Visual source, Visual container)
        => ReferenceEquals(source, container) || container.IsVisualAncestorOf(source);
}
