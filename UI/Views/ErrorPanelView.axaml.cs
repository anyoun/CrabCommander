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
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

public partial class ErrorPanelView : UserControl
{
	public ErrorPanelView()
	{
		InitializeComponent();
	}

	/// <summary>
	/// Copy all: everything the panel is showing, as one block. Written straight to the clipboard
	/// rather than by selecting the detail box: that box lives behind a collapsed details flap, and
	/// a control that is not on screen will not take the selection a copy needs.
	/// </summary>
	private async void OnCopyAll(object? sender, RoutedEventArgs e)
	{
		if (DataContext is not ErrorDialogViewModel viewModel)
			return;

		if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
			await clipboard.SetTextAsync(viewModel.CopyAllText);
	}
}
