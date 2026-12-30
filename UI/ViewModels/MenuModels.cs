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
using System.Collections.Generic;
using System.Windows.Input;

namespace CrabCommander.UI.ViewModels;

public sealed class MenuItemSpec
{
    public string Header { get; init; } = string.Empty;

    public ICommand? Command { get; init; }

    public object? CommandParameter { get; init; }

    public string? InputGestureText { get; init; }

    public bool BindNativeGesture { get; init; } = true;

    public bool IsEnabled { get; init; } = true;

    public bool IsSeparator { get; init; }

    public bool IsCheckable { get; init; }

    public bool IsChecked { get; init; }

    public string? IconGlyph { get; init; }

    public bool IsDestructive { get; init; }

    public IReadOnlyList<MenuItemSpec> Children { get; init; } = Array.Empty<MenuItemSpec>();

    public static MenuItemSpec Separator() => new() { IsSeparator = true };
}
