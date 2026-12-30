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
using System.Linq;
using System.Reactive;
using System.Text;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

/// <summary>One filesystem item that could not complete an operation, with the plain OS reason.</summary>
public sealed record OperationFailureItem(
	string Path,
	string ErrorMessage,
	string? DestinationPath = null);

/// <summary>
/// A calm, non-alarming failure dialog for expected filesystem/operation errors (rename
/// collisions, permission denied, locked files, partial delete batches). Shows affected paths and
/// OS messages without stack traces, reserving <see cref="ErrorDialogViewModel"/> for unexpected
/// or transport-level failures.
/// </summary>
public class OperationFailureDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
	public string Title { get; }

	public string Headline { get; }

	public string Summary { get; }

	public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);

	public IReadOnlyList<OperationFailureItem> Failures { get; }

	public bool CanRetry { get; }

	public bool Retried { get; private set; }

	public string CopyText { get; }

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> OkCommand { get; }
	public ReactiveCommand<Unit, Unit> RetryCommand { get; }

	public OperationFailureDialogViewModel(
		string title,
		string headline,
		string? summary,
		IReadOnlyList<OperationFailureItem> failures,
		bool canRetry = false)
	{
		Title = title;
		Headline = headline;
		Summary = summary ?? string.Empty;
		Failures = failures ?? Array.Empty<OperationFailureItem>();
		CanRetry = canRetry;
		CopyText = BuildCopyText(headline, Summary, Failures);

		OkCommand = ReactiveCommand.Create(() =>
		{
			Retried = false;
			DialogResult = false;
			RequestClose?.Invoke(this, EventArgs.Empty);
		});

		RetryCommand = ReactiveCommand.Create(() =>
		{
			Retried = true;
			DialogResult = true;
			RequestClose?.Invoke(this, EventArgs.Empty);
		});
	}

	private static string BuildCopyText(
		string headline,
		string summary,
		IReadOnlyList<OperationFailureItem> failures)
	{
		var sb = new StringBuilder();
		sb.AppendLine(headline);
		if (!string.IsNullOrWhiteSpace(summary))
		{
			sb.AppendLine(summary);
		}

		foreach (var item in failures)
		{
			if (!string.IsNullOrWhiteSpace(item.DestinationPath))
			{
				sb.AppendLine($"{item.Path} -> {item.DestinationPath}: {item.ErrorMessage}");
			}
			else
			{
				sb.AppendLine($"{item.Path}: {item.ErrorMessage}");
			}
		}

		return sb.ToString().TrimEnd();
	}
}
