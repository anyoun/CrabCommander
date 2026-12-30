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
using System.Collections.Generic;
using System.IO;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Server-side parent resolution, cross-platform path helper, and gRPC <c>GetFiles</c>
/// error-mapping tests.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class FileSystemPathTests
{
	private readonly HeadlessAvaloniaFixture _avalonia;

	public FileSystemPathTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

	[Theory]
	[InlineData(null, null)]
	[InlineData("", null)]
	[InlineData("   ", null)]
	[InlineData("/", null)]
	[InlineData("///", null)]
	[InlineData("/etc", "/")]
	[InlineData("/etc/", "/")]
	[InlineData("/home/neo", "/home")]
	[InlineData("/home/neo/", "/home")]
	[InlineData("/a/b/c", "/a/b")]
	[InlineData(@"C:\", null)]
	[InlineData(@"C:/", null)]
	[InlineData("C:", null)]
	[InlineData(@"C:\Users", @"C:\")]
	[InlineData(@"C:\Users\", @"C:\")]
	[InlineData("C:/Users", "C:/")]
	[InlineData(@"C:\Users\neo", @"C:\Users")]
	[InlineData(@"C:\Users\neo\", @"C:\Users")]
	[InlineData(@"\\server\share", null)]
	[InlineData(@"\\server\share\", null)]
	[InlineData(@"\\server\share\dir", @"\\server\share")]
	[InlineData(@"\\server\share\dir\sub", @"\\server\share\dir")]
	[InlineData("computer://", null)]
	[InlineData("computer:///", null)]
	[InlineData("computer:", null)]
	public void GetParentDirectory_HandlesPosixAndWindowsPathsIndependentlyOfHostOs(string? path, string? expectedParent)
	{
		Assert.Equal(expectedParent, FileSystemPath.GetParentDirectory(path));
	}

	[Theory]
	[InlineData(null, "")]
	[InlineData("", "")]
	[InlineData("/", "")]
	[InlineData(@"C:\", "")]
	[InlineData("/home/neo", "neo")]
	[InlineData("/home/neo/", "neo")]
	[InlineData(@"C:\Users\neo\report.pdf", "report.pdf")]
	[InlineData(@"\\server\share\dir", "dir")]
	[InlineData("computer://", "")]
	[InlineData("computer:///", "")]
	[InlineData("computer:", "")]
	public void GetFileName_HandlesPosixAndWindowsPathsIndependentlyOfHostOs(string? path, string expectedName)
	{
		Assert.Equal(expectedName, FileSystemPath.GetFileName(path));
	}

	[Fact]
	public void PaneViewModel_SetListingAndHandleBackspace_KeepPosixRootOnAnyHostOs()
	{
		var requestedPaths = new List<string>();
		var provider = new RecordingListProvider(requestedPaths);
		using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);

		vm.Left.SetListing("/etc", []);
		var parentEntry = Assert.IsType<ParentDirectoryFileViewModel>(Assert.Single(vm.Left.Files));
		Assert.Equal("/", parentEntry.FullPath);

		vm.Left.HandleBackspace();
		Assert.Equal(new[] { "/" }, requestedPaths);

		requestedPaths.Clear();
		vm.Left.SetListing("/", []);
		Assert.Empty(vm.Left.Files);

		vm.Left.HandleBackspace();
		Assert.Empty(requestedPaths);
	}

	[Fact]
	public void PaneViewModel_SetListingAndHandleBackspace_KeepWindowsDriveRootOnAnyHostOs()
	{
		var requestedPaths = new List<string>();
		var provider = new RecordingListProvider(requestedPaths);
		using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);

		vm.Left.SetListing(@"C:\Users", []);
		var parentEntry = Assert.IsType<ParentDirectoryFileViewModel>(Assert.Single(vm.Left.Files));
		Assert.Equal(@"C:\", parentEntry.FullPath);

		vm.Left.HandleBackspace();
		Assert.Equal(new[] { @"C:\" }, requestedPaths);

		requestedPaths.Clear();
		vm.Left.SetListing(@"C:\", []);
		Assert.Empty(vm.Left.Files);

		vm.Left.HandleBackspace();
		Assert.Empty(requestedPaths);
	}

	[Fact]
	public void PaneViewModel_UsesServerReturnedParentPathForParentRowAndBackspace()
	{
		var requestedPaths = new List<string>();
		var provider = new ServerAuthoritativeListProvider(
			requestedPaths,
			new Dictionary<string, DirectoryListing>(StringComparer.Ordinal)
			{
				["/a/b/c"] = new("/a/b/c", "/server-chosen-parent", []),
				["/server-chosen-parent"] = new("/server-chosen-parent", null, []),
			});

		var (parentFullPath, pathsAfterBackspace, currentAtRoot, filesAtRoot, pathsAfterRootBackspace) =
			_avalonia.OnUiThread(() =>
			{
				using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
				WaitUntil(() => vm.Left.CurrentPath == "/foo/bar" && !vm.Left.IsLoading);
				requestedPaths.Clear();

				vm.Left.SetListing("/a/b/c", [], "/server-chosen-parent");
				var dotDot = Assert.IsType<ParentDirectoryFileViewModel>(Assert.Single(vm.Left.Files));

				vm.Left.HandleBackspace();
				WaitUntil(() => vm.Left.CurrentPath == "/server-chosen-parent" && !vm.Left.IsLoading);
				var afterBackspace = requestedPaths.ToArray();

				requestedPaths.Clear();
				vm.Left.HandleBackspace();
				Dispatcher.UIThread.RunJobs();

				return (
					dotDot.FullPath,
					afterBackspace,
					vm.Left.CurrentPath,
					vm.Left.Files.Count,
					requestedPaths.ToArray());
			});

		Assert.Equal("/server-chosen-parent", parentFullPath);
		Assert.Contains("/server-chosen-parent", pathsAfterBackspace);
		Assert.Equal("/server-chosen-parent", currentAtRoot);
		Assert.Equal(0, filesAtRoot);
		Assert.Empty(pathsAfterRootBackspace);
	}

	[Fact]
	public async Task InMemoryFileProvider_GetDirectoryListing_ReturnsNodeParentOrNullAtRoot()
	{
		var provider = new InMemoryFileProvider("nonexistent-filesystem.yaml");

		var deep = await provider.GetDirectoryListing("/var/log/app-logs");
		Assert.Equal("/var/log/app-logs", deep.FullPath);
		Assert.Equal("/var/log", deep.ParentPath);

		var top = await provider.GetDirectoryListing("/var");
		Assert.Equal("/var", top.FullPath);
		Assert.Equal("/", top.ParentPath);

		var root = await provider.GetDirectoryListing("/");
		Assert.Equal("/", root.FullPath);
		Assert.Null(root.ParentPath);
	}

	[ServerHostFact(Timeout = 30000)]
	public async Task FileGrpcServer_GetDirectoryListing_ResolvesParentPathOnServerSide()
	{
		var rootDir = System.IO.Directory.CreateDirectory(
			Path.Combine(Path.GetTempPath(), $"CrabCommander.ServerPaths.{Guid.NewGuid():N}"));
		var childDir = System.IO.Directory.CreateDirectory(Path.Combine(rootDir.FullName, "child"));

		try
		{
			using var server = ServerHandle.CreateTcpServer(0);
			await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
			var port = Assert.IsType<int>(server.BoundTcpPort);

			using var client = FileGrpcClient.CreateRemoteClient(
				new Uri($"https://127.0.0.1:{port}"),
				server.Certificates,
				server);
			await client.Connect();

			var childListing = await client.GetDirectoryListing(childDir.FullName);
			Assert.Equal(childDir.FullName, childListing.FullPath);
			Assert.Equal(rootDir.FullName, childListing.ParentPath);

			var fsRoot = Path.GetPathRoot(childDir.FullName)!;
			var rootListing = await client.GetDirectoryListing(fsRoot);
			Assert.Equal(fsRoot, rootListing.FullPath);
			Assert.Equal(OperatingSystem.IsWindows() ? FileSystemPath.ComputerRootPath : null, rootListing.ParentPath);
		}
		finally
		{
			rootDir.Delete(recursive: true);
		}
	}

	[ServerHostFact(Timeout = 30000)]
	public async Task FileGrpcServer_GetFiles_MapsMissingDirectoryInsteadOfThrowingUnknownStatus()
	{
		using var server = ServerHandle.CreateTcpServer(0);
		await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
		var port = Assert.IsType<int>(server.BoundTcpPort);

		using var client = FileGrpcClient.CreateRemoteClient(
			new Uri($"https://127.0.0.1:{port}"),
			server.Certificates,
			server);
		await client.Connect();

		var missingDir = Path.Combine(Path.GetTempPath(), $"CrabCommander.MissingDir.{Guid.NewGuid():N}");
		var ex = await Assert.ThrowsAsync<FileNotFoundException>(() => client.GetFiles(missingDir));
		Assert.Contains(missingDir, ex.Message);
		Assert.DoesNotContain("StatusCode=\"Unknown\"", ex.Message, StringComparison.Ordinal);
	}

	private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
	{
		var deadline = Environment.TickCount64 + timeoutMs;
		while (Environment.TickCount64 < deadline)
		{
			Dispatcher.UIThread.RunJobs();
			if (condition())
			{
				return;
			}

			Thread.Sleep(10);
		}

		Dispatcher.UIThread.RunJobs();
		Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
	}

	private sealed class RecordingListProvider(List<string> requestedPaths) : FakeFileProvider([])
	{
		public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
		{
			requestedPaths.Add(fullPath);
			return Task.FromResult<IEnumerable<FileOrDirectory>>([]);
		}
	}

	private sealed class ServerAuthoritativeListProvider(
		List<string> requestedPaths,
		IReadOnlyDictionary<string, DirectoryListing> listings)
		: FakeFileProvider([])
	{
		public override Task<DirectoryListing> GetDirectoryListing(string fullPath)
		{
			requestedPaths.Add(fullPath);
			return listings.TryGetValue(fullPath, out var listing)
				? Task.FromResult(listing)
				: base.GetDirectoryListing(fullPath);
		}
	}
}
