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
/// A pinned SSH server host public key remembered by the user in <c>settings.db</c>.
/// </summary>
public class TrustedSshHostKeyEntry
{
	public string Host { get; set; } = string.Empty;

	public int Port { get; set; } = 22;

	public string KeyType { get; set; } = string.Empty;

	public string PublicKeyBase64 { get; set; } = string.Empty;

	public string FingerprintSha256 { get; set; } = string.Empty;

	public DateTime FirstSeenUtc { get; set; }

	public DateTime LastVerifiedUtc { get; set; }
}
