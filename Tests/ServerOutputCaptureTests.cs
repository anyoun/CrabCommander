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

using CrabCommander.Common;
using CrabCommander.Common.Server;

namespace CrabCommander.Tests;

/// <summary>
/// The capture behind the "here is what the server printed" part of a startup failure. A server that
/// cannot bind its port says so in its own output and nowhere else, so the app has to keep it.
/// </summary>
public class ServerOutputCaptureTests
{
	private sealed class RecordingLogger : ILogger
	{
		public List<string> Lines { get; } = [];

		public void Debug(string message) => Lines.Add($"Debug: {message}");
		public void Info(string message) => Lines.Add($"Info: {message}");
		public void Warn(string message) => Lines.Add($"Warn: {message}");
		public void Error(string message) => Lines.Add($"Error: {message}");
	}

	[Fact]
	public void EverythingCapturedStillReachesTheLogItWasGoingTo()
	{
		var log = new RecordingLogger();
		var captured = new CapturingLogger(log);

		captured.Info("Starting up on port 4084...");
		captured.Error("Hosting failed to start");

		Assert.Equal(new[] { "Info: Starting up on port 4084...", "Error: Hosting failed to start" }, log.Lines);
	}

	[Fact]
	public void WhatTheServerPrintedIsReadBack()
	{
		var captured = new CapturingLogger(new RecordingLogger());

		// Console.WriteLine writes the line and its newline together, and the reader can hand the
		// two over in any pieces: what the server printed is the stream, not the chunks.
		captured.Info("Starting up on port 4084...\n");
		captured.Info("Finished building server.\n");

		Assert.Equal($"Starting up on port 4084...{Environment.NewLine}Finished building server.", captured.Tail());
	}

	// The stream reader hands over arbitrary chunks, so a line can arrive in pieces: they are one
	// stream and have to be read back as one.
	[Fact]
	public void ALineSplitAcrossTwoChunksIsStillOneLine()
	{
		var captured = new CapturingLogger(new RecordingLogger());

		captured.Info("Failed to bind to address http://127.0.0.1:4084: address alrea");
		captured.Info("dy in use.");

		Assert.Equal("Failed to bind to address http://127.0.0.1:4084: address already in use.", captured.Tail(1));
	}

	[Fact]
	public void OnlyTheLastLinesAreKept()
	{
		var captured = new CapturingLogger(new RecordingLogger());

		captured.Info("first\nsecond\nthird\nfourth");

		Assert.Equal($"third{Environment.NewLine}fourth", captured.Tail(2));
	}

	[Fact]
	public void AServerThatPrintedNothingReadsBackEmpty()
	{
		Assert.Equal(string.Empty, new CapturingLogger(new RecordingLogger()).Tail());
	}

	// A crash prints dozens of frames, so an excerpt of a fixed size has to reach the line saying
	// what went wrong rather than the frames saying where.
	[Fact]
	public void StackFramesAreLeftOutSoTheReasonSurvives()
	{
		var captured = new CapturingLogger(new RecordingLogger());
		captured.Info("fail: Microsoft.Extensions.Hosting.Internal.Host[11]\n      Hosting failed to start\n");
		captured.Info("      System.IO.IOException: Failed to bind to address http://0.0.0.0:4084: address already in use.\n");
		captured.Info("         at System.Net.Sockets.Socket.Bind(EndPoint localEP)\n");
		captured.Info("         at Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.SocketConnectionListener.Bind()\n");

		var text = captured.Tail(3, dropStackFrames: true);

		Assert.Contains("address already in use", text);
		Assert.DoesNotContain("Socket.Bind", text);
	}

	[Fact]
	public void BothStreamsAreReadBackAndSaidToBeWhichStream()
	{
		var output = new ServerOutput(
			new CapturingLogger(new RecordingLogger()),
			new CapturingLogger(new RecordingLogger()));
		output.StandardOutput.Info("Starting up on port 4084...");
		output.StandardError.Info("fish: Expected a variable name after this $.");

		var text = output.GetRecentOutput();

		Assert.Contains("standard output:", text);
		Assert.Contains("Starting up on port 4084...", text);
		Assert.Contains("standard error:", text);
		Assert.Contains("fish: Expected a variable name after this $.", text);
	}
}
