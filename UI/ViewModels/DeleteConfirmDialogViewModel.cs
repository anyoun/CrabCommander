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
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using CrabCommander.Common;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// Confirmation dialog for F8 / Delete (move to OS Trash when supported) and Shift+F8 /
/// Shift+Delete (permanent delete). Opens immediately with top-level item counts and known file
/// sizes, while asynchronously calculating recursive folder totals in the background.
/// </summary>
public class DeleteConfirmDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable, IDisposable
{
	private readonly CancellationTokenSource _sizingCts = new();
	private string _summaryText = string.Empty;
	private bool _isCalculatingSize;
	private bool _disposed;

	public string Title { get; }

	public string Headline { get; }

	public string WarningText { get; }

	public bool HasWarning => !string.IsNullOrEmpty(WarningText);

	public IReadOnlyList<string> ItemLines { get; }

	public string ConfirmLabel { get; }

	public bool UseTrash { get; }

	public bool IsPermanent => !UseTrash;

	public string SummaryText
	{
		get => _summaryText;
		private set => this.RaiseAndSetIfChanged(ref _summaryText, value);
	}

	public bool IsCalculatingSize
	{
		get => _isCalculatingSize;
		private set => this.RaiseAndSetIfChanged(ref _isCalculatingSize, value);
	}

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> OkCommand { get; }
	public ReactiveCommand<Unit, Unit> CancelCommand { get; }

	public DeleteConfirmDialogViewModel(
		IReadOnlyList<FileViewModel> items,
		bool useTrash,
		bool isRemoteOrMock,
		Func<IProgress<TreeSizeSummary>, CancellationToken, Task<TreeSizeSummary>>? sizeCalculator = null)
	{
		ArgumentNullException.ThrowIfNull(items);

		UseTrash = useTrash;
		var trashName = OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";
		Title = useTrash ? $"Move to {trashName}" : "Delete permanently";
		ConfirmLabel = useTrash ? $"Move to {trashName}" : "Delete permanently";

		if (items.Count == 1)
		{
			Headline = useTrash
				? $"Move \"{items[0].Name}\" to {(OperatingSystem.IsWindows() ? "the Recycle Bin" : "Trash")}?"
				: $"Permanently delete \"{items[0].Name}\"?";
			ItemLines = [items[0].FullPath];
		}
		else
		{
			Headline = useTrash
				? $"Move {items.Count} items to {(OperatingSystem.IsWindows() ? "the Recycle Bin" : "Trash")}?"
				: $"Permanently delete {items.Count} items?";
			var lines = items.Take(5).Select(i => i.Name).ToList();
			if (items.Count > 5)
			{
				lines.Add($"... and {items.Count - 5} more");
			}
			ItemLines = lines;
		}

		WarningText = useTrash
			? string.Empty
			: isRemoteOrMock
				? "This cannot be undone. OS Trash is not available on remote or mock servers."
				: "This cannot be undone.";

		var topLevelDirs = items.Count(i => i.IsDirectory);
		var topLevelFiles = items.Count - topLevelDirs;
		var topLevelBytes = items.Where(i => !i.IsDirectory && i.SizeBytes >= 0).Sum(i => i.SizeBytes);

		if (topLevelDirs == 0)
		{
			SummaryText = $"{topLevelFiles} file{(topLevelFiles == 1 ? "" : "s")}, {ByteSizeFormatter.Format(topLevelBytes)}";
			IsCalculatingSize = false;
		}
		else
		{
			var initialParts = new List<string>();
			if (topLevelDirs > 0)
			{
				initialParts.Add($"{topLevelDirs} folder{(topLevelDirs == 1 ? "" : "s")}");
			}
			if (topLevelFiles > 0)
			{
				initialParts.Add($"{topLevelFiles} file{(topLevelFiles == 1 ? "" : "s")} ({ByteSizeFormatter.Format(topLevelBytes)})");
			}

			var baseText = string.Join(", ", initialParts);
			if (sizeCalculator is not null)
			{
				IsCalculatingSize = true;
				SummaryText = $"{baseText} — calculating total size...";
				StartBackgroundSizing(sizeCalculator);
			}
			else
			{
				IsCalculatingSize = false;
				SummaryText = $"{baseText} (includes folder contents)";
			}
		}

		OkCommand = ReactiveCommand.Create(() =>
		{
			CancelSizing();
			DialogResult = true;
			RequestClose?.Invoke(this, EventArgs.Empty);
		});

		CancelCommand = ReactiveCommand.Create(() =>
		{
			CancelSizing();
			DialogResult = false;
			RequestClose?.Invoke(this, EventArgs.Empty);
		});
	}

	private void StartBackgroundSizing(
		Func<IProgress<TreeSizeSummary>, CancellationToken, Task<TreeSizeSummary>> sizeCalculator)
	{
		var progress = new InlineProgress(summary => PostUi(() => ApplySizeSummary(summary)));
		_ = Task.Run(async () =>
		{
			try
			{
				var final = await sizeCalculator(progress, _sizingCts.Token).ConfigureAwait(false);
				if (!_sizingCts.IsCancellationRequested)
				{
					PostUi(() => ApplySizeSummary(final));
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch
			{
				PostUi(() => IsCalculatingSize = false);
			}
		});
	}

	private void ApplySizeSummary(TreeSizeSummary summary)
	{
		if (_disposed || _sizingCts.IsCancellationRequested)
		{
			return;
		}

		var formatted =
			$"{summary.DirectoriesCount} folder{(summary.DirectoriesCount == 1 ? "" : "s")}, " +
			$"{summary.FilesCount} file{(summary.FilesCount == 1 ? "" : "s")}, " +
			$"{ByteSizeFormatter.Format(summary.TotalBytes)}";

		if (summary.InaccessibleCount > 0)
		{
			formatted += $" ({summary.InaccessibleCount} unreadable)";
		}

		if (!summary.Completed)
		{
			SummaryText = $"{formatted} (calculating...)";
			IsCalculatingSize = true;
		}
		else
		{
			SummaryText = formatted;
			IsCalculatingSize = false;
		}
	}

	private static void PostUi(Action action)
	{
		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			action();
		}
		else
		{
			Dispatcher.UIThread.Post(action);
		}
	}

	public void CancelSizing()
	{
		if (_disposed)
		{
			return;
		}

		try
		{
			_sizingCts.Cancel();
		}
		catch (ObjectDisposedException)
		{
		}
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		CancelSizing();
		_disposed = true;
		_sizingCts.Dispose();
	}

	private sealed class InlineProgress(Action<TreeSizeSummary> onReport) : IProgress<TreeSizeSummary>
	{
		public void Report(TreeSizeSummary value) => onReport(value);
	}
}
