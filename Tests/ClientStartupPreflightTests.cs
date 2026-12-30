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
using CrabCommander.Common.Security;
using CrabCommander.Common.Startup;
using Xunit;

namespace CrabCommander.Tests;

public class ClientStartupPreflightTests
{
	private static LocalHostCapabilities HealthyCapabilities => new(
		"Linux",
		"linux-x64",
		SupportsMlDsa65: true,
		SupportsEcdsaP384: true,
		SupportsTls13: true,
		SupportsCustomCipherSuitesPolicy: true,
		Tls13UnsupportedReason: null);

	[Fact]
	public void Run_HealthyEnvironment_ReturnsNoErrorsOrWarnings()
	{
		var report = ClientStartupPreflight.Run(new StartupPreflightContext
		{
			BaseDirectory = "/opt/CrabCommander",
			SettingsDirectory = "/home/user/.config/CrabCommander",
			IsFileLoggingActive = true,
			IsMacOs = false,
			IsWindows = false,
			FileExists = p => p.EndsWith("Server.Grpc", StringComparison.Ordinal) || p.EndsWith("Decoder.Worker", StringComparison.Ordinal),
			DirectoryExists = p => p.EndsWith("themes", StringComparison.Ordinal),
			CanWriteDirectory = _ => true,
			ProbeCapabilities = () => HealthyCapabilities,
		});

		Assert.False(report.HasErrors);
		Assert.Empty(report.Warnings);
	}

	[Fact]
	public void Run_MissingAssetsAndMacIssues_ReportsActionableWarningsAndErrors()
	{
		var report = ClientStartupPreflight.Run(new StartupPreflightContext
		{
			BaseDirectory = "/private/var/folders/xx/AppTranslocation/CrabCommander",
			SettingsDirectory = "/readonly/settings",
			IsFileLoggingActive = false,
			IsMacOs = true,
			IsWindows = false,
			FileExists = p => p.EndsWith("Decoder.Worker", StringComparison.Ordinal),
			DirectoryExists = _ => false,
			CanWriteDirectory = _ => false,
			GetUnixFileMode = _ => UnixFileMode.UserRead | UnixFileMode.UserWrite,
			ProbeCapabilities = () => HealthyCapabilities,
		});

		Assert.True(report.HasErrors);
		Assert.Contains(report.Errors, e => e.Contains("not writable", StringComparison.OrdinalIgnoreCase));
		Assert.Contains(report.Warnings, w => w.Contains("File logging", StringComparison.OrdinalIgnoreCase));
		Assert.DoesNotContain(report.Warnings, w => w.Contains("Server.Grpc", StringComparison.Ordinal));
		Assert.Contains(report.Warnings, w => w.Contains("themes", StringComparison.OrdinalIgnoreCase));
		Assert.Contains(report.Warnings, w => w.Contains("App Translocation", StringComparison.Ordinal));
		Assert.Contains(report.Warnings, w => w.Contains("chmod +x Decoder.Worker", StringComparison.Ordinal));
	}

	[Fact]
	public void Run_WindowsOldBuildOrLongSocket_ReportsErrors()
	{
		var report = ClientStartupPreflight.Run(new StartupPreflightContext
		{
			BaseDirectory = @"C:\Apps\CrabCommander",
			SettingsDirectory = @"C:\Users\a\AppData\Roaming\CrabCommander",
			IsFileLoggingActive = true,
			IsMacOs = false,
			IsWindows = true,
			IsWindowsVersionAtLeast1803 = false,
			UdsPathLength = 120,
			FileExists = _ => true,
			DirectoryExists = _ => true,
			CanWriteDirectory = _ => true,
			ProbeCapabilities = () => HealthyCapabilities,
		});

		Assert.True(report.HasErrors);
		Assert.Contains(report.Errors, e => e.Contains("1803", StringComparison.Ordinal));
		Assert.Contains(report.Errors, e => e.Contains("108-byte", StringComparison.Ordinal));
	}
}
