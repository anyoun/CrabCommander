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
using System.IO;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// Chooses a directory the fixture may keep its dropbear work directory in.
///
/// dropbear reads <c>authorized_keys</c> from the <c>-D &lt;dir&gt;</c> directory only when no directory on
/// the path to it is group or world writable; when one is, it answers with a bare "Permission denied
/// (publickey)" and says nothing about permissions. <see cref="AppContext.BaseDirectory"/> cannot be relied
/// on for this: it is world writable whenever the checkout lives under <c>/tmp</c> (mode 1777), which is a
/// normal CI and sandbox layout. The fixture therefore asks for the first candidate whose whole path is
/// private, and skips with an actionable reason when there is none.
/// </summary>
public static class WorkDirectoryGuard
{
	/// <summary>Overrides the search when set; must itself be reachable through private directories only.</summary>
	public const string OverrideVariable = "CRABCOMMANDER_TEST_WORKDIR";

	public const string NoPrivateBaseReason =
		"No private directory to put the dropbear work directory in: every candidate sits under a group or " +
		"world writable path, which makes dropbear refuse the fixture's authorized_keys with a bare " +
		"'Permission denied (publickey)'. Point $CRABCOMMANDER_TEST_WORKDIR at a private directory (mode " +
		"700, no group or world write bit on any parent) to run these tests.";

	public const string UnsafeOverrideReason =
		"$CRABCOMMANDER_TEST_WORKDIR is reached through a group or world writable path, so dropbear would " +
		"refuse the fixture's authorized_keys there. Use a directory with mode 700 and private parents.";

	/// <summary>The first candidate that exists and is not group or world writable, or null when none is.</summary>
	public static string? Find(IEnumerable<string> candidates)
	{
		foreach (var candidate in candidates)
		{
			// System.IO is qualified because the generated protocol classes bring their own Directory type
			// into scope here, the same reason the rest of this project writes System.IO.Directory out.
			if (string.IsNullOrWhiteSpace(candidate) || !System.IO.Directory.Exists(candidate))
				continue;

			if (IsPrivate(candidate))
				return candidate;
		}

		return null;
	}

	/// <summary>
	/// True when <paramref name="path"/> and every directory above it lack the group and world write bits.
	/// </summary>
	public static bool IsPrivate(string path)
	{
		var current = new DirectoryInfo(path);
		while (current is not null)
		{
			if (current.Exists && (UnixMode(current) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
				return false;

			current = current.Parent;
		}

		return true;
	}

	private static UnixFileMode UnixMode(DirectoryInfo directory)
	{
		try
		{
			return directory.UnixFileMode;
		}
		catch (PlatformNotSupportedException)
		{
			// Not a POSIX filesystem, so the constraint dropbear enforces does not apply here.
			return UnixFileMode.UserRead;
		}
	}
}
