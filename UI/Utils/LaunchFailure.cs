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
using System.Net.Sockets;
using CrabCommander.Common;

namespace CrabCommander.UI.Utils;

/// <summary>
/// The lines the server selector shows when a launch fails: the friendly one the dialog leads with,
/// and the exception's own wording, which some failures carry a better version of than the
/// exception does (an SSH library's "Permission denied (publickey,password)" says less to the person
/// trying to connect than naming the thing to fix).
/// </summary>
public static class LaunchFailure
{
	/// <summary>
	/// The line the failure dialog leads with. It names what the user was reaching for instead of
	/// quoting the exception: "Failed to connect to the local server." reads as a sentence, where
	/// the exception's own words - which are still shown, one flap down - do not.
	/// </summary>
	public static string Summary(bool localServer, bool remoteServer) =>
		localServer ? "Failed to connect to the local server."
		: remoteServer ? "Failed to connect to the remote server."
		: "Failed to start the mock server.";

	/// <summary>
	/// What to put in front of the user. A <see cref="StartupException"/> is the exception: it
	/// already says which server failed, what the last error was and where that server's own output
	/// went, and it is the whole of what the user gets - so it is never replaced by a friendlier
	/// line, which is what used to throw away the only useful part of a failed startup.
	/// </summary>
	public static string Describe(Exception exception)
	{
		if (exception is StartupException)
		{
			return exception.Message;
		}

		if (exception is PlatformNotSupportedException || exception.InnerException is PlatformNotSupportedException)
		{
			return (exception as PlatformNotSupportedException ?? exception.InnerException)!.Message;
		}

		if (exception is SocketException || exception.InnerException is SocketException)
		{
			return "Network error: Host unreachable or SSH port is closed.";
		}

		if (IsNamed(exception, SshAuthenticationFailure) || IsNamed(exception.InnerException, SshAuthenticationFailure))
		{
			return "Authentication failed: Invalid username, password, or private key.";
		}

		if (IsNamed(exception, SshConnectionFailure) || IsNamed(exception.InnerException, SshConnectionFailure))
		{
			return "Connection error: Unable to establish SSH connection.";
		}

		return exception.Message;
	}

	// The SSH library is not referenced by name here, so its failures are recognised by type name.
	private const string SshAuthenticationFailure = "Renci.SshNet.Common.SshAuthenticationException";

	private const string SshConnectionFailure = "Renci.SshNet.Common.SshConnectionException";

	private static bool IsNamed(Exception? exception, string typeName) =>
		exception?.GetType().FullName == typeName;
}
