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
/// A server the application started, which can say what it has printed. Read when the server fails
/// to come up: the reason is nearly always in its own output ("address already in use"), and nothing
/// the client can see says so.
/// </summary>
public interface IServerOutput
{
	/// <summary>
	/// The last few lines the server printed on either stream, or an empty string when it printed
	/// nothing.
	/// </summary>
	string GetRecentOutput(int lines = 20);
}

/// <summary>
/// Merges what a server printed on its two output streams into the text a failure message shows.
/// Both streams matter: a server that cannot bind says so on standard output (the host logs it) and
/// an unhandled exception goes to standard error.
/// </summary>
public sealed class ServerOutput(CapturingLogger standardOutput, CapturingLogger standardError) : IServerOutput
{
	/// <summary>The stream the server writes to; read when a failure message has to show what it said.</summary>
	public CapturingLogger StandardOutput { get; } = standardOutput;

	/// <summary>The stream the server reports errors on; read when a failure message has to show what it said.</summary>
	public CapturingLogger StandardError { get; } = standardError;

	public string GetRecentOutput(int lines = 20)
	{
		var streams = new List<string>();
		// Read through the properties rather than the primary constructor parameters, which the
		// compiler otherwise captures as well as using them to initialize those properties (CS9124).
		AddStream(streams, "standard output", StandardOutput, lines);
		AddStream(streams, "standard error", StandardError, lines);
		return string.Join(Environment.NewLine + Environment.NewLine, streams);
	}

	private static void AddStream(List<string> streams, string label, CapturingLogger capture, int lines)
	{
		var text = capture.Tail(lines, dropStackFrames: true);
		if (text.Length > 0)
			streams.Add($"{label}:{Environment.NewLine}{text}");
	}
}
