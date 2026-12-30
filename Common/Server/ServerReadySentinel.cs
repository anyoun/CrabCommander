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

public static class ServerReadySentinel
{
	/// <summary>
	/// Sentinel written to stdout once Kestrel has bound its listener and Unix socket permissions
	/// have been tightened, allowing local launchers to connect without blind polling.
	/// </summary>
	public const string ReadySentinel = "CRABCOMMANDER_SERVER_READY";

	public static string FormatReadyLine(int? boundTcpPort) =>
		boundTcpPort is int port && port > 0
			? $"{ReadySentinel}:{port}"
			: ReadySentinel;

	/// <summary>
	/// Scans complete lines (terminated by <c>\n</c>) in <paramref name="text"/> for the server ready
	/// sentinel and optional bound TCP port (<c>CRABCOMMANDER_SERVER_READY:&lt;port&gt;</c>). Requiring
	/// a complete line prevents partial stdout reads from truncating a multi-digit port number.
	/// </summary>
	public static bool TryParseReadySentinel(string text, out int? tcpPort)
	{
		tcpPort = null;
		if (string.IsNullOrEmpty(text))
			return false;

		var lineStart = 0;
		while (lineStart < text.Length)
		{
			var newline = text.IndexOf('\n', lineStart);
			if (newline < 0)
				break;

			var line = text[lineStart..newline].Trim();
			lineStart = newline + 1;

			if (line == ReadySentinel)
			{
				tcpPort = null;
				return true;
			}

			const string prefix = ReadySentinel + ":";
			if (line.StartsWith(prefix, StringComparison.Ordinal)
				&& int.TryParse(line[prefix.Length..], out var port)
				&& port is > 0 and <= 65535)
			{
				tcpPort = port;
				return true;
			}
		}

		return false;
	}
}
