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
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CrabCommander.Common.Search;
using CrabCommander.Common.Settings;
using HanumanInstitute.MvvmDialogs;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public enum SettingsSection
{
	Appearance = 0,
	EditorAndPreview = 1,
	Thumbnails = 2,
	Search = 3,
	Connections = 4,
	Updates = 5,
	General = 6,
}

public sealed record SettingsSectionItem(SettingsSection Section, string Title);

public sealed class UnsandboxedRemoteServerRowViewModel
{
	public UnsandboxedRemoteServerRowViewModel(string serverKey, Action<UnsandboxedRemoteServerRowViewModel> revoke)
	{
		ServerKey = serverKey;
		RevokeCommand = ReactiveCommand.Create(() => revoke(this));
	}

	public string ServerKey { get; }

	public ReactiveCommand<Unit, Unit> RevokeCommand { get; }
}

/// <summary>
/// Master-detail settings dialog offering Appearance, General, Editor &amp; Preview, Thumbnails,
/// Search &amp; Indexing (with live host capability diagnostics), Connections, and Updates.
/// </summary>
public class SettingsViewModel : ViewModelBase, IModalDialogViewModel
{
	public static IReadOnlyList<string> BackendModeLabels { get; } =
	[
		"Auto (Prefer external indexer)",
		"External indexer only",
		"Built-in .NET engine only",
	];

	private readonly IDialogService _dialogService;
	private readonly Action<string> _preview;
	private readonly Func<SearchProbeOptions, CancellationToken, Task<SearchCapabilities>>? _probeSearchCapabilities;
	private string _selectedThemeName;
	private SettingsSection _selectedSection = SettingsSection.Appearance;

	/// <param name="themeNames">The themes to offer.</param>
	/// <param name="currentThemeName">The theme that is applied now.</param>
	/// <param name="preview">Called with a name whenever the selection changes.</param>
	/// <param name="dialogService">Used to close the dialog.</param>
	public SettingsViewModel(
		IReadOnlyList<string> themeNames,
		string currentThemeName,
		Action<string> preview,
		IDialogService dialogService,
		bool isolateEveryPreviewedFile = false,
		bool allowUnsandboxedPreview = false,
		int thumbnailMemoryCacheEntries = 256,
		int thumbnailDiskBudgetMb = 512,
		string thumbnailCacheUsageText = "",
		Func<string>? clearThumbnailCache = null,
		Func<SettingsViewModel, Task>? manageTrustedHosts = null,
		bool slowLinkMode = false,
		string externalEditorCommand = "",
		bool externalEditorUseTerminal = false,
		string? currentRemoteServerKey = null,
		bool allowUnsandboxedRemoteThumbnails = false,
		IReadOnlyList<string>? unsandboxedRemoteServers = null,
		Action<string>? revokeUnsandboxedRemoteServer = null,
		bool autoCheckUpdates = true,
		bool showMenuBar = true,
		bool? isCompactMenuBarSupported = null,
		int indexedSearchBackendMode = 0,
		string customPlocatePath = "",
		string customEverythingInstance = "",
		string jumpHardIgnoreDirs = JumpNoiseFilter.DefaultRawList,
		string searchDefaultExcludeGlobs = "",
		int searchMaxFileSizeMb = 10,
		Func<SearchProbeOptions, CancellationToken, Task<SearchCapabilities>>? probeSearchCapabilities = null,
		SearchCapabilities? initialSearchCapabilities = null,
		SettingsSection initialSection = SettingsSection.Appearance,
		bool autoRefreshLocalFolders = true)
	{
		ThemeNames = themeNames;
		_preview = preview;
		_dialogService = dialogService;
		_probeSearchCapabilities = probeSearchCapabilities;
		_selectedThemeName = themeNames.Contains(currentThemeName) ? currentThemeName : themeNames[0];
		_selectedSection = initialSection;

		Sections =
		[
			new(SettingsSection.Appearance, "Appearance"),
			new(SettingsSection.General, "General"),
			new(SettingsSection.EditorAndPreview, "Editor & Preview"),
			new(SettingsSection.Thumbnails, "Thumbnails"),
			new(SettingsSection.Search, "Search"),
			new(SettingsSection.Connections, "Connections"),
			new(SettingsSection.Updates, "Updates"),
		];
		_selectedSectionItem = Sections.FirstOrDefault(s => s.Section == _selectedSection) ?? Sections[0];

		IsolateEveryPreviewedFile = isolateEveryPreviewedFile;
		AllowUnsandboxedPreview = allowUnsandboxedPreview;
		_thumbnailMemoryCacheEntries = Math.Clamp(thumbnailMemoryCacheEntries, 8, 8192);
		_thumbnailDiskBudgetMb = Math.Clamp(thumbnailDiskBudgetMb, 4, 16384);
		ThumbnailCacheUsageText = thumbnailCacheUsageText;
		SlowLinkMode = slowLinkMode;
		ExternalEditorCommand = externalEditorCommand ?? string.Empty;
		ExternalEditorUseTerminal = externalEditorUseTerminal;
		AutoCheckUpdates = autoCheckUpdates;
		ShowMenuBar = showMenuBar;
		IsCompactMenuBarSupported = isCompactMenuBarSupported ?? !OperatingSystem.IsMacOS();
		AutoRefreshLocalFolders = autoRefreshLocalFolders;
		CurrentRemoteServerKey = ServerPreferencesStore.TryNormalizeRemoteServerKey(currentRemoteServerKey);
		AllowUnsandboxedRemoteThumbnails = IsRemoteSession && allowUnsandboxedRemoteThumbnails;

		_indexedSearchBackendMode = Math.Clamp(indexedSearchBackendMode, 0, BackendModeLabels.Count - 1);
		CustomPlocatePath = customPlocatePath ?? string.Empty;
		CustomEverythingInstance = customEverythingInstance ?? string.Empty;
		JumpHardIgnoreDirs = jumpHardIgnoreDirs ?? JumpNoiseFilter.DefaultRawList;
		SearchDefaultExcludeGlobs = searchDefaultExcludeGlobs ?? string.Empty;
		_searchMaxFileSizeMb = Math.Clamp(searchMaxFileSizeMb, 1, 100);

		ApplySearchCapabilities(initialSearchCapabilities ?? SearchCapabilities.InternalOnlyDefault);

		if (unsandboxedRemoteServers is not null)
		{
			var seen = new HashSet<string>(StringComparer.Ordinal);
			foreach (var rawKey in unsandboxedRemoteServers)
			{
				var key = ServerPreferencesStore.TryNormalizeRemoteServerKey(rawKey);
				if (key is null || !seen.Add(key))
				{
					continue;
				}

				if (CurrentRemoteServerKey is not null &&
					string.Equals(key, CurrentRemoteServerKey, StringComparison.Ordinal))
				{
					continue;
				}

				UnsandboxedRemoteServers.Add(new UnsandboxedRemoteServerRowViewModel(
					key,
					row =>
					{
						revokeUnsandboxedRemoteServer?.Invoke(row.ServerKey);
						UnsandboxedRemoteServers.Remove(row);
						this.RaisePropertyChanged(nameof(HasUnsandboxedRemoteServers));
						this.RaisePropertyChanged(nameof(HasAnyRemoteSandboxSection));
					}));
			}
		}

		ClearThumbnailCacheCommand = ReactiveCommand.Create(() =>
		{
			if (clearThumbnailCache is not null)
			{
				ThumbnailCacheUsageText = clearThumbnailCache();
			}
		});
		ManageTrustedHostsCommand = ReactiveCommand.CreateFromTask(async () =>
		{
			if (manageTrustedHosts is not null)
			{
				await manageTrustedHosts(this);
			}
		});
		ReprobeSearchCapabilitiesCommand = ReactiveCommand.CreateFromTask(() => ReprobeSearchCapabilitiesAsync());

		OkCommand = ReactiveCommand.Create(() => Close(true));
		CancelCommand = ReactiveCommand.Create(() => Close(false));
	}

	public IReadOnlyList<SettingsSectionItem> Sections { get; }

	private SettingsSectionItem _selectedSectionItem;
	public SettingsSectionItem SelectedSectionItem
	{
		get => _selectedSectionItem;
		set
		{
			if (value is null || ReferenceEquals(_selectedSectionItem, value))
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _selectedSectionItem, value);
			SelectedSection = value.Section;
		}
	}

	public SettingsSection SelectedSection
	{
		get => _selectedSection;
		set
		{
			if (_selectedSection == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref _selectedSection, value);
			var matching = Sections.FirstOrDefault(s => s.Section == value);
			if (matching is not null && !ReferenceEquals(_selectedSectionItem, matching))
			{
				_selectedSectionItem = matching;
				this.RaisePropertyChanged(nameof(SelectedSectionItem));
			}

			this.RaisePropertyChanged(nameof(IsAppearanceSection));
			this.RaisePropertyChanged(nameof(IsGeneralSection));
			this.RaisePropertyChanged(nameof(IsEditorAndPreviewSection));
			this.RaisePropertyChanged(nameof(IsThumbnailsSection));
			this.RaisePropertyChanged(nameof(IsSearchSection));
			this.RaisePropertyChanged(nameof(IsConnectionsSection));
			this.RaisePropertyChanged(nameof(IsUpdatesSection));
		}
	}

	public bool IsAppearanceSection => _selectedSection == SettingsSection.Appearance;
	public bool IsGeneralSection => _selectedSection == SettingsSection.General;
	public bool IsEditorAndPreviewSection => _selectedSection == SettingsSection.EditorAndPreview;
	public bool IsThumbnailsSection => _selectedSection == SettingsSection.Thumbnails;
	public bool IsSearchSection => _selectedSection == SettingsSection.Search;
	public bool IsConnectionsSection => _selectedSection == SettingsSection.Connections;
	public bool IsUpdatesSection => _selectedSection == SettingsSection.Updates;

	public IReadOnlyList<string> ThemeNames { get; }

	public bool IsolateEveryPreviewedFile
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool AllowUnsandboxedPreview
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public string? CurrentRemoteServerKey { get; }

	public bool IsRemoteSession => CurrentRemoteServerKey is not null;

	public bool AllowUnsandboxedRemoteThumbnails
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public ObservableCollection<UnsandboxedRemoteServerRowViewModel> UnsandboxedRemoteServers { get; } = [];

	public bool HasUnsandboxedRemoteServers => UnsandboxedRemoteServers.Count > 0;

	public bool HasAnyRemoteSandboxSection => IsRemoteSession || HasUnsandboxedRemoteServers;

	public bool SlowLinkMode
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public string ExternalEditorCommand
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	} = string.Empty;

	public bool ExternalEditorUseTerminal
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool AutoCheckUpdates
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool IsCompactMenuBarSupported { get; }

	public bool ShowMenuBar
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool AutoRefreshLocalFolders
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	// -- Search & Indexing --
	private int _indexedSearchBackendMode;
	public int IndexedSearchBackendMode
	{
		get => _indexedSearchBackendMode;
		set => this.RaiseAndSetIfChanged(ref _indexedSearchBackendMode, Math.Clamp(value, 0, BackendModeLabels.Count - 1));
	}

	public string CustomPlocatePath
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value ?? string.Empty);
	} = string.Empty;

	public string CustomEverythingInstance
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value ?? string.Empty);
	} = string.Empty;

	public string JumpHardIgnoreDirs
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value ?? string.Empty);
	} = JumpNoiseFilter.DefaultRawList;

	public string SearchDefaultExcludeGlobs
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value ?? string.Empty);
	} = string.Empty;

	private int _searchMaxFileSizeMb;
	public int SearchMaxFileSizeMb
	{
		get => _searchMaxFileSizeMb;
		set
		{
			var clamped = Math.Clamp(value, 1, 100);
			this.RaiseAndSetIfChanged(ref _searchMaxFileSizeMb, clamped);
			this.RaisePropertyChanged(nameof(SearchMaxFileSizeMbDecimal));
		}
	}

	public decimal? SearchMaxFileSizeMbDecimal
	{
		get => _searchMaxFileSizeMb;
		set => SearchMaxFileSizeMb = (int)(value ?? 10);
	}

	public string SearchHostOsLabel
	{
		get;
		private set
		{
			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(IsLinuxSearchHost));
			this.RaisePropertyChanged(nameof(IsWindowsSearchHost));
		}
	} = SearchCapabilities.InternalOnlyDefault.HostOs;

	public bool IsLinuxSearchHost => string.Equals(SearchHostOsLabel, "linux", StringComparison.OrdinalIgnoreCase);
	public bool IsWindowsSearchHost => string.Equals(SearchHostOsLabel, "windows", StringComparison.OrdinalIgnoreCase);

	public string IndexedToolSummary
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = string.Empty;

	public string IndexedToolDiagnostic
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = string.Empty;

	public bool IsIndexedToolReady
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public string FullTextToolSummary
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = string.Empty;

	public bool IsProbingSearchCapabilities
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public ICommand ReprobeSearchCapabilitiesCommand { get; }

	public Task ReprobeSearchCapabilitiesAsync(CancellationToken cancellationToken = default) =>
		ReprobeSearchCapabilitiesAsync(forceRefresh: true, cancellationToken);

	public async Task ReprobeSearchCapabilitiesAsync(bool forceRefresh, CancellationToken cancellationToken = default)
	{
		if (_probeSearchCapabilities is null || IsProbingSearchCapabilities)
		{
			return;
		}

		IsProbingSearchCapabilities = true;
		try
		{
			var options = new SearchProbeOptions(
				ForceRefresh: forceRefresh,
				CustomPlocatePath: CustomPlocatePath.Trim(),
				CustomEverythingInstance: CustomEverythingInstance.Trim());
			var caps = await _probeSearchCapabilities(options, cancellationToken);
			if (cancellationToken.IsCancellationRequested)
			{
				return;
			}

			ApplySearchCapabilities(caps);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
		}
		catch (Exception ex)
		{
			IndexedToolSummary = "Probe failed";
			IndexedToolDiagnostic = ex.Message;
			IsIndexedToolReady = false;
			FullTextToolSummary = string.Empty;
		}
		finally
		{
			IsProbingSearchCapabilities = false;
		}
	}

	public string IndexedSetupHint => SearchHostOsLabel.ToLowerInvariant() switch
	{
		"windows" => "Setup: Install Everything 1.5 Beta (unnamed pipe) or 1.5 Alpha (instance \"1.5a\") and keep it running in your user session.",
		"macos" => "Setup: Enable Spotlight indexing on your volume (e.g. `sudo mdutil -i on /`).",
		_ => "Setup: Install `plocate` and build its index (`sudo updatedb`).",
	};

	public void ApplySearchCapabilities(SearchCapabilities caps)
	{
		ArgumentNullException.ThrowIfNull(caps);
		SearchHostOsLabel = string.IsNullOrWhiteSpace(caps.HostOs) ? "unknown" : caps.HostOs;
		this.RaisePropertyChanged(nameof(IndexedSetupHint));
		IsIndexedToolReady = caps.IndexedSearch.IsAvailable;
		var versionPart = string.IsNullOrWhiteSpace(caps.IndexedSearch.Version) ? string.Empty : $" ({caps.IndexedSearch.Version})";
		var statePart = caps.IndexedSearch.IsAvailable ? "Ready" : "Fallback";
		IndexedToolSummary = $"{caps.IndexedSearch.ToolName}{versionPart} · {statePart}";
		IndexedToolDiagnostic = caps.IndexedSearch.DiagnosticMessage ?? string.Empty;
		FullTextToolSummary = $"{caps.FullTextSearch.ToolName} ({caps.FullTextSearch.Version}) · {(caps.FullTextSearch.IsAvailable ? "Ready" : "Unavailable")}";
	}

	private int _thumbnailMemoryCacheEntries;
	public int ThumbnailMemoryCacheEntries
	{
		get => _thumbnailMemoryCacheEntries;
		set
		{
			var clamped = Math.Clamp(value, 8, 8192);
			this.RaiseAndSetIfChanged(ref _thumbnailMemoryCacheEntries, clamped);
			this.RaisePropertyChanged(nameof(ThumbnailMemoryCacheEntriesDecimal));
		}
	}

	public decimal? ThumbnailMemoryCacheEntriesDecimal
	{
		get => _thumbnailMemoryCacheEntries;
		set => ThumbnailMemoryCacheEntries = (int)(value ?? 256);
	}

	private int _thumbnailDiskBudgetMb;
	public int ThumbnailDiskBudgetMb
	{
		get => _thumbnailDiskBudgetMb;
		set
		{
			var clamped = Math.Clamp(value, 4, 16384);
			this.RaiseAndSetIfChanged(ref _thumbnailDiskBudgetMb, clamped);
			this.RaisePropertyChanged(nameof(ThumbnailDiskBudgetMbDecimal));
		}
	}

	public decimal? ThumbnailDiskBudgetMbDecimal
	{
		get => _thumbnailDiskBudgetMb;
		set => ThumbnailDiskBudgetMb = (int)(value ?? 512);
	}

	public string ThumbnailCacheUsageText
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = string.Empty;

	public ICommand ClearThumbnailCacheCommand { get; }

	public ICommand ManageTrustedHostsCommand { get; }

	/// <summary>The selected theme; changing it previews the theme immediately.</summary>
	public string SelectedThemeName
	{
		get => _selectedThemeName;
		set
		{
			if (!string.IsNullOrEmpty(value))
			{
				this.RaiseAndSetIfChanged(ref _selectedThemeName, value);
				_preview(value);
			}
		}
	}

	public bool? DialogResult
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public ICommand OkCommand { get; }

	public ICommand CancelCommand { get; }

	private void Close(bool accepted)
	{
		DialogResult = accepted;
		_dialogService.Close(this);
	}
}
