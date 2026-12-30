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

using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Models;

/// <summary>Base record for entries in a <see cref="PaneTabViewModel"/> navigation history stack.</summary>
public abstract record TabHistoryEntry(string Title);

/// <summary>A visited directory path in a tab's navigation history.</summary>
public sealed record DirectoryHistoryEntry(string FullPath)
    : TabHistoryEntry(PaneTabViewModel.FormatTitle(FullPath));

/// <summary>An inline search visit in a tab's navigation history, optionally carrying a cached result snapshot.</summary>
public sealed record SearchHistoryEntry(
    PaneSearchSpec Spec,
    string Title,
    PaneSearchSnapshot? CachedSnapshot = null)
    : TabHistoryEntry(Title);
