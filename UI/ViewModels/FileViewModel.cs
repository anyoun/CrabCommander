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
using System.Windows.Input;
using CrabCommander.Common;
using CrabCommander.UI.Themes;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels
{
	public class FileViewModel : ViewModelBase
	{
		private readonly FileOrDirectory _f;
		private string? _extension;
		private string? _size;
		private string? _lastWriteTime;

		public FileViewModel(FileOrDirectory f, ICommand? activated = null)
		{
			_f = f;
			Category = FileTyper.GetCategory(_f);
			Activated = activated;
		}

		public FileOrDirectory Entry => _f;

		/// <summary>
		/// What the entry is, as decided by <see cref="FileTyper"/>. The view uses it to pick the
		/// icon's colour out of the theme.
		/// </summary>
		public virtual FileTypeCategory Category { get; }

		public virtual string Icon { get => FileIcons.Glyph(Category); }

		public virtual string FullPath { get => _f.FullPath; }

		public virtual bool IsDirectory { get => _f.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory; }

		public virtual string Name { get => _f.Name; }

		/// <summary>Raw byte count for sorting; directories sort with <c>-1</c>.</summary>
		public virtual long SizeBytes => IsDirectory ? -1L : (_f.File?.SizeBytes ?? 0L);

		/// <summary>UTC timestamp used for chronological sorting across locales and time zones.</summary>
		public virtual DateTime LastWriteTimeUtc => _f.LastWriteTime?.ToDateTime() ?? DateTime.MinValue;

		/// <summary>File extension without the leading dot, or empty for directories and extensionless files.</summary>
		public virtual string Extension
		{
			get
			{
				if (IsDirectory)
				{
					return string.Empty;
				}

				if (_extension is null)
				{
					var ext = Path.GetExtension(Name.AsSpan()).TrimStart('.');
					_extension = ext.IsEmpty ? string.Empty : new string(ext);
				}

				return _extension;
			}
		}

		/// <summary>Human-readable entry type label (<c>"Folder"</c> or category name).</summary>
		public virtual string TypeName => IsDirectory ? "Folder" : Category switch
		{
			FileTypeCategory.GenericFile => nameof(FileTypeCategory.GenericFile),
			FileTypeCategory.Directory => nameof(FileTypeCategory.Directory),
			FileTypeCategory.Image => nameof(FileTypeCategory.Image),
			FileTypeCategory.Video => nameof(FileTypeCategory.Video),
			FileTypeCategory.Audio => nameof(FileTypeCategory.Audio),
			FileTypeCategory.Document => nameof(FileTypeCategory.Document),
			FileTypeCategory.Spreadsheet => nameof(FileTypeCategory.Spreadsheet),
			FileTypeCategory.Presentation => nameof(FileTypeCategory.Presentation),
			FileTypeCategory.Archive => nameof(FileTypeCategory.Archive),
			FileTypeCategory.Code => nameof(FileTypeCategory.Code),
			FileTypeCategory.Executable => nameof(FileTypeCategory.Executable),
			FileTypeCategory.Library => nameof(FileTypeCategory.Library),
			_ => Category.ToString(),
		};

		public virtual string Size
		{
			get
			{
				if (IsDirectory)
				{
					return "<DIR>";
				}

				return _size ??= ByteSizeFormatter.Format(_f.File?.SizeBytes ?? 0L);
			}
		}

		public string LastWriteTime
			=> _lastWriteTime ??= (_f.LastWriteTime?.ToDateTime() ?? DateTime.MinValue).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

		public ICommand? Activated { get; private set; }

		/// <summary>Rebinds row activation to the owning pane after swapping panes.</summary>
		internal void RebindActivated(ICommand? activated) => Activated = activated;

		protected void ClearExtensionCache() => _extension = null;

		public override string ToString()
		{
			return $"FileViewModel <{FullPath}>";
		}
	}

	public class ParentDirectoryFileViewModel : FileViewModel
	{
		public ParentDirectoryFileViewModel(FileOrDirectory file, ICommand? activated = null) : base(file,
			activated)
		{
		}

		public override bool IsDirectory { get => true; }

		/// <summary>The ".." row goes up a level, so it gets the turn-up glyph, not a folder.</summary>
		public override string Icon { get => FileIcons.UpArrow; }

		public override string Name { get => ".."; }

		public override long SizeBytes => -1L;

		public override string Extension => string.Empty;

		public override string TypeName => FileSystemPath.IsComputerRoot(FullPath)
			? FileSystemPath.ComputerRootDisplayName
			: string.Empty;

		public override string Size => FileSystemPath.IsComputerRoot(FullPath)
			? $"<{FileSystemPath.ComputerRootDisplayName}>"
			: "";

		public override string ToString()
		{
			return $"ParentDirectoryFileViewModel <{FullPath}>";
		}
	}

	public class DriveFileViewModel : FileViewModel
	{
		private readonly string _rawDriveType;
		private readonly string _driveTypeLabel;
		private readonly string _fileSystemName;
		private readonly long? _freeBytes;
		private readonly long? _totalBytes;
		private readonly bool _isReady;
		private readonly string _label;
		private readonly string _freeSpace;
		private readonly string _totalSize;

		public DriveFileViewModel(FileOrDirectory driveEntry, ICommand? activated = null)
			: base(driveEntry, activated)
		{
			var info = driveEntry.Directory?.DriveInfo;
			_label = info?.Label?.Trim() ?? string.Empty;
			_rawDriveType = info?.DriveType?.Trim() ?? string.Empty;
			_driveTypeLabel = FormatDriveTypeLabel(info?.DriveType);
			_fileSystemName = info?.FileSystem?.Trim() ?? string.Empty;
			_freeBytes = info is { HasFreeBytes: true } ? info.FreeBytes : null;
			_totalBytes = info is { HasTotalBytes: true } ? info.TotalBytes : null;
			_isReady = info?.IsReady ?? true;
			_freeSpace = _freeBytes is { } free ? ByteSizeFormatter.Format(free) : string.Empty;
			_totalSize = _totalBytes is { } total ? ByteSizeFormatter.Format(total) : string.Empty;
		}

		public override FileTypeCategory Category => FileTypeCategory.Directory;

		public override string Icon => _rawDriveType.ToLowerInvariant() switch
		{
			"removable" => UiIcons.SdCard,
			"network" => UiIcons.NetworkWired,
			"cdrom" or "optical" => UiIcons.CompactDisc,
			"ram" or "ramdisk" => UiIcons.Memory,
			_ => UiIcons.HardDrive,
		};

		public override bool IsDirectory => true;

		public string DriveTypeLabel => _driveTypeLabel;

		public override string TypeName => _driveTypeLabel;

		public string FileSystemName => _fileSystemName;

		public long? FreeBytes => _freeBytes;

		public long? TotalBytes => _totalBytes;

		public bool IsReady => _isReady;

		public string Label => _label;

		public string FreeSpace => _freeSpace;

		public string TotalSize => _totalSize;

		public override long SizeBytes => _totalBytes ?? -1L;

		public override string Size => _totalSize.Length > 0 ? _totalSize : "<DIR>";

		public override string Extension => string.Empty;

		private static string FormatDriveTypeLabel(string? driveType) =>
			DriveVolume.FormatDriveTypeDisplayName(driveType);

		public override string ToString()
		{
			return $"DriveFileViewModel <{FullPath}>";
		}
	}

	/// <summary>
	/// Top-level file or directory row produced by inline search, carrying its relative
	/// <see cref="Location"/>, content hit count, and optional grouped match-line children.
	/// </summary>
	public class SearchResultFileViewModel : FileViewModel
	{
		private string _location;
		private bool _isExpanded;

		public SearchResultFileViewModel(
			FileOrDirectory entry,
			string location,
			int hitCount = 0,
			bool isGroupedContentRow = false,
			bool isExpanded = true,
			IReadOnlyList<CrabCommander.Common.Search.ContentLineMatch>? matches = null,
			IReadOnlyList<int>? searchMatchedIndices = null,
			ICommand? activated = null)
			: base(entry, activated)
		{
			_location = location ?? string.Empty;
			HitCount = hitCount;
			IsGroupedContentRow = isGroupedContentRow;
			_isExpanded = isExpanded;
			Matches = matches ?? Array.Empty<CrabCommander.Common.Search.ContentLineMatch>();
			SearchMatchedIndices = searchMatchedIndices ?? Array.Empty<int>();
		}

		public string Location
		{
			get => _location;
			set => this.RaiseAndSetIfChanged(ref _location, value ?? string.Empty);
		}

		public int HitCount { get; }

		public bool IsGroupedContentRow { get; internal set; }

		public bool IsExpanded
		{
			get => _isExpanded;
			set => this.RaiseAndSetIfChanged(ref _isExpanded, value);
		}

		public IReadOnlyList<CrabCommander.Common.Search.ContentLineMatch> Matches { get; }

		public IReadOnlyList<int> SearchMatchedIndices { get; }

		/// <summary>Updates this row in place after its underlying file or ancestor directory is renamed.</summary>
		public void ApplyRename(string newName, string newFullPath, string newLocation)
		{
			Entry.Name = newName;
			Entry.FullPath = newFullPath;
			ClearExtensionCache();
			Location = newLocation;
			this.RaisePropertyChanged(nameof(Name));
			this.RaisePropertyChanged(nameof(FullPath));
			this.RaisePropertyChanged(nameof(Extension));
		}

		public override string ToString() => $"SearchResultFileViewModel <{FullPath}>";
	}

	/// <summary>
	/// Child match-line row rendered beneath an expanded grouped <see cref="SearchResultFileViewModel"/>.
	/// Inherits <see cref="FullPath"/> from <see cref="ParentResult"/> so preview/editor commands target the file.
	/// </summary>
	public class SearchMatchLineFileViewModel : FileViewModel
	{
		public SearchMatchLineFileViewModel(
			SearchResultFileViewModel parentResult,
			int lineNumber,
			long absoluteByteOffset,
			string lineText,
			bool lineTruncated,
			bool isContext,
			IReadOnlyList<CrabCommander.Common.Search.SubmatchSpan>? submatches = null,
			ICommand? activated = null)
			: base(parentResult?.Entry ?? throw new ArgumentNullException(nameof(parentResult)), activated)
		{
			ParentResult = parentResult;
			LineNumber = lineNumber;
			AbsoluteByteOffset = absoluteByteOffset;
			LineText = lineText ?? string.Empty;
			LineTruncated = lineTruncated;
			IsContext = isContext;
			Submatches = submatches ?? Array.Empty<CrabCommander.Common.Search.SubmatchSpan>();
		}

		public SearchMatchLineFileViewModel(
			SearchResultFileViewModel parentResult,
			CrabCommander.Common.Search.ContentLineMatch match,
			ICommand? activated = null)
			: this(
				parentResult,
				(match ?? throw new ArgumentNullException(nameof(match))).LineNumber,
				match.AbsoluteByteOffset,
				match.LineText,
				match.LineTruncated,
				match.IsContext,
				match.Submatches,
				activated)
		{
		}

		public SearchResultFileViewModel ParentResult { get; }

		public int LineNumber { get; }

		public long AbsoluteByteOffset { get; }

		public string LineText { get; }

		public bool LineTruncated { get; }

		public bool IsContext { get; }

		public IReadOnlyList<CrabCommander.Common.Search.SubmatchSpan> Submatches { get; }

		public override string FullPath => ParentResult.FullPath;

		public override bool IsDirectory => false;

		public override string Name => LineText;

		public override long SizeBytes => -1L;

		public override string Size => string.Empty;

		public override string Extension => string.Empty;

		public override string TypeName => string.Empty;

		public override string Icon => string.Empty;

		public override DateTime LastWriteTimeUtc => ParentResult.LastWriteTimeUtc;

		public override string ToString() => $"SearchMatchLineFileViewModel <{FullPath}:{LineNumber}>";
	}

	/// <summary>
	/// Trailing muted cue row rendered beneath an expanded grouped <see cref="SearchResultFileViewModel"/>
	/// when displayed match lines are truncated below <see cref="SearchResultFileViewModel.HitCount"/>.
	/// </summary>
	public class SearchMoreMatchesRowViewModel : FileViewModel
	{
		public SearchMoreMatchesRowViewModel(
			SearchResultFileViewModel parentResult,
			int hiddenMatchCount,
			ICommand? activated = null)
			: base(parentResult?.Entry ?? throw new ArgumentNullException(nameof(parentResult)), activated)
		{
			ParentResult = parentResult;
			HiddenMatchCount = Math.Max(1, hiddenMatchCount);
			DisplayText = HiddenMatchCount == 1
				? "… 1 more match"
				: $"… {HiddenMatchCount:N0} more matches";
		}

		public SearchResultFileViewModel ParentResult { get; }

		public int HiddenMatchCount { get; }

		public string DisplayText { get; }

		public override string FullPath => ParentResult.FullPath;

		public override bool IsDirectory => false;

		public override string Name => DisplayText;

		public override long SizeBytes => -1L;

		public override string Size => string.Empty;

		public override string Extension => string.Empty;

		public override string TypeName => string.Empty;

		public override string Icon => string.Empty;

		public override DateTime LastWriteTimeUtc => ParentResult.LastWriteTimeUtc;

		public override string ToString() => $"SearchMoreMatchesRowViewModel <{FullPath}:+{HiddenMatchCount}>";
	}
}
