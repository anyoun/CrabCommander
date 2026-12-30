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
using System.Linq;
using System.Reactive;
using CrabCommander.Common;
using CrabCommander.UI.Models;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// The one dialog a copy or a move goes through: where the picked items go, and what to do
/// when the destination already has an item of that name. The answer covers the whole batch,
/// so nothing is overwritten without the user having chosen it.
/// </summary>
public class TransferConfirmViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
	/// <summary>Skip: the incoming item is left out and reported at the end. This is the default.</summary>
	public const string SkipLabel = "Skip the incoming item";

	/// <summary>Overwrite: the item in the destination is replaced.</summary>
	public const string OverwriteLabel = "Overwrite the item in the destination";

	/// <summary>Rename: the incoming item gets a number, like Total Commander's "name (1).ext".</summary>
	public const string RenameLabel = "Rename the incoming item";

	public string TargetPath
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public string Filter
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	} = "*.*";

	public bool CopyPermissions
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool Verify
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool FollowSymlinks
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool HasDuplicateBasenames { get; }

	public string DuplicateBasenameWarning { get; }

	public string? RelativeRootDirectory { get; }

	public bool CanPreserveRelativeStructure { get; }

	public bool PreserveRelativeStructure
	{
		get;
		set
		{
			if (field != value)
			{
				this.RaiseAndSetIfChanged(ref field, value);
				this.RaisePropertyChanged(nameof(ShowDuplicateBasenameWarning));
			}
		}
	}

	public bool ShowDuplicateBasenameWarning => HasDuplicateBasenames && !PreserveRelativeStructure;

	public string? EffectiveRelativeRootDirectory =>
		CanPreserveRelativeStructure && PreserveRelativeStructure ? RelativeRootDirectory : null;

	/// <summary>Which way this transfer goes. Drives the wording, not the logic.</summary>
	public TransferKind Kind { get; }

	/// <summary>"Copy \"readme.md\" to" / "Move 3 item(s) to".</summary>
	public string SourceDescription { get; }

	public string FollowSymlinksLabel { get; }

	public string PreserveRelativeStructureLabel { get; }

	public string PreserveRelativeStructureToolTip { get; }

	/// <summary>The whole-batch answer to an existing name in the destination.</summary>
	public IReadOnlyList<string> CollisionChoices { get; } = [SkipLabel, OverwriteLabel, RenameLabel];

	public string SelectedCollision
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	} = SkipLabel;

	/// <summary>The picked choice, as the transfer layer wants it.</summary>
	public TransferCollisionPolicy Collision => SelectedCollision switch
	{
		OverwriteLabel => TransferCollisionPolicy.Overwrite,
		RenameLabel => TransferCollisionPolicy.Rename,
		_ => TransferCollisionPolicy.Skip,
	};

	public bool? DialogResult { get; set; }

	public event EventHandler? RequestClose;

	public ReactiveCommand<Unit, Unit> OkCommand { get; }
	public ReactiveCommand<Unit, Unit> CancelCommand { get; }
	public ReactiveCommand<Unit, Unit> QueueCommand { get; }
	public ReactiveCommand<Unit, Unit> TreeCommand { get; }
	public ReactiveCommand<Unit, Unit> OptionsCommand { get; }
	public ReactiveCommand<Unit, Unit> AddF7Command { get; }
	public ReactiveCommand<Unit, Unit> AddF8Command { get; }

	public TransferConfirmViewModel(TransferOptions options)
	{
		var paths = options.SourcePaths.ToList();
		Kind = options.Kind;
		var verb = Kind == TransferKind.Move ? "Move" : "Copy";
		if (paths.Count == 1)
		{
			SourceDescription = $"{verb} \"{FileSystemPath.GetFileName(paths[0])}\" to";
		}
		else
		{
			SourceDescription = $"{verb} {paths.Count} item(s) to";
		}

		TargetPath = options.DestinationDirectory;
		FollowSymlinks = options.FollowSymlinks;
		HasDuplicateBasenames = options.HasDuplicateBasenames;
		RelativeRootDirectory = options.RelativeRootDirectory;
		CanPreserveRelativeStructure = !string.IsNullOrWhiteSpace(options.RelativeRootDirectory)
			&& !FileSystemPath.IsComputerRoot(options.RelativeRootDirectory);
		FollowSymlinksLabel = Kind == TransferKind.Move
			? "Follow symlinks (move link targets instead of links)"
			: "Follow symlinks (copy link targets instead of links)";
		PreserveRelativeStructureLabel = CanPreserveRelativeStructure
			? $"Preserve folder structure relative to {FormatShortRoot(options.RelativeRootDirectory!)}"
			: "Preserve relative folder structure";
		PreserveRelativeStructureToolTip = CanPreserveRelativeStructure
			? $"Recreate each item's subfolder path relative to {options.RelativeRootDirectory} inside the destination directory."
			: "Recreate each item's subfolder path relative to the search root inside the destination directory.";
		var actionGerund = Kind == TransferKind.Move ? "Moving" : "Copying";
		var structureHint = CanPreserveRelativeStructure
			? " Enable 'Preserve folder structure' above to keep them in separate subfolders."
			: string.Empty;
		DuplicateBasenameWarning = options.HasDuplicateBasenames
			? !string.IsNullOrWhiteSpace(options.DuplicateBasenameExample)
				? $"Multiple selected items share the same file name (e.g. \"{options.DuplicateBasenameExample}\"). {actionGerund} flat into the target folder may collide or overwrite.{structureHint}"
				: $"Multiple selected items share the same file name. {actionGerund} flat into the target folder may collide or overwrite.{structureHint}"
			: string.Empty;

		OkCommand = ReactiveCommand.Create(() =>
		{
			DialogResult = true;
			OnClose();
		});

		CancelCommand = ReactiveCommand.Create(() =>
		{
			DialogResult = false;
			OnClose();
		});

		// Placeholders for now
		QueueCommand = ReactiveCommand.Create(() => { });
		TreeCommand = ReactiveCommand.Create(() => { });
		OptionsCommand = ReactiveCommand.Create(() => { });
		AddF7Command = ReactiveCommand.Create(() => { });
		AddF8Command = ReactiveCommand.Create(() => { });
	}

	private static string FormatShortRoot(string root)
	{
		const int maxLength = 42;
		var trimmed = root.Trim();
		if (trimmed.Length <= maxLength)
		{
			return trimmed;
		}

		var sepIdx = trimmed.LastIndexOfAny(['/', '\\']);
		if (sepIdx > 0 && trimmed.Length - sepIdx <= maxLength - 2)
		{
			return $"…{trimmed[sepIdx..]}";
		}

		return $"…{trimmed[^(maxLength - 1)..]}";
	}

	private void OnClose() => RequestClose?.Invoke(this, EventArgs.Empty);
}
