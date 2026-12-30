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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

/// <summary>
/// The palette overlay. Keyboard handling lives here because the palette is a list of commands,
/// not a dialog: Escape and a click outside both close it without running anything, Enter runs the
/// highlighted command. The click-outside handler sits on the full-window backdrop, so a click
/// that lands inside the palette panel is left to the list.
/// </summary>
public partial class CommandPaletteView : UserControl
{
    /// <summary>
    /// Whatever held the keyboard when the palette opened. The palette is an overlay, and taking
    /// focus from the panes is the only way to type in it - so this is the only record left of
    /// which pane, and which control inside that pane, the user was working in.
    /// </summary>
    private IInputElement? _focusBeforeOpen;

    static CommandPaletteView()
    {
        // Opening the palette means making this overlay visible, and that is also the moment its
        // query box has to take focus: nothing else hands it over, so without this the file list
        // underneath keeps focus and every keystroke is typed into it. Closing is the mirror image:
        // the keyboard goes back to whatever held it, otherwise the window is left with nothing
        // focused and the next keystroke goes nowhere at all.
        IsVisibleProperty.Changed.AddClassHandler<CommandPaletteView>((view, change) =>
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

    public CommandPaletteView()
    {
        InitializeComponent();
        ChromeThemeResources.EnsureInitialized(Resources);
        // Tunnel so Escape/Up/Down/Enter work whether focus is in QueryBox or ResultsList
        // (for instance after single-clicking a row in the list).
        AddHandler(KeyDownEvent, OnPaletteKeyDown, RoutingStrategies.Tunnel);
    }

    private CommandPaletteViewModel? ViewModel => DataContext as CommandPaletteViewModel;

    /// <summary>Posted rather than focused inline because <c>FocusManager</c> refuses to focus an element
    /// that is not yet effectively visible (<c>FocusManager.CanFocus</c>), and that flag settles
    /// after the visibility change has been processed.</summary>
    private void FocusQueryBox() =>
        Dispatcher.UIThread.Post(() => QueryBox.Focus(), DispatcherPriority.Loaded);

    private void RememberFocus() =>
        _focusBeforeOpen = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();

    /// <summary>
    /// Hands the keyboard back to the pane it came from. Focus is only moved to an element that is
    /// still on screen: a pane can have been reloaded while the palette was open, and focusing one
    /// that is no longer in the tree would leave the window with nothing focused - the bug this
    /// undoes.
    /// </summary>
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
        if (e.Source is Visual source && IsInside(source, PalettePanel))
        {
            return;
        }

        var viewModel = ViewModel;
        if (viewModel is { IsOpen: true })
        {
            viewModel.Close();
        }
    }

    private void OnPaletteKeyDown(object? sender, KeyEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is not { IsOpen: true })
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                viewModel.Close();
                e.Handled = true;
                break;
            case Key.Up:
                viewModel.MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Down:
                viewModel.MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Enter:
                viewModel.RunSelected();
                e.Handled = true;
                break;
        }
    }

    private void OnResultsDoubleTapped(object? sender, TappedEventArgs e) => ViewModel?.RunSelected();

    private static bool IsInside(Visual source, Visual ancestor)
    {
        for (Visual? current = source; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }
}
