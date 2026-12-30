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
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Marks a test that needs the native app host - the launcher executable the SDK's CreateAppHost
/// task writes next to the application. Builds with UseAppHost=false (sandboxes and containers that
/// block the shared memory that task needs) only emit the managed assemblies, so tests that really
/// need the launcher are skipped there rather than failing for an environmental reason.
/// </summary>
public sealed class RequiresNativeAppHostAttribute : FactAttribute
{
	public RequiresNativeAppHostAttribute()
	{
		if (!NativeAppHost.IsAvailable)
			Skip = NativeAppHost.SkipReason;
	}
}

/// <summary>
/// Tells whether the native app host of the server was built next to the test assembly, and where
/// it is expected to be.
/// </summary>
public static class NativeAppHost
{
	public const string ServerAssemblyName = "Server.Grpc.dll";

	public static string ServerAppHostName => OperatingSystem.IsWindows() ? "Server.Grpc.exe" : "Server.Grpc";

	public static string ServerAppHostPath => Path.Combine(AppContext.BaseDirectory, ServerAppHostName);

	public static string ServerAssemblyPath => Path.Combine(AppContext.BaseDirectory, ServerAssemblyName);

	public static bool IsAvailable => File.Exists(ServerAppHostPath);

	public static string SkipReason =>
		$"Requires the native app host '{ServerAppHostName}', which is not built while UseAppHost=false " +
		"(a self-contained single-file publish fails with NETSDK1067 in that mode).";
}
