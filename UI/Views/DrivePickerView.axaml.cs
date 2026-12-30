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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

/// <summary>
/// Overlay for picking a server drive or mounted volume (<c>Alt+F1</c> / <c>Alt+F2</c>),
/// supporting fuzzy type-to-filter, cursor navigation, single-click selection, and focus restoration.
/// </summary>
public partial class DrivePickerView : UserControl
{
    private IInputElement? _focusBeforeOpen;

    static DrivePickerView()
    {
        IsVisibleProperty.Changed.AddClassHandler<DrivePickerView>((view, change) =>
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

    public DrivePickerView()
    {
        InitializeComponent();
    }

    private DrivePickerViewModel? ViewModel => DataContext as DrivePickerViewModel;

    private void FocusFilterBox() =>
        Dispatcher.UIThread.Post(() =>
        {
            FilterBox.Focus();
            FilterBox.SelectAll();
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

    private void OnOutsidePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && IsInside(source, DrivePickerPanel))
        {
            return;
        }

        if (ViewModel is { IsOpen: true } vm)
        {
            vm.Close();
        }
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => ViewModel?.Close();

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
                _ = vm.RunSelectedAsync();
                e.Handled = true;
                break;
        }
    }

    private void OnListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }

        var listItem = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (listItem?.DataContext is DriveItemViewModel item && ViewModel is { IsOpen: true } vm)
        {
            _ = vm.RunItemAsync(item);
            e.Handled = true;
        }
    }

    private static bool IsInside(Visual source, Visual container)
        => ReferenceEquals(source, container) || container.IsVisualAncestorOf(source);
}
