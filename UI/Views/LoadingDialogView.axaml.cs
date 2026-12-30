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
using Avalonia.Styling;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

public partial class LoadingDialogView : Window
{
    public LoadingDialogView()
    {
        InitializeComponent();

        DataContextChanged += (_, _) => ApplyThemeVariant();
        ApplyThemeVariant();

        Opened += (_, _) =>
        {
            if (DataContext is LoadingDialogViewModel { IsFinished: true })
            {
                Close();
            }
        };

        Closing += (_, _) =>
        {
            if (DataContext is LoadingDialogViewModel { IsFinished: false } vm)
            {
                vm.RequestCancel();
            }
        };
    }

    private void ApplyThemeVariant()
    {
        if (DataContext is LoadingDialogViewModel vm)
        {
            RequestedThemeVariant = vm.IsDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
        }
    }
}
