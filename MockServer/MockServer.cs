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

using System.Text;
using CrabCommander.Common;

namespace MockServer;

public static class MockServer
{
	private readonly static ILogger Log = LoggerFactory.CreateLogger("MockServer.Input");
	
	public static void Main()
	{
		Log.Info("Starting MockServer");
		var cts = new CancellationTokenSource();
		var i = Console.OpenStandardInput();
		StreamLogger.StartLogStream(Log,  i, cts.Token);
		var o = Console.OpenStandardOutput();
		new Thread(() =>
		{
			while (true)
			{
				o.WriteByte((byte)'x');
				Thread.Sleep(100);
			}
		}).Start();
		Thread.Sleep(1000);
		Log.Info("Exiting MockServer");
	}
}
