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

using CrabCommander.Common.Server;

namespace CrabCommander.Tests;

// Puts a server up on the fixed local socket, so it shares the one-at-a-time collection.
[Collection(UdsServerCollection.Name)]
public class ServerStopTests
{
	/// <summary>
	/// Shutting the server down ourselves must not read as the server dying on us. The handle kills
	/// the process on the way out, and that is the very event the stop report is built on, so a
	/// shutdown reported as a failure would put an error in front of the user on every clean exit.
	/// </summary>
	[ServerHostFact(Timeout = 120000)]
	public async Task ShuttingAServerDownOurselvesIsNotReportedAsAStop()
	{
		var server = ServerHandle.CreateLocalServer();
		var reported = false;
		server.Stopped += (_, _) => reported = true;

		server.Dispose();
		await Task.CompletedTask;

		Assert.False(reported);
	}

	/// <summary>A local server can be put back up, which is what the restart button offers.</summary>
	[ServerHostFact(Timeout = 120000)]
	public async Task ALocalServerSaysItCanBePutBackUp()
	{
		await using var server = ServerHandle.CreateLocalServer();

		Assert.True(server.CanRestart);
		Assert.Null(server.ExitFailure);
	}
}
