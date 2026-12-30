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
using System.Reactive;
using CrabCommander.Common;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.Tests;

/// <summary>
/// The one dialog every failure goes through. What it must never do is offer Retry for a failure
/// that cannot pass - that is the whole reason the failure was classified - and what it copies has
/// to be everything it shows, or the evidence never reaches the bug report.
/// </summary>
public class ErrorDialogViewModelTests
{
	[Fact]
	public void RetryIsOfferedOnlyWhenTheFailureCanPass()
	{
		Assert.True(New(ErrorClass.Transport).CanRetry);
		Assert.True(New(ErrorClass.ServerNotListening).CanRetry);
		Assert.False(New(ErrorClass.Filesystem).CanRetry);
		Assert.False(New(ErrorClass.DiskSpace).CanRetry);
		Assert.False(New(ErrorClass.Unknown).CanRetry);
	}

	[Fact]
	public void QuitIsOnlyOfferedWhenTheCallerAsksForIt()
	{
		Assert.False(New(ErrorClass.Unknown).CanQuit);
		Assert.True(new ErrorDialogViewModel("Title", "summary", null, ErrorClass.Unknown, canQuit: true).CanQuit);
	}

	[Fact]
	public void CopyAllCarriesTheSummaryAndTheDetail()
	{
		var dialog = new ErrorDialogViewModel(
			"Could not start",
			"the server never answered",
			"Address already in use");

		Assert.Contains("the server never answered", dialog.CopyAllText);
		Assert.Contains("Address already in use", dialog.CopyAllText);
	}

	[Fact]
	public void WithNothingToAddTheCopyIsTheSummaryOnItsOwn() =>
		Assert.Equal(
			"the server never answered",
			new ErrorDialogViewModel("Title", "the server never answered").CopyAllText);

	[Fact]
	public void OkSaysCarryOnAndClosesTheWindow()
	{
		var dialog = New(ErrorClass.Filesystem);
		var closes = 0;
		dialog.RequestClose += (_, _) => closes++;

		dialog.OkCommand.Execute().Subscribe();

		Assert.False(dialog.DialogResult);
		Assert.Equal(1, closes);
	}

	[Fact]
	public void RetrySaysTryTheSameThingAgain()
	{
		var dialog = New(ErrorClass.Transport);

		dialog.RetryCommand.Execute().Subscribe();

		Assert.True(dialog.DialogResult);
	}

	[Fact]
	public void QuitAsksToGiveUp()
	{
		var dialog = new ErrorDialogViewModel("Title", "summary", null, ErrorClass.Unknown, canQuit: true);

		dialog.QuitCommand.Execute().Subscribe();

		Assert.Null(dialog.DialogResult);
	}

	[Fact]
	public void RestartIsOnlyOfferedWhenTheCallerAsksForIt()
	{
		Assert.False(New(ErrorClass.Unknown).CanRestart);
		Assert.True(Restartable().CanRestart);
	}

	[Fact]
	public void RestartSaysItWantsTheServerPutBackUp()
	{
		var dialog = Restartable();

		dialog.RestartCommand.Execute().Subscribe();

		Assert.Equal(ErrorDialogChoice.Restart, dialog.Choice);
		Assert.False(dialog.DialogResult);
	}

	[Fact]
	public void EveryButtonSaysWhichOneItWas()
	{
		var ok = New(ErrorClass.Filesystem);
		var retry = New(ErrorClass.Transport);
		var quit = new ErrorDialogViewModel("Title", "summary", null, ErrorClass.Unknown, canQuit: true);

		Assert.Equal(ErrorDialogChoice.None, ok.Choice);

		ok.OkCommand.Execute().Subscribe();
		retry.RetryCommand.Execute().Subscribe();
		quit.QuitCommand.Execute().Subscribe();

		Assert.Equal(ErrorDialogChoice.Dismiss, ok.Choice);
		Assert.Equal(ErrorDialogChoice.Retry, retry.Choice);
		Assert.Equal(ErrorDialogChoice.Quit, quit.Choice);
	}

	private static ErrorDialogViewModel Restartable() =>
		new("Server stopped", "The server stopped unexpectedly.", null, ErrorClass.Transport, canRestart: true);

	private static ErrorDialogViewModel New(ErrorClass errorClass) =>
		new("Title", "summary", "detail", errorClass);
}
