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

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace CrabCommander.UI.Views;

public partial class SelectionPatternDialogView : Window
{
    private bool _suppressInitialTriggerChar;

    public SelectionPatternDialogView()
    {
        InitializeComponent();

        // Guard against a late native WM_CHAR / TextInput ('+' or '-') delivered
        // to the newly focused modal dialog right after Num + / Num - opens it.
        // Any real keystroke or pointer interaction inside the dialog clears the guard.
        AddHandler(InputElement.KeyDownEvent, OnPreviewUserInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.PointerPressedEvent, OnPreviewUserInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.TextInputEvent, OnPreviewTextInput, RoutingStrategies.Tunnel);

        // Post at Input priority so any queued TextInput event from the triggering
        // numpad '+' / '-' keystroke resolves before PatternBox receives focus and
        // selects its initial pattern.
        Opened += (_, _) =>
        {
            _suppressInitialTriggerChar = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsVisible)
                {
                    return;
                }

                PatternBox.Focus();
                PatternBox.SelectAll();
            }, DispatcherPriority.Input);
        };
    }

    private void OnPreviewUserInput(object? sender, RoutedEventArgs e)
    {
        _suppressInitialTriggerChar = false;
    }

    private void OnPreviewTextInput(object? sender, TextInputEventArgs e)
    {
        if (!_suppressInitialTriggerChar)
        {
            return;
        }

        _suppressInitialTriggerChar = false;
        if (e.Text is "+" or "-")
        {
            e.Handled = true;
        }
    }

    private void OnRecentPatternChipClick(object? sender, RoutedEventArgs e)
    {
        // Defer until Loaded priority so Button.OnClick finishes executing
        // ApplyRecentPatternCommand and updating PatternBox.Text before moving the caret.
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVisible)
            {
                return;
            }

            PatternBox.Focus();
            var length = PatternBox.Text?.Length ?? 0;
            PatternBox.SelectionStart = length;
            PatternBox.SelectionEnd = length;
            PatternBox.CaretIndex = length;
        }, DispatcherPriority.Loaded);
    }
}
