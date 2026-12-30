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

namespace CrabCommander.Common.Settings;

/// <summary>
/// Produces stable, normalized scope keys for persisting per-server state such as open pane tabs.
/// Local browsing, mock browsing, and each distinct remote SSH target (<c>user@host:port</c>)
/// keep their own independent tab sessions without ever storing passwords.
/// </summary>
public static class ServerScopeKey
{
    public const string Local = "local";

    public const string Mock = "mock";

    /// <summary>
    /// Builds a normalized key for an SSH remote target. Host names are trimmed and lowercased;
    /// non-positive ports default to 22; empty usernames omit the <c>user@</c> prefix.
    /// </summary>
    public static string ForRemote(string? host, int port, string? username)
    {
        var normalizedHost = (host ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalizedHost))
        {
            throw new ArgumentException("A remote host is required.", nameof(host));
        }

        var effectivePort = port > 0 ? port : 22;
        var normalizedUser = (username ?? string.Empty).Trim();

        return string.IsNullOrEmpty(normalizedUser)
            ? $"ssh://{normalizedHost}:{effectivePort}"
            : $"ssh://{normalizedUser}@{normalizedHost}:{effectivePort}";
    }
}
