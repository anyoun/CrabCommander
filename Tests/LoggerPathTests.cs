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

using System.IO;
using CrabCommander.Common;
using Xunit;

namespace CrabCommander.Tests;

public class LoggerPathTests
{
	[Fact]
	public void ResolveLogDirectory_RespectsEnvOverride()
	{
		var resolved = LoggerFactory.ResolveLogDirectory(
			envOverride: "/custom/crab/logs",
			isMacOs: false,
			isWindows: false,
			userProfile: "/home/alice",
			localAppData: null,
			xdgStateHome: "/home/alice/.state",
			tempPath: "/tmp");

		Assert.Equal("/custom/crab/logs", resolved);
	}

	[Fact]
	public void ResolveLogDirectory_UsesOsIdiomaticPaths()
	{
		var mac = LoggerFactory.ResolveLogDirectory(null, isMacOs: true, isWindows: false, "/Users/alice", null, null, "/tmp");
		Assert.Equal(Path.Combine("/Users/alice", "Library", "Logs", "CrabCommander"), mac);

		var win = LoggerFactory.ResolveLogDirectory(null, isMacOs: false, isWindows: true, @"C:\Users\alice", @"C:\Users\alice\AppData\Local", null, @"C:\Temp");
		Assert.Equal(Path.Combine(@"C:\Users\alice\AppData\Local", "CrabCommander", "logs"), win);

		var linuxXdg = LoggerFactory.ResolveLogDirectory(null, isMacOs: false, isWindows: false, "/home/alice", null, "/var/state", "/tmp");
		Assert.Equal(Path.Combine("/var/state", "CrabCommander", "logs"), linuxXdg);

		var linuxDefault = LoggerFactory.ResolveLogDirectory(null, isMacOs: false, isWindows: false, "/home/alice", null, null, "/tmp");
		Assert.Equal(Path.Combine("/home/alice", ".local", "state", "CrabCommander", "logs"), linuxDefault);

		var linuxRelativeXdg = LoggerFactory.ResolveLogDirectory(null, isMacOs: false, isWindows: false, "/home/alice", null, "relative/state", "/tmp");
		Assert.Equal(Path.Combine("/home/alice", ".local", "state", "CrabCommander", "logs"), linuxRelativeXdg);

		var linuxDotXdg = LoggerFactory.ResolveLogDirectory(null, isMacOs: false, isWindows: false, "/home/alice", null, "./state", "/tmp");
		Assert.Equal(Path.Combine("/home/alice", ".local", "state", "CrabCommander", "logs"), linuxDotXdg);
	}

	[Fact]
	public void LoggerFactory_DefaultLogFileIsOutsideBaseDirectory()
	{
		var logDir = Path.GetFullPath(Path.GetDirectoryName(LoggerFactory.LogFilePath)!);
		var baseDir = Path.GetFullPath(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
		Assert.NotEqual(baseDir, logDir);
	}
}
