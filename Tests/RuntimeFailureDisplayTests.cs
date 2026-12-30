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

using System.Reactive.Disposables;
using CrabCommander.Common;
using CrabCommander.UI.ViewModels;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;

namespace CrabCommander.Tests;

/// <summary>
/// What the window does when the server behind it fails. The two cases are different on
/// purpose: a failure that arrives while the app is running is shown over whatever the pane is
/// already listing - a server that went away is no reason to take the user's files off the screen -
/// while a connection that never worked has nothing to fall back on, so both panes say so instead
/// of showing two empty directories that look like empty directories.
/// </summary>
public class RuntimeFailureDisplayTests
{
	private static MainViewModel CreateViewModel(IFileProvider? fileProvider = null) =>
		new(fileProvider ?? new FakeFileProvider([]), Disposable.Empty, new DialogService(), settingsService: null, themeCatalog: null);

	private static FileOrDirectory Folder(string name) => new()
	{
		Name = name,
		FullPath = "/tmp/listing/" + name,
		LastWriteTime = Timestamp.FromDateTime(DateTime.UtcNow),
		Directory = new() { }
	};

	private static string[] VisibleNames(PaneViewModel pane) => pane.Files.Select(f => f.Name).ToArray();

	[Fact]
	public void AFailureIsShownOverTheListingRatherThanEmptyingIt()
	{
		using var vm = CreateViewModel();
		vm.Left.SetListing("/tmp/listing", [Folder("kept")]);

		vm.Left.ShowError("Could not read '/tmp/listing'. the server went away");

		Assert.True(vm.Left.HasError);
		Assert.Equal("Could not read '/tmp/listing'. the server went away", vm.Left.ErrorMessage);
		// The listing is still there: the pane reports what failed instead of replacing it.
		Assert.Equal(new[] { "..", "kept" }, VisibleNames(vm.Left));
		Assert.False(vm.Left.IsLoading);
	}

	/// <summary>
	/// Reaching a directory the provider cannot read: the failure is reported and the listing the
	/// user was looking at stays where it was. The provider answers the read lazily, so this runs
	/// on the caller's thread and needs no dispatcher pump.
	/// </summary>
	[Fact]
	public void AReadThatFailsKeepsTheListingAndSaysWhatFailed()
	{
		using var vm = CreateViewModel(new UnreadableFileProvider());
		vm.Left.SetListing("/tmp/listing", [Folder("gone")]);
		var row = vm.Left.Files.Single(f => f.Name == "gone");

		row.Activated!.Execute(row);

		Assert.Equal("Could not read '/tmp/listing/gone'. the server went away", vm.Left.ErrorMessage);
		Assert.Equal(new[] { "..", "gone" }, VisibleNames(vm.Left));
		Assert.False(vm.Left.IsLoading);
	}

	/// <summary>
	/// "Nothing here" would be an answer to a question that was never answered, so a failure takes
	/// the line down.
	/// </summary>
	[Fact]
	public void AFailureTakesDownTheNothingHereLine()
	{
		using var vm = CreateViewModel();
		vm.Left.SetListing("/tmp/listing", [Folder("kept")]);
		vm.Left.HandleText("zzz");
		Assert.Equal("no matches", vm.Left.EmptyMessage);

		vm.Left.ShowError("the server went away");

		Assert.False(vm.Left.HasEmptyMessage);
	}

	/// <summary>A listing that does arrive afterwards is the answer, so the error goes away with it.</summary>
	[Fact]
	public void AListingThatArrivesAfterAFailureClearsIt()
	{
		using var vm = CreateViewModel();
		vm.Left.ShowError("the server went away");

		vm.Left.SetListing("/tmp/listing", [Folder("kept")]);

		Assert.False(vm.Left.HasError);
		Assert.Equal(string.Empty, vm.Left.ErrorMessage);
	}

	[Fact]
	public void AConnectionThatFailsSaysSoInBothPanesAndKeepsWhatTheyShow()
	{
		var provider = new UnreachableFileProvider();
		using var vm = CreateViewModel(provider);
		vm.Right.SetListing("/tmp/listing", [Folder("kept")]);

		vm.HandleConnectionResult(provider.Connect());

		Assert.True(vm.Left.HasError);
		Assert.True(vm.Right.HasError);
		// The reason the client gave, not the aggregate it arrived wrapped in.
		Assert.Equal(
			"CrabCommander could not reach the server at 127.0.0.1:4084.",
			vm.Left.ErrorMessage);
		Assert.Equal(vm.Left.ErrorMessage, vm.Right.ErrorMessage);
		Assert.False(vm.IsLoading);
		// "Could not ask" is not the same as "there is nothing", so the listing survives it.
		Assert.Equal(new[] { "..", "kept" }, VisibleNames(vm.Right));
	}

	[Fact]
	public void AConnectionThatSucceedsRaisesNoFalseAlarm()
	{
		var provider = new FakeFileProvider([]);
		using var vm = CreateViewModel(provider);

		vm.HandleConnectionResult(provider.Connect());

		Assert.False(vm.Left.HasError);
		Assert.False(vm.Right.HasError);
		Assert.False(vm.IsLoading);
	}

	/// <summary>A provider whose server never answers, as FileGrpcClient.Connect reports one.</summary>
	private sealed class UnreachableFileProvider : FakeFileProvider
	{
		public UnreachableFileProvider() : base([]) { }

		public override Task Connect() => Task.FromException(
			new StartupException("CrabCommander could not reach the server at 127.0.0.1:4084."));
	}

	/// <summary>A provider that stops answering reads, as a server going away mid-session leaves it.</summary>
	private sealed class UnreadableFileProvider : FakeFileProvider
	{
		public UnreadableFileProvider() : base([]) { }

		public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
			Task.FromException<IEnumerable<FileOrDirectory>>(new IOException("the server went away"));
	}
}
