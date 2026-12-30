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
/// Persisted usage record for a drive/volume selection scoped by <see cref="ServerKey"/>
/// and <see cref="RootPath"/> (schema version 7).
/// </summary>
public class DriveHistoryEntry
{
    public string ServerKey { get; set; } = string.Empty;

    public string RootPath { get; set; } = string.Empty;

    public int UseCount { get; set; }

    public string LastUsedUtc { get; set; } = string.Empty;

    public string LastQueryPhrase { get; set; } = string.Empty;
}
