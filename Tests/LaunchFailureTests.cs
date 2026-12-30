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

using System.Net.Sockets;
using CrabCommander.Common;
using CrabCommander.UI.Utils;

namespace CrabCommander.Tests;

/// <summary>
/// The line the server selector shows when a launch fails. The case that matters is the startup
/// failure: it is the only thing the user gets, so nothing may talk over it.
/// </summary>
public class LaunchFailureTests
{
	/// <summary>
	/// What <c>FileGrpcClient.Connect</c> throws when the server never came up - including the
	/// mTLS path, where the last error behind it is a socket the handshake closed. The friendly
	/// wording for a plain socket failure must not replace it.
	/// </summary>
	[Fact]
	public void AStartupFailureKeepsTheReasonTheClientGave()
	{
		const string reason = "the server on 'http://127.0.0.1:4084' did not answer within 10 seconds, "
			+ "so the server never started.\r\n\r\nThe last error was:\r\nconnection refused";

		var described = LaunchFailure.Describe(new StartupException(reason, new SocketException(111)));

		Assert.Equal(reason, described);
	}

	[Fact]
	public void ASocketFailureThatNeverReachedAServerIsANetworkError() =>
		Assert.Equal(
			"Network error: Host unreachable or SSH port is closed.",
			LaunchFailure.Describe(new SocketException(111)));

	[Fact]
	public void AMissingKeyFileNamesThePath() =>
		Assert.Equal(
			"Private key file not found at: /tmp/key",
			LaunchFailure.Describe(new FileNotFoundException("Private key file not found at: /tmp/key")));

	[Fact]
	public void AnythingElseIsShownAsItIs() =>
		Assert.Equal("the disk is full", LaunchFailure.Describe(new IOException("the disk is full")));

	[Fact]
	public void APlatformNotSupportedFailurePreservesItsActionableMessage()
	{
		const string msg = "Remote host has OpenSSL 1.0.2u, which is too old for TLS 1.3 mTLS.";
		Assert.Equal(msg, LaunchFailure.Describe(new PlatformNotSupportedException(msg)));
		Assert.Equal(msg, LaunchFailure.Describe(new InvalidOperationException("outer", new PlatformNotSupportedException(msg))));
	}

	/// <summary>
	/// The dialog's own line says what the user was reaching for, not what the exception said. The
	/// exception is still there, one flap down, which is where it belongs: the local server failing
	/// to start used to open the dialog with "The length must be between 1 and 104 characters".
	/// </summary>
	[Theory]
	[InlineData(true, false, "Failed to connect to the local server.")]
	[InlineData(false, true, "Failed to connect to the remote server.")]
	[InlineData(false, false, "Failed to start the mock server.")]
	public void TheDialogLeadsWithTheServerTheUserWasReachingFor(bool local, bool remote, string expected) =>
		Assert.Equal(expected, LaunchFailure.Summary(local, remote));
}
