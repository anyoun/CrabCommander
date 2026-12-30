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

namespace CrabCommander.Common.Settings;

/// <summary>
/// One row of the persisted command-palette history: how often a command was run, when it was
/// last run, and the filter text that was active when it was run. The query phrase is recorded
/// now so that a later ranking algorithm can use it; version 1 scores only on the match and on
/// recency/frequency.
/// </summary>
public class CommandHistoryEntry
{
    /// <summary>The command's stable id, for example <c>copy.files</c>. Primary key.</summary>
    public string CommandId { get; set; } = string.Empty;

    /// <summary>How many times the command has been run from the palette.</summary>
    public int UseCount { get; set; }

    /// <summary>Round-trip ("O") UTC timestamp of the last run; empty when it has never run.</summary>
    public string LastUsedUtc { get; set; } = string.Empty;

    /// <summary>The filter text that was in the palette when the command was last run.</summary>
    public string LastQueryPhrase { get; set; } = string.Empty;
}
