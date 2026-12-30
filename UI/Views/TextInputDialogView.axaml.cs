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
using Avalonia.Controls;
using Avalonia.Input;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

public partial class TextInputDialogView : Window
{
    public TextInputDialogView()
    {
        InitializeComponent();

        // Apply the requested initial selection (all text for New Folder; stem-only for Rename
        // of regular files) and support pressing Shift+F6 / F2 inside the box to toggle between
        // stem selection and full-name selection.
        Opened += (_, _) =>
        {
            var box = this.FindControl<TextBox>("Input");
            if (box is null)
            {
                return;
            }

            box.Focus();
            if (DataContext is TextInputDialogViewModel vm)
            {
                var length = box.Text?.Length ?? 0;
                box.SelectionStart = Math.Clamp(vm.InitialSelectionStart, 0, length);
                box.SelectionEnd = Math.Clamp(vm.InitialSelectionEnd, box.SelectionStart, length);
            }
            else
            {
                box.SelectAll();
            }
        };

        var input = this.FindControl<TextBox>("Input");
        if (input is not null)
        {
            input.KeyDown += OnInputKeyDown;
        }
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || DataContext is not TextInputDialogViewModel vm)
        {
            return;
        }

        var isToggleKey = (e.Key == Key.F6 && e.KeyModifiers == KeyModifiers.Shift)
            || (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None);
        if (!isToggleKey)
        {
            return;
        }

        var textLength = box.Text?.Length ?? 0;
        var selStart = Math.Min(box.SelectionStart, box.SelectionEnd);
        var selEnd = Math.Max(box.SelectionStart, box.SelectionEnd);
        var isFullSelected = selStart == 0 && selEnd == textLength;

        if (isFullSelected && vm.HasPartialInitialSelection && string.Equals(box.Text, vm.InitialText, System.StringComparison.Ordinal))
        {
            box.SelectionStart = vm.InitialSelectionStart;
            box.SelectionEnd = vm.InitialSelectionEnd;
        }
        else
        {
            box.SelectAll();
        }

        e.Handled = true;
    }
}
