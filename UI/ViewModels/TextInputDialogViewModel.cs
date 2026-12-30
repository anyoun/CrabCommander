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
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// The one place the app asks for a line of text. Shared by New Folder and Rename: a title,
/// a label, a single-line box, Enter commits and Escape answers nothing.
/// </summary>
public class TextInputDialogViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
	/// <summary>What the dialog is for, shown in the window's title bar.</summary>
	public string Title { get; }

	/// <summary>The line above the box, so the box is never an unlabelled guess.</summary>
	public string Label { get; }

	private readonly Func<string, string?>? _validate;

	/// <summary>The initial text passed when the dialog was constructed.</summary>
	public string InitialText { get; }

	/// <summary>Zero-based start index of the initial text selection when the dialog opens.</summary>
	public int InitialSelectionStart { get; }

	/// <summary>Exclusive end index of the initial text selection when the dialog opens.</summary>
	public int InitialSelectionEnd { get; }

	/// <summary>Whether the initial selection covers only a substring (such as a file stem) rather than the whole text.</summary>
	public bool HasPartialInitialSelection => InitialSelectionStart > 0 || InitialSelectionEnd < InitialText.Length;

	/// <summary>The box's contents: the caller's initial text, preselected when the dialog opens.</summary>
	public string Text
	{
		get;
		set
		{
			if (field == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref field, value);
			ValidationError = null;
		}
	}

	/// <summary>Inline validation feedback shown when the caller's validator refuses <see cref="Text"/>.</summary>
	public string? ValidationError
	{
		get;
		private set
		{
			if (field == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(HasValidationError));
		}
	}

	public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);

	/// <summary>The OK button's own words ("Create", "Rename"), so the button says what it does.</summary>
	public string ConfirmLabel { get; }

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> OkCommand { get; }
	public ReactiveCommand<Unit, Unit> CancelCommand { get; }

	[Splat.DependencyInjectionConstructor]
	public TextInputDialogViewModel(
		string title,
		string label,
		string initialText,
		string confirmLabel = "OK",
		Func<string, string?>? validate = null)
		: this(title, label, initialText, confirmLabel, validate, initialSelectionStart: 0, initialSelectionEnd: null)
	{
	}

	public TextInputDialogViewModel(
		string title,
		string label,
		string initialText,
		string confirmLabel,
		Func<string, string?>? validate,
		int initialSelectionStart,
		int? initialSelectionEnd)
	{
		Title = title;
		Label = label;
		InitialText = initialText ?? string.Empty;
		InitialSelectionStart = Math.Clamp(initialSelectionStart, 0, InitialText.Length);
		InitialSelectionEnd = Math.Clamp(initialSelectionEnd ?? InitialText.Length, InitialSelectionStart, InitialText.Length);
		Text = InitialText;
		ConfirmLabel = confirmLabel;
		_validate = validate;

		OkCommand = ReactiveCommand.Create(() =>
		{
			var error = _validate?.Invoke(Text);
			if (!string.IsNullOrEmpty(error))
			{
				ValidationError = error;
				return;
			}

			ValidationError = null;
			DialogResult = true;
			OnClose();
		});

		CancelCommand = ReactiveCommand.Create(() =>
		{
			DialogResult = false;
			OnClose();
		});
	}

	private void OnClose() => RequestClose?.Invoke(this, EventArgs.Empty);
}
