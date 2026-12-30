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
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// The one dialog a failure goes through, so it reads the same wherever it comes from: a short
/// summary naming what failed, the full text behind a details flap, a copy-all button, and a Retry
/// offered only when the failure is the kind that passes on its own.
/// </summary>
public class ErrorDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
	public const string OkLabel = "OK";
	public const string RetryLabel = "Retry";
	public const string RestartLabel = "Restart server";
	public const string QuitLabel = "Quit";
	public const string CopyAllLabel = "Copy all";
	public const string DetailsLabel = "Details";
	public const string AllowUnsandboxedLabel = "Allow unsandboxed preview";
	public const string ManageTrustedHostsLabel = "Manage Trusted Hosts...";

	/// <summary>
	/// The line above the summary, the same on every failure: it says something went wrong before the
	/// summary says what. Kept here with the other labels so the dialog's words live in one place.
	/// </summary>
	public const string HeadlineLabel = "An error occurred";

	/// <summary>What the app was doing when it failed, shown in the window's title bar.</summary>
	public string Title { get; }

	/// <summary>One line of what went wrong, in the caller's words, readable at a glance.</summary>
	public string Summary { get; }

	/// <summary>The full failure text: the evidence, folded away because it is noise on screen.</summary>
	public string Detail { get; }

	/// <summary>
	/// Everything the dialog shows as one block, for the copy-all button. Built here rather than in
	/// the view so what gets copied can be checked without a window - it is part of the contract.
	/// </summary>
	public string CopyAllText => Detail.Length == 0 ? Summary : $"{Summary}{Environment.NewLine}{Environment.NewLine}{Detail}";

	/// <summary>Whether OK is offered. Hidden when the error panel is embedded inline in a non-modal view.</summary>
	public bool ShowOk { get; }

	/// <summary>
	/// Whether Retry is offered. Only a failure expected to pass is worth asking the user to try
	/// again: a refused path would come back exactly as it was, so the button would be a lie.
	/// </summary>
	public bool CanRetry { get; }

	/// <summary>Whether Quit is offered, for a failure the app cannot carry on past.</summary>
	public bool CanQuit { get; }

	/// <summary>
	/// Whether Restart is offered. Only a failure whose server can be put back up has anything for
	/// the button to do - the alternative would be a button that changes nothing.
	/// </summary>
	public bool CanRestart { get; }

	/// <summary>Whether the preview-specific "Allow unsandboxed preview" fallback button is offered.</summary>
	public bool CanAllowUnsandboxed { get; }

	/// <summary>Whether "Manage Trusted Hosts..." is offered (on SSH host-key mismatch).</summary>
	public bool CanManageTrustedHosts { get; }

	/// <summary>
	/// What the user picked. A caller that only offers retry-or-not reads <see cref="DialogResult"/>;
	/// one that also offers a restart has to tell the two apart, and both of them leave with
	/// <c>false</c>.
	/// </summary>
	public ErrorDialogChoice Choice { get; private set; }

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> OkCommand { get; }
	public ReactiveCommand<Unit, Unit> RetryCommand { get; }
	public ReactiveCommand<Unit, Unit> RestartCommand { get; }
	public ReactiveCommand<Unit, Unit> QuitCommand { get; }
	public ReactiveCommand<Unit, Unit> AllowUnsandboxedCommand { get; }
	public ReactiveCommand<Unit, Unit> ManageTrustedHostsCommand { get; }

	public ErrorDialogViewModel(
		string title,
		string summary,
		string? detail = null,
		ErrorClass errorClass = ErrorClass.Unknown,
		bool canQuit = false,
		bool canRestart = false,
		bool showOk = true,
		bool? canRetryOverride = null,
		Action? onRetry = null,
		bool canAllowUnsandboxed = false,
		Action? onAllowUnsandboxed = null,
		bool canManageTrustedHosts = false)
	{
		Title = title;
		Summary = summary;
		Detail = detail ?? string.Empty;
		ShowOk = showOk;
		CanRetry = canRetryOverride ?? ErrorCatalog.IsRetryable(errorClass);
		CanQuit = canQuit;
		CanRestart = canRestart;
		CanAllowUnsandboxed = canAllowUnsandboxed;
		CanManageTrustedHosts = canManageTrustedHosts;

		// true = try the same thing again, false = carried on without it, null = asked to give up.
		OkCommand = ReactiveCommand.Create(() => Close(false, ErrorDialogChoice.Dismiss));
		RetryCommand = ReactiveCommand.Create(() =>
		{
			if (onRetry is not null)
			{
				onRetry();
				return;
			}
			Close(true, ErrorDialogChoice.Retry);
		});
		RestartCommand = ReactiveCommand.Create(() => Close(false, ErrorDialogChoice.Restart));
		QuitCommand = ReactiveCommand.Create(() => Close(null, ErrorDialogChoice.Quit));
		AllowUnsandboxedCommand = ReactiveCommand.Create(() => onAllowUnsandboxed?.Invoke());
		ManageTrustedHostsCommand = ReactiveCommand.Create(() => Close(false, ErrorDialogChoice.ManageTrustedHosts));
	}

	private void Close(bool? result, ErrorDialogChoice choice)
	{
		Choice = choice;
		DialogResult = result;
		RequestClose?.Invoke(this, EventArgs.Empty);
	}
}

/// <summary>What the user picked in <see cref="ErrorDialogViewModel"/>.</summary>
public enum ErrorDialogChoice
{
	/// <summary>Not answered yet.</summary>
	None,

	/// <summary>Carried on without it.</summary>
	Dismiss,

	/// <summary>Try the same thing again.</summary>
	Retry,

	/// <summary>Put the server back up and carry on.</summary>
	Restart,

	/// <summary>Give up.</summary>
	Quit,

	/// <summary>Open the trusted SSH hosts manager to inspect or forget a pinned key.</summary>
	ManageTrustedHosts,
}
