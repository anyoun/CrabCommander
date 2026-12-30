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
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

public partial class OperationFailureDialogView : Window
{
    public OperationFailureDialogView()
    {
        InitializeComponent();

        Opened += (_, _) =>
        {
            this.FindControl<Button>("OkButton")?.Focus(NavigationMethod.Tab);
        };
    }

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not OperationFailureDialogViewModel vm)
        {
            return;
        }

        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(vm.CopyText);
        }
    }
}
