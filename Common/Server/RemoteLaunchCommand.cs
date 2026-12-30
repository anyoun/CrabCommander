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

namespace CrabCommander.Common.Server;

/// <summary>
/// The command line a Unix remote server is launched with.
/// </summary>
/// <remarks>
/// SSH runs a command with whatever login shell the account uses, and that shell is not
/// necessarily POSIX. A fish login shell refused this script outright:
///
/// <code>
/// fish: Expected a variable name after this $.
/// echo $$ > "/home/user/.crabcommander/Server.Grpc.pid"; exec "/home/user/.crabcommander/Server.Grpc" --tcp_port 4084
///       ^
/// </code>
///
/// The pid was then never recorded, so the server could not be reaped and the next launch died on
/// "address already in use". The script therefore names its own interpreter instead of assuming
/// the login shell can parse it.
/// </remarks>
public static class RemoteLaunchCommand
{
	/// <summary>
	/// The file the launch script records the server's pid in.
	/// </summary>
	public static string PidFilePath(string remoteBinaryPath) => $"{remoteBinaryPath}.pid";

	/// <summary>
	/// Generates a session-unique PID file path so concurrent or back-to-back remote launches do not
	/// overwrite each other's PID records.
	/// </summary>
	public static string UniquePidFilePath(string remoteBinaryPath) => $"{remoteBinaryPath}.{Guid.NewGuid():N}.pid";

	/// <summary>
	/// The command to run on the remote host. On Unix the script is handed to <c>/bin/sh</c>, which
	/// the login shell passes through as a single argument: the interpreter named on the command
	/// line is the one that parses the script, whatever the account's login shell happens to be.
	/// </summary>
	public static string Build(
		string remoteBinaryPath,
		int remotePort,
		bool windows,
		string? pidFilePath = null,
		bool allowUnsandboxedThumbnails = false,
		int? idleTimeoutSeconds = null,
		int? certTimeoutSeconds = null,
		bool invariantGlobalization = false)
	{
		var thumbFlag = allowUnsandboxedThumbnails ? " --allow-unsandboxed-thumbnails" : string.Empty;
		var idleFlag = idleTimeoutSeconds is > 0 ? $" --idle_timeout_sec {idleTimeoutSeconds.Value}" : string.Empty;
		var certFlag = certTimeoutSeconds is > 0 ? $" --cert_timeout_sec {certTimeoutSeconds.Value}" : string.Empty;
		var extraFlags = $"{thumbFlag}{idleFlag}{certFlag}";
		if (windows)
			return $"\"{remoteBinaryPath}\" --tcp_port {remotePort}{extraFlags}";

		var resolvedPidFilePath = pidFilePath ?? PidFilePath(remoteBinaryPath);
		var envPrefix = invariantGlobalization ? "export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1; " : string.Empty;
		var script = $"{envPrefix}echo $$ > \"{resolvedPidFilePath}\"; "
			+ $"exec \"{remoteBinaryPath}\" --tcp_port {remotePort}{extraFlags}";
		return $"/bin/sh -c {SingleQuote(script)}";
	}

	/// <summary>
	/// Wraps a script in single quotes, which every shell passes through verbatim. A single quote
	/// inside the script is closed, escaped and reopened.
	/// </summary>
	private static string SingleQuote(string script) => $"'{script.Replace("'", "'\\''")}'";
}
