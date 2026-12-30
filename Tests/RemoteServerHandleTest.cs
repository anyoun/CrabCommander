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
using System.IO;
using System.Reflection;
using CrabCommander.Common.Server;
using Xunit;
using Xunit.Abstractions;

namespace CrabCommander.Tests;

public class RemoteServerHandleTest
{
	private readonly ITestOutputHelper _output;

	public RemoteServerHandleTest(ITestOutputHelper output)
	{
		_output = output;
	}

	[Fact]
	public void Test_FindSourceProject_LocatesProject()
	{
		// Retrieve FindSourceProject method via reflection since it is private
		var method = typeof(RemoteServerHandle).GetMethod("FindSourceProject", BindingFlags.Static | BindingFlags.NonPublic);
		Assert.NotNull(method);

		var projectPath = (string?)method.Invoke(null, null);
		Assert.NotNull(projectPath);
		_output.WriteLine($"Found source project at: {projectPath}");
		Assert.True(File.Exists(projectPath));
		Assert.EndsWith("Server.Grpc.csproj", projectPath);
	}

	// PrepareLocalBinary publishes a self-contained single-file server binary, which the SDK refuses
	// to produce while the app host is disabled, so this only runs where the app host is available.
	[RequiresNativeAppHost]
	public void Test_PrepareLocalBinary_CompilesServer()
	{
		// Retrieve PrepareLocalBinary method via reflection since it is private
		var method = typeof(RemoteServerHandle).GetMethod("PrepareLocalBinary", BindingFlags.Static | BindingFlags.NonPublic);
		Assert.NotNull(method);

		// Test for linux-x64 target RID
		var targetRid = "linux-x64";
		_output.WriteLine($"Starting compilation test for RID: {targetRid}...");
		
		var binaryPath = (string?)method.Invoke(null, new object[] { targetRid });
		Assert.NotNull(binaryPath);
		_output.WriteLine($"Server binary successfully compiled/found at: {binaryPath}");
		
		Assert.True(File.Exists(binaryPath));
		
		// Clean up published folder in temp path to keep file system clean
		try
		{
			var parentDir = Path.GetDirectoryName(binaryPath);
			if (parentDir != null && parentDir.Contains("CrabCommanderPublish"))
			{
				System.IO.Directory.Delete(parentDir, true);
				_output.WriteLine("Cleaned up temporary build output.");
			}
		}
		catch (Exception ex)
		{
			_output.WriteLine($"Failed to clean up temporary build: {ex.Message}");
		}
	}
}
