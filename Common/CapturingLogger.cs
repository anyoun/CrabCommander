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

namespace CrabCommander.Common;

/// <summary>
/// Keeps what a process printed so it can be shown if that process dies, while still passing every
/// line on to the log it normally goes to. A server that fails to start says why in its own output -
/// "address already in use" - and that is the only place it says it.
/// </summary>
public sealed class CapturingLogger(ILogger inner, int capacity = 200) : ILogger
{
	private readonly Queue<string> _chunks = new();
	private readonly object _lock = new();

	public void Debug(string message) => Capture(message, inner.Debug);
	public void Info(string message) => Capture(message, inner.Info);
	public void Warn(string message) => Capture(message, inner.Warn);
	public void Error(string message) => Capture(message, inner.Error);

	/// <summary>
	/// The last <paramref name="maxLines"/> lines printed, or empty when there were none. The chunks
	/// are what the stream reader handed over: contiguous pieces that can end mid-line, so they are
	/// joined before the lines are counted.
	/// </summary>
	/// <param name="dropStackFrames">
	/// Leaves out stack frames. A crash prints dozens of them, and they are long enough to push what
	/// actually went wrong - "address already in use" - out of an excerpt of a fixed size. The log
	/// file keeps every frame.
	/// </param>
	public string Tail(int maxLines = 20, bool dropStackFrames = false)
	{
		string text;
		lock (_lock)
		{
			text = string.Concat(_chunks);
		}

		var lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
		if (dropStackFrames)
		{
			lines = lines.Where(l => !IsStackFrame(l)).ToArray();
		}
		if (lines.Length == 0)
		{
			return string.Empty;
		}

		var take = Math.Min(maxLines, lines.Length);
		return string.Join(Environment.NewLine, lines[^take..]).TrimEnd();
	}

	private static bool IsStackFrame(string line)
	{
		var text = line.TrimStart();
		return text.StartsWith("at ", StringComparison.Ordinal)
			|| text.StartsWith("--- End of", StringComparison.Ordinal);
	}

	private void Capture(string message, Action<string> forward)
	{
		lock (_lock)
		{
			_chunks.Enqueue(message);
			while (_chunks.Count > capacity)
			{
				_chunks.Dequeue();
			}
		}

		forward(message);
	}
}
