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
using System.ComponentModel.DataAnnotations;

namespace CrabCommander.Common.Settings;

/// <summary>
/// Persists explicit per-server preferences keyed by <see cref="ServerScopeKey"/>
/// (currently remote thumbnail sandboxing opt-out for locked-down SSH hosts).
/// </summary>
public class ServerPreferenceEntry
{
    [Key]
    public string ServerKey { get; set; } = string.Empty;

    /// <summary>
    /// Explicit per-server opt-out allowing remote <c>Server.Grpc</c> to run <c>Decoder.Worker</c>
    /// without an OS sandbox for thumbnails (e.g., containers lacking <c>bwrap</c>/user namespaces).
    /// Applies strictly to this remote server and never to the local client.
    /// </summary>
    public bool AllowUnsandboxedThumbnails { get; set; }

    public DateTime UpdatedUtc { get; set; }
}
