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
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

public partial class OpenWithDialogView : Window
{
    public OpenWithDialogView()
    {
        InitializeComponent();
        ChromeThemeResources.EnsureInitialized(Resources);
    }

    private void OnApplicationsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is OpenWithDialogViewModel { SelectedApplication: not null } vm &&
            vm.OkCommand is System.Windows.Input.ICommand cmd)
        {
            cmd.Execute(null);
        }
    }
}
