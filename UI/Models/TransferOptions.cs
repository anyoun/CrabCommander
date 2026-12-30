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

using System.Collections.Generic;
using CrabCommander.Common;

namespace CrabCommander.UI.Models;

public class TransferOptions
{
    /// <summary>Absolute paths of the items the user picked.</summary>
    public required IEnumerable<string> SourcePaths { get; init; }

    /// <summary>The directory the picked items go into: the other pane's current path.</summary>
    public required string DestinationDirectory { get; init; }

    /// <summary>Copy or move.</summary>
    public TransferKind Kind { get; init; } = TransferKind.Copy;

    /// <summary>
    /// When false (default), symlinks and junctions are preserved as links. When true, targets are dereferenced.
    /// </summary>
    public bool FollowSymlinks { get; init; } = false;

    /// <summary>True when two or more selected sources share the same basename.</summary>
    public bool HasDuplicateBasenames { get; init; } = false;

    /// <summary>Optional example filename that appears more than once among <see cref="SourcePaths"/>.</summary>
    public string? DuplicateBasenameExample { get; init; } = null;

    /// <summary>
    /// Optional search/source root directory enabling the "Preserve relative folder structure" option.
    /// </summary>
    public string? RelativeRootDirectory { get; init; } = null;
}
