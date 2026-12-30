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

using System.Net;
using System.Net.Sockets;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;

namespace CrabCommander.Tests;

// Starts servers on the fixed local ports, so it shares the one-at-a-time collection.
[Collection(UdsServerCollection.Name)]
public class ServerStartupOutputTests
{
	/// <summary>
	/// A server that dies while starting up leaves the client with nothing but a connection that
	/// never becomes ready; the reason is in what the server printed. The usual cause is a server an
	/// earlier run left behind still holding the port, which is what this reproduces.
	/// </summary>
	[ServerHostFact(Timeout = 120000)]
	public async Task AServerThatCannotTakeItsPort_SaysWhyInWhatItPrinted()
	{
		using var holdingThePort = ServerHandle.CreateRemoteServer();
		await WaitForOutput(holdingThePort, "Starting up on port", TimeSpan.FromSeconds(30));
		// "Starting up on port" is printed before the port is bound, so wait for the listener
		// itself: otherwise the second server can win the race and it is the first that dies.
		Assert.True(await WaitUntilListening(ChannelHelper.TCP_PORT, TimeSpan.FromSeconds(30)),
			$"Nothing was listening on port {ChannelHelper.TCP_PORT} after 30 seconds.");

		using var blocked = ServerHandle.CreateRemoteServer();
		await WaitForOutput(blocked, "address already in use", TimeSpan.FromSeconds(30));
	}

	/// <summary>Waits for something to answer on a port, which is what proves a server is listening.</summary>
	private static async Task<bool> WaitUntilListening(int port, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (DateTime.UtcNow < deadline)
		{
			try
			{
				using var client = new TcpClient();
				await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(1));
				return client.Connected;
			}
			catch (Exception)
			{
				await Task.Delay(100);
			}
		}
		return false;
	}

	/// <summary>
	/// Waits for a server to print something, with a bound, so a server that never prints it fails
	/// the test instead of hanging it.
	/// </summary>
	private static async Task<string> WaitForOutput(IDisposable server, string expected, TimeSpan timeout)
	{
		var output = ((IServerOutput)server).GetRecentOutput();
		var deadline = DateTime.UtcNow + timeout;
		while (!output.Contains(expected, StringComparison.OrdinalIgnoreCase) && DateTime.UtcNow < deadline)
		{
			await Task.Delay(100);
			output = ((IServerOutput)server).GetRecentOutput();
		}

		Assert.True(output.Contains(expected, StringComparison.OrdinalIgnoreCase),
			$"Expected the server to print \"{expected}\" but it printed:{Environment.NewLine}{output}");
		return output;
	}
}
