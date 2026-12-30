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
/// Persisted Jump-to-Anywhere frecency entry scoped by <see cref="ServerKey"/>,
/// <see cref="ScopeMode"/>, <see cref="ScopeRoot"/>, and <see cref="TargetPath"/>
/// (schema version 18; <see cref="IsDirectory"/> added in schema version 19).
/// </summary>
public class JumpFrecencyEntry
{
    public string ServerKey { get; set; } = string.Empty;

    public int ScopeMode { get; set; }

    public string ScopeRoot { get; set; } = string.Empty;

    public string TargetPath { get; set; } = string.Empty;

    public int VisitCount { get; set; }

    public long LastVisitedUtcTicks { get; set; }

    public bool IsDirectory { get; set; }
}
