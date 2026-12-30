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

using System.Diagnostics;
using CrabCommander.Common.Server;

namespace CrabCommander.Tests;

/// <summary>
/// The remote launch command is a shell script, and SSH hands it to whatever login shell the
/// account uses. A fish login shell refused it ("fish: Expected a variable name after this $."),
/// the pid was never recorded, and the server it had started could not be reaped - so the command
/// names its own interpreter instead of trusting the login shell.
/// </summary>
public class RemoteLaunchCommandTests
{
	private const string Binary = "/home/user/.crabcommander/Server.Grpc";

	[Fact]
	public void TheScriptIsHandedToAnExplicitShell()
	{
		var command = RemoteLaunchCommand.Build(Binary, 4084, windows: false);

		Assert.StartsWith("/bin/sh -c '", command);
		Assert.EndsWith("'", command);
	}

	[Fact]
	public void TheWholeScriptIsOneQuotedArgument()
	{
		var command = RemoteLaunchCommand.Build(Binary, 4084, windows: false);
		var script = command["/bin/sh -c '".Length..^1];

		// The `$$` a fish login shell refused sits inside that one argument, so the login shell
		// never parses it.
		Assert.Equal($"echo $$ > \"{Binary}.pid\"; exec \"{Binary}\" --tcp_port 4084", script);
		Assert.DoesNotContain("$$", command[.."/bin/sh -c '".Length]);
	}

	[Fact]
	public void AQuoteInTheRemotePathStaysOneArgument()
	{
		var command = RemoteLaunchCommand.Build("/home/o'brien/Server.Grpc", 4084, windows: false);

		Assert.Contains(@"o'\''brien", command);
	}

	[Fact]
	public void UniquePidFilePath_GeneratesDistinctPathsPerLaunch()
	{
		var first = RemoteLaunchCommand.UniquePidFilePath(Binary);
		var second = RemoteLaunchCommand.UniquePidFilePath(Binary);

		Assert.NotEqual(first, second);
		Assert.EndsWith(".pid", first);

		var command = RemoteLaunchCommand.Build(Binary, 0, windows: false, pidFilePath: first);
		Assert.Contains($"echo $$ > \"{first}\"", command);
		Assert.Contains("--tcp_port 0", command);
	}

	[Fact]
	public void AWindowsRemoteKeepsItsPlainCommandLine()
	{
		Assert.Equal(
			"\"C:\\Users\\u\\.crabcommander\\Server.Grpc.exe\" --tcp_port 4084",
			RemoteLaunchCommand.Build("C:\\Users\\u\\.crabcommander\\Server.Grpc.exe", 4084, windows: true));
	}

	[Fact]
	public async Task TheScriptRecordsThePidAndRunsTheServer()
	{
		if (OperatingSystem.IsWindows())
			return;

		var directory = System.IO.Directory.CreateDirectory(
			System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"crabcommander-launch-{Guid.NewGuid():N}"));
		try
		{
			var binary = System.IO.Path.Combine(directory.FullName, "Server.Grpc");
			await File.WriteAllTextAsync(binary, "#!/bin/sh\necho the server ran\n");
			File.SetUnixFileMode(
				binary,
				UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

			// What ssh does with the command line: hand it to a shell.
			var startInfo = new ProcessStartInfo("/bin/sh")
			{
				RedirectStandardOutput = true,
				RedirectStandardError = true,
			};
			startInfo.ArgumentList.Add("-c");
			startInfo.ArgumentList.Add(RemoteLaunchCommand.Build(binary, 4084, windows: false));

			using var process = Process.Start(startInfo)!;
			var standardOutput = await process.StandardOutput.ReadToEndAsync();
			var standardError = await process.StandardError.ReadToEndAsync();
			await process.WaitForExitAsync();

			Assert.Equal(0, process.ExitCode);
			Assert.Contains("the server ran", standardOutput);
			Assert.Equal(string.Empty, standardError);
			Assert.True(
				int.TryParse(File.ReadAllText(RemoteLaunchCommand.PidFilePath(binary)).Trim(), out var pid),
				"the launch script should have recorded the server's pid");
			// exec replaced the shell, so that pid is the server's own.
			Assert.True(pid > 0);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}
}
