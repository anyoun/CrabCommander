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
using System.IO;
using Xunit;

namespace CrabCommander.Tests.Integration;

/// <summary>
/// Covers the guard that keeps the dropbear work directory out of group and world writable paths. When it
/// picks a bad base every dropbear test fails as "Permission denied (publickey)", which points at keys
/// instead of at the directory, so the guard gets its own tests. They need no dropbear and no sftp helper,
/// so they also run where the fixture itself skips.
///
/// System.IO is qualified throughout: the generated protocol classes bring their own Directory type into
/// scope here, the same reason the rest of this project writes System.IO.Directory out.
/// </summary>
public sealed class WorkDirectoryGuardTests : IDisposable
{
	private const UnixFileMode Private =
		UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

	private const UnixFileMode WorldWritable =
		Private | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
		UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

	private readonly string _scratch = Path.Combine(Path.GetTempPath(), $"workdir-guard-{Guid.NewGuid():N}");

	[Fact]
	public void WorldWritableDirectory_IsNotPrivate()
	{
		if (OperatingSystem.IsWindows())
			return;

		var path = CreateScratchDirectory(WorldWritable);

		Assert.False(WorkDirectoryGuard.IsPrivate(path));
	}

	[Fact]
	public void PrivateDirectoryBelowWorldWritableParent_IsNotPrivate()
	{
		if (OperatingSystem.IsWindows())
			return;

		var parent = CreateScratchDirectory(WorldWritable);
		var child = Path.Combine(parent, "child");
		System.IO.Directory.CreateDirectory(child);
		File.SetUnixFileMode(child, Private);

		Assert.Equal(Private, File.GetUnixFileMode(child));
		Assert.False(WorkDirectoryGuard.IsPrivate(child));
	}

	[Fact]
	public void Find_SkipsCandidatesReachedThroughWorldWritablePaths()
	{
		if (OperatingSystem.IsWindows())
			return;

		var worldWritable = CreateScratchDirectory(WorldWritable);
		var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

		if (!WorkDirectoryGuard.IsPrivate(profile))
		{
			// Every path on this machine is group or world writable, so there is no private candidate to find:
			// the guard must refuse the profile rather than hand back somewhere dropbear cannot read from.
			Assert.Null(WorkDirectoryGuard.Find([profile, worldWritable]));
			return;
		}

		var privateDirectory = Path.Combine(profile, $"workdir-guard-{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(privateDirectory);
		File.SetUnixFileMode(privateDirectory, Private);
		try
		{
			Assert.Equal(privateDirectory, WorkDirectoryGuard.Find([worldWritable, privateDirectory]));
			Assert.Equal(privateDirectory, WorkDirectoryGuard.Find([privateDirectory, worldWritable]));
		}
		finally
		{
			System.IO.Directory.Delete(privateDirectory, true);
		}
	}

	[Fact]
	public void Find_ReturnsNullWhenNoCandidateIsPrivate()
	{
		if (OperatingSystem.IsWindows())
			return;

		var worldWritable = CreateScratchDirectory(WorldWritable);

		Assert.Null(WorkDirectoryGuard.Find([worldWritable, Path.Combine(worldWritable, "does-not-exist")]));
	}

	[Fact]
	public void Find_IgnoresMissingCandidates()
	{
		Assert.Null(WorkDirectoryGuard.Find([string.Empty, Path.Combine(_scratch, "does-not-exist")]));
	}

	public void Dispose()
	{
		try
		{
			if (System.IO.Directory.Exists(_scratch))
				System.IO.Directory.Delete(_scratch, true);
		}
		catch (IOException)
		{
			// A leftover scratch directory is not worth failing a test run over.
		}
	}

	[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
	private string CreateScratchDirectory(UnixFileMode mode)
	{
		var path = Path.Combine(_scratch, Guid.NewGuid().ToString("N"));
		System.IO.Directory.CreateDirectory(path);
		File.SetUnixFileMode(path, mode);
		return path;
	}
}
