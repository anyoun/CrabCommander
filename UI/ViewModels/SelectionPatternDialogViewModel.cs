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
using CrabCommander.UI.Utils;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// Modal dialog for selecting or deselecting visible items in the active pane using
/// semicolon-separated wildcard patterns (e.g. <c>*.png; *.jpg</c>).
/// </summary>
public class SelectionPatternDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
	private readonly Func<string, bool, bool, int>? _countMatches;
	private readonly bool _isDeselect;
	private string _pattern;
	private bool _includeFolders;
	private bool _caseSensitive;
	private string _matchPreviewText = string.Empty;
	private string _validationError = string.Empty;

	/// <summary>Window title shown in the title bar.</summary>
	public string Title { get; }

	/// <summary>Prompt label shown above the pattern box.</summary>
	public string Label { get; }

	/// <summary>Primary action button label (e.g. "Select" or "Deselect").</summary>
	public string ConfirmLabel { get; }

	/// <summary>Wildcard pattern text entered by the user.</summary>
	public string Pattern
	{
		get => _pattern;
		set
		{
			if (_pattern == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _pattern, value);
			if (WildcardMatcher.HasValidPattern(value))
			{
				ValidationError = string.Empty;
			}

			UpdateMatchPreview();
		}
	}

	/// <summary>Whether matching folders are included alongside files.</summary>
	public bool IncludeFolders
	{
		get => _includeFolders;
		set
		{
			if (_includeFolders == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _includeFolders, value);
			UpdateMatchPreview();
		}
	}

	/// <summary>Whether pattern matching is case-sensitive.</summary>
	public bool CaseSensitive
	{
		get => _caseSensitive;
		set
		{
			if (_caseSensitive == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _caseSensitive, value);
			UpdateMatchPreview();
		}
	}

	/// <summary>Recently used patterns from the current session.</summary>
	public IReadOnlyList<string> RecentPatterns { get; }

	/// <summary>Whether there are recent patterns to display as quick-apply chips.</summary>
	public bool HasRecentPatterns => RecentPatterns.Count > 0;

	/// <summary>Live count of matching visible items in the active pane.</summary>
	public string MatchPreviewText
	{
		get => _matchPreviewText;
		private set => this.RaiseAndSetIfChanged(ref _matchPreviewText, value);
	}

	/// <summary>Inline validation error shown when confirming an empty/invalid pattern.</summary>
	public string ValidationError
	{
		get => _validationError;
		private set
		{
			if (_validationError == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _validationError, value);
			this.RaisePropertyChanged(nameof(HasValidationError));
		}
	}

	/// <summary>Whether an inline validation error is currently active.</summary>
	public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> OkCommand { get; }
	public ReactiveCommand<Unit, Unit> CancelCommand { get; }
	public ReactiveCommand<string, Unit> ApplyRecentPatternCommand { get; }

	[Splat.DependencyInjectionConstructor]
	public SelectionPatternDialogViewModel()
		: this("Select by pattern", "Wildcard pattern:", "Select")
	{
	}

	public SelectionPatternDialogViewModel(
		string title,
		string label,
		string confirmLabel,
		string initialPattern = "*",
		bool includeFolders = true,
		bool caseSensitive = false,
		IReadOnlyList<string>? recentPatterns = null,
		Func<string, bool, bool, int>? countMatches = null,
		bool isDeselect = false)
	{
		Title = title;
		Label = label;
		ConfirmLabel = confirmLabel;
		_pattern = initialPattern ?? string.Empty;
		_includeFolders = includeFolders;
		_caseSensitive = caseSensitive;
		_countMatches = countMatches;
		_isDeselect = isDeselect;
		RecentPatterns = recentPatterns is null
			? Array.Empty<string>()
			: recentPatterns.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();

		OkCommand = ReactiveCommand.Create(() =>
		{
			if (!WildcardMatcher.HasValidPattern(Pattern))
			{
				ValidationError = "Enter a wildcard pattern (e.g. *.png; *.jpg).";
				return;
			}

			ValidationError = string.Empty;
			DialogResult = true;
			OnClose();
		});

		CancelCommand = ReactiveCommand.Create(() =>
		{
			DialogResult = false;
			OnClose();
		});

		ApplyRecentPatternCommand = ReactiveCommand.Create<string>(pattern =>
		{
			if (string.IsNullOrWhiteSpace(pattern))
			{
				return;
			}

			Pattern = pattern;
			ValidationError = string.Empty;
		});

		UpdateMatchPreview();
	}

	private void UpdateMatchPreview()
	{
		if (_countMatches is null || !WildcardMatcher.HasValidPattern(_pattern))
		{
			MatchPreviewText = string.Empty;
			return;
		}

		var count = _countMatches(_pattern, _includeFolders, _caseSensitive);
		if (_isDeselect)
		{
			MatchPreviewText = count switch
			{
				<= 0 => "No selected matching items",
				1 => "1 selected matching item",
				_ => $"{count} selected matching items"
			};
			return;
		}

		MatchPreviewText = count switch
		{
			<= 0 => "No matching items",
			1 => "1 matching item",
			_ => $"{count} matching items"
		};
	}

	private void OnClose() => RequestClose?.Invoke(this, EventArgs.Empty);
}
