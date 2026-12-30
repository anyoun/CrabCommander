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
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls.Selection;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Models;
using CrabCommander.UI.Preview;
using CrabCommander.UI.Services;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using DynamicData.Binding;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using ReactiveUI;
using Splat;
using UI.Utils;
using ILogger = CrabCommander.Common.ILogger;
using SearchHistoryEntry = CrabCommander.UI.Models.SearchHistoryEntry;
using SortDirection = CrabCommander.Common.Settings.SortDirection;

namespace CrabCommander.UI.ViewModels;

public enum PaneOperationKind
{
	None,
	Copy,
	Move,
	Delete,
	Trash,
}

public sealed record PaneOperationTelemetry(
	PaneOperationKind Kind,
	int ItemsDone,
	int ItemsTotal,
	long BytesDone,
	long BytesTotal,
	double? BytesPerSecond,
	double Percent)
{
	public static readonly PaneOperationTelemetry Empty =
		new(PaneOperationKind.None, 0, 0, 0, 0, null, 0);
}

public sealed record NavigationHistoryItem(
	int Index,
	string Title,
	string Path,
	bool IsCurrent,
	ICommand JumpCommand)
{
	public string DisplayPath => FileSystemPath.IsComputerRoot(Path)
		? FileSystemPath.ComputerRootDisplayName
		: Path;
}

public class PaneViewModel : ViewModelBase, IDisposable
{
	/// <summary>Default delay before surfacing the subtle pane loading indicator.</summary>
	public static readonly TimeSpan DefaultLoadingIndicatorDelay = TimeSpan.FromMilliseconds(500);

	private readonly static ILogger Logger = LoggerFactory.CreateLogger();

	private IFileProvider _fileProvider;

	private readonly IDialogService _dialogService;

	private readonly MainViewModel _main;

	private readonly TimeProvider _timeProvider;
	private readonly SettingsService? _settingsService;
	private readonly SearchHistoryStore? _searchHistoryStore;
	private readonly string _serverKey;
	private volatile bool _hasPendingInlineSearchDebounce;

	private readonly TimeSpan _loadingIndicatorDelay;

	private readonly ICommand _activateEntryCommand;

	private readonly object _navigationSync = new();
	private readonly object _headlessUiSync = new();

	private CancellationTokenSource? _transferCancellation;

	private CancellationTokenSource? _navigationCts;

	private CancellationTokenSource? _completionCts;

	private CancellationTokenSource? _loadingDelayCts;

	private CancellationTokenSource? _volumeSpaceCts;

	private ITimer? _loadingDelayTimer;

	private string? _lastVolumeSpacePath;

	private long _lastVolumeSpaceTick;

	private long _volumeSpaceGeneration;

	private int _disposed;

	private readonly object _watcherSync = new();

	private IDirectoryWatcher? _directoryWatcher;

	private Func<string, IDirectoryWatcher>? _directoryWatcherFactory;

	private int _watcherGeneration;

	private string? _pendingWatchedPath;

	private Task? _watcherStartTask;

	private Task? _watcherDisposeTask;

	private int _watcherUpdateSuppressCount;

	private int _autoRefreshInFlight;

	private string? _autoRefreshPendingPath;

	private const long VolumeSpaceCacheMs = 5000;

	private string _transferStatus = string.Empty;

	private double _percent;

	/// <summary>The unfiltered listing, in the order the provider gave it, ".." row first.</summary>
	private List<FileViewModel> _allEntries = [];

	/// <summary>Cached result of sorting <see cref="_allEntries"/> for <see cref="ActiveSort"/>.</summary>
	private IReadOnlyList<FileViewModel> _sortedEntries = [];

	private string _filter = string.Empty;

	private int _filterVersion;

	private string _emptyMessage = string.Empty;

	private string _errorMessage = string.Empty;

	private bool _isPathEditError;

	private bool _fileListFocused;
	private bool _isSearchInputFocused;

	private bool _isEditingPath;

	private string _editablePathText = string.Empty;

	private int _pathSubmitGeneration;

	private int _pathSubmitNavigationGeneration;

	private int _completionGeneration;

	private string _completionDisplayBase = string.Empty;

	private List<string> _completionMatches = [];

	private int _completionIndex = -1;

	private string? _completionLastAppliedText;

	private bool _applyingCompletion;

	/// <summary>What the filter matched in each visible row; null while no filter is set.</summary>
	private Dictionary<FileViewModel, IReadOnlyList<int>>? _matchIndices;

	private PaneTabViewModel _activeTab;

	public const int MaxClosedTabs = 20;

	private readonly List<ClosedTabSnapshot> _closedTabs = [];

	private IReadOnlyList<FileColumnDefinition> _directoryColumns = FileColumns.DefaultColumns;

	private IReadOnlyList<FileColumnDefinition> _columns = FileColumns.DefaultColumns;

	/// <summary>
	/// Filter text to restore when a tab switch's asynchronous <see cref="TryNavigateTo"/> finishes
	/// in <see cref="SetListing"/>; null on normal folder navigation (which always clears the filter).
	/// </summary>
	private string? _pendingFilterOnLoad;

	private int? _silentAutoRefreshFilterVersion;

	private void SetPendingFilterOnLoad(string? filter, int? silentRefreshFilterVersion = null)
	{
		_pendingFilterOnLoad = filter;
		_silentAutoRefreshFilterVersion = silentRefreshFilterVersion;
	}

	private void ClearPendingFilterOnLoad()
	{
		_pendingFilterOnLoad = null;
		_silentAutoRefreshFilterVersion = null;
	}

	/// <summary>Monotonically incremented on each navigation to drop stale async directory reads.</summary>
	private int _navigationGeneration;

	private PendingNavigationRequest? _activeNavigationRequest;

	private int? _initializingGeneration;

	internal sealed record PendingNavigationRequest(
		int Generation,
		string TargetPath,
		bool FallbackToDefaultOnFailure,
		bool RecordHistory,
		int? HistoryIndexToCommit,
		string? SelectFullPath,
		string? SelectName,
		PendingViewStateRestore? ViewStateRestore);

	/// <summary>Server-resolved parent of <see cref="CurrentPath"/>, or <c>null</c> at the root.</summary>
	private string? _parentPath;

	/// <summary>Remembers whether the user last used Below or Overlay captions when toggling Grid mode.</summary>
	private PaneViewMode _preferredThumbnailMode = PaneViewMode.Thumbnails;

	private PaneListingMode _listingMode = PaneListingMode.Directory;

	private readonly ConditionalWeakTable<PaneTabViewModel, string> _tabOriginPaths = new();

	private readonly ConditionalWeakTable<PaneTabViewModel, PreSearchViewModeBox> _preSearchViewModes = new();

	private sealed class PreSearchViewModeBox(PaneViewMode mode)
	{
		public PaneViewMode Mode { get; } = mode;
	}

	private readonly ConditionalWeakTable<PaneTabViewModel, TabSortSpec> _preSearchSorts = new();

	private readonly HashSet<string> _collapsedSearchResultPaths = new(StringComparer.OrdinalIgnoreCase);

	private readonly List<string> _prunedSearchRoots = [];

	private readonly ConditionalWeakTable<PaneTabViewModel, SearchCachedBox> _tabSearchIsCached = new();

	private sealed class SearchCachedBox(bool isCached)
	{
		public bool IsCached { get; } = isCached;
	}

	private ThumbnailLoadProgress _thumbnailProgress;

	private int _thumbnailNotifyScheduled;

	private HashSet<string>? _cutPathsCache;

	private IPaneSelectionController? _selectionController;

	public PaneViewModel(
		IFileProvider fileProvider,
		IDialogService dialogService,
		MainViewModel main,
		TimeProvider? timeProvider = null,
		TimeSpan? loadingIndicatorDelay = null,
		SettingsService? settingsService = null,
		SearchHistoryStore? searchHistoryStore = null,
		string? serverKey = null)
	{
		if (loadingIndicatorDelay is { } delay && delay < TimeSpan.Zero)
		{
			throw new ArgumentOutOfRangeException(nameof(loadingIndicatorDelay), "Loading indicator delay cannot be negative.");
		}

		_fileProvider = fileProvider;
		_dialogService = dialogService;
		_main = main;
		_timeProvider = timeProvider ?? TimeProvider.System;
		_settingsService = settingsService;
		_searchHistoryStore = searchHistoryStore;
		_serverKey = string.IsNullOrWhiteSpace(serverKey) ? ServerScopeKey.Local : serverKey;
		RefreshRecentSearchQueries();
		_loadingIndicatorDelay = loadingIndicatorDelay ?? DefaultLoadingIndicatorDelay;
		_activateEntryCommand = new ActionCommand<FileViewModel>(ActivateEntry);
		RebuildCutPathsCache();
		CurrentPath = "";
		IsLoading = true;
		ThumbnailLoader = new ThumbnailGridLoader(
			() => _main.Thumbnails,
			_main.ThumbnailL1Cache,
			() => _main.CanOpenFilesLocally,
			NotifyThumbnailsUpdated);
		CancelNavigationCommand = new ActionCommand<object>(_ => CancelNavigation());
		CancelTransferCommand = new ActionCommand<object>(_ => CancelTransfer());
		ClearFilterCommand = new ActionCommand<object>(_ => ClearFilter());
		OpenNewTabCommand = new ActionCommand<object>(_ => OpenNewTab());
		GoBackCommand = new ActionCommand<object>(_ => GoBack());
		GoForwardCommand = new ActionCommand<object>(_ => GoForward());
		RefreshCommand = new ActionCommand<object>(_ => Refresh());
		OpenHistoryCommand = new ActionCommand<object>(_ => RequestOpenHistory());
		ToggleBookmarkCommand = new ActionCommand<object>(_ => ToggleBookmark());
		OpenBookmarksCommand = new ActionCommand<object>(_ => OpenBookmarks());
		OpenDrivePickerCommand = new ActionCommand<object>(_ => _ = _main.OpenDrivePickerForPane(this));
		SetDetailsViewCommand = new ActionCommand<object>(_ => SetViewMode(PaneViewMode.Details));
		SetThumbnailsViewCommand = new ActionCommand<object>(_ => SetViewMode(PaneViewMode.Thumbnails));
		SetThumbnailsOverlayViewCommand = new ActionCommand<object>(_ => SetViewMode(PaneViewMode.ThumbnailsOverlay));
		ToggleGridModeCommand = new ActionCommand<object>(_ => SetViewMode(IsThumbnailView ? ViewMode : _preferredThumbnailMode));
		ToggleThumbnailOverlayCommand = new ActionCommand<object>(_ => ToggleThumbnailOverlay());
		SetThumbnailSize64Command = new ActionCommand<object>(_ => SetThumbnailSize(64));
		SetThumbnailSize128Command = new ActionCommand<object>(_ => SetThumbnailSize(128));
		SetThumbnailSize256Command = new ActionCommand<object>(_ => SetThumbnailSize(256));
		SetThumbnailSize512Command = new ActionCommand<object>(_ => SetThumbnailSize(512));
		SortByNameCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.Name));
		SortByExtensionCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.Extension));
		SortBySizeCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.Size));
		SortByModifiedCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.Modified));
		SortByTypeCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.Type));
		SortByLocationCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.Location));
		SortByHitsCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.Hits));
		SortByFileSystemCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.FileSystem));
		SortByFreeSpaceCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.FreeSpace));
		SortByTotalSizeCommand = new ActionCommand<object>(_ => ToggleSort(FileColumnIds.TotalSize));
		ToggleSortDirectionCommand = new ActionCommand<object>(_ => ToggleCurrentSortDirection());
		DeleteCommand = new ActionCommand<object>(
			_ =>
			{
				if (!IsTextInputFocused() && !IsEditingPath && !IsComputerRoot) _ = PromptDelete(permanent: false);
			},
			_ => !IsTextInputFocused() && !IsEditingPath && !IsComputerRoot);
		PermanentDeleteCommand = new ActionCommand<object>(
			_ =>
			{
				if (!IsTextInputFocused() && !IsEditingPath && !IsComputerRoot) _ = PromptDelete(permanent: true);
			},
			_ => !IsTextInputFocused() && !IsEditingPath && !IsComputerRoot);
		ClipboardCopyCommand = new ActionCommand<object>(
			_ =>
			{
				if (!IsTextInputFocused() && !IsEditingPath && !IsComputerRoot) _ = CopyPickedToClipboardAsync(TransferKind.Copy);
			},
			_ => !IsTextInputFocused() && !IsEditingPath && !IsComputerRoot);
		ClipboardCutCommand = new ActionCommand<object>(
			_ =>
			{
				if (!IsTextInputFocused() && !IsEditingPath && !IsComputerRoot) _ = CopyPickedToClipboardAsync(TransferKind.Move);
			},
			_ => !IsTextInputFocused() && !IsEditingPath && !IsComputerRoot);
		ClipboardPasteCommand = new ActionCommand<object>(
			_ =>
			{
				if (!IsTextInputFocused() && !IsEditingPath && !IsComputerRoot && !IsInlineSearchMode)
				{
					_ = PasteFromClipboardAsync(forceMove: false);
				}
				else if (IsInlineSearchMode)
				{
					TransferStatus = "Cannot transfer or create files inside search results";
				}
			},
			_ => !IsTextInputFocused() && !IsEditingPath && !IsComputerRoot && !IsInlineSearchMode);
		ClipboardPasteMoveCommand = new ActionCommand<object>(
			_ =>
			{
				if (!IsTextInputFocused() && !IsEditingPath && !IsComputerRoot && !IsInlineSearchMode)
				{
					_ = PasteFromClipboardAsync(forceMove: true);
				}
				else if (IsInlineSearchMode)
				{
					TransferStatus = "Cannot transfer or create files inside search results";
				}
			},
			_ => !IsTextInputFocused() && !IsEditingPath && !IsComputerRoot && !IsInlineSearchMode);
		CopyPathsCommand = new ActionCommand<object>(
			_ =>
			{
				if (!IsTextInputFocused() && !IsEditingPath) _ = CopyPickedPathsAsync();
			},
			_ => !IsTextInputFocused() && !IsEditingPath);
		SelectAllCommand = CreatePaneInputGuardedCommand(SelectAll);
		DeselectAllCommand = CreatePaneInputGuardedCommand(DeselectAll);
		InvertSelectionCommand = CreatePaneInputGuardedCommand(InvertSelection);
		SelectByPatternCommand = CreatePaneInputGuardedCommand(() => _ = PromptSelectByPatternAsync());
		DeselectByPatternCommand = CreatePaneInputGuardedCommand(() => _ = PromptDeselectByPatternAsync());
		SelectSameExtensionCommand = CreatePaneInputGuardedCommand(SelectSameExtension);
		ShowThumbnailUnavailableDetailsCommand = new ActionCommand<object>(_ => _ = ShowThumbnailUnavailableDetailsAsync());

		_main.Bookmarks.BookmarksChanged += (_, _) => RaiseBookmarkStateChanged();

		_activeTab = CreateTab(string.Empty);
		_activeTab.IsActive = true;
		Tabs.Add(_activeTab);
		UpdateTabClosable();
		RefreshNavigationState();
	}

	public ObservableCollection<PaneTabViewModel> Tabs { get; } = [];

	public PaneTabViewModel ActiveTab => _activeTab;

	public PaneSearchViewModel Search { get; } = new();

	public InlineSearchBarViewModel SearchBar { get; } = new();

	public PaneSearchContext SearchContext => Search.Context;

	private static IReadOnlyList<string> ParseSemicolonGlobs(string? raw) =>
		string.IsNullOrWhiteSpace(raw)
			? Array.Empty<string>()
			: raw.Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

	public event EventHandler<bool>? SearchBarFocusRequested;

	public event EventHandler? BookmarkSearchRequested;

	public bool IsInlineContentSearchMode
	{
		get
		{
			if (!IsInlineSearchMode || SearchContext.ActiveSpec is not { } spec)
			{
				return false;
			}

			if (spec.IsContentMode)
			{
				return true;
			}

			var analyzed = PaneSearchViewModel.AnalyzeSpec(spec);
			return analyzed.UseContentSearch;
		}
	}

	public bool IsSearchEmptyQuery =>
		IsInlineSearchMode && string.IsNullOrWhiteSpace(SearchContext.ActiveSpec?.RawQuery);

	public void RefreshRecentSearchQueries()
	{
		if (_searchHistoryStore is null)
		{
			return;
		}

		SearchBar.LoadRecentQueries(_searchHistoryStore.GetRecent(_serverKey, SearchHistoryStore.KindInlineSearch));
	}

	public void NotifyInlineSearchInputFocused()
	{
		var previousEffective = HasFocus;
		_isSearchInputFocused = true;
		if (HasFocus != previousEffective)
		{
			this.RaisePropertyChanged(nameof(HasFocus));
			this.RaisePropertyChanged(nameof(Background));
		}

		_main.NotifyPaneFocused(this);
	}

	public void NotifyInlineSearchInputLostFocus()
	{
		var previousEffective = HasFocus;
		_isSearchInputFocused = false;
		if (HasFocus != previousEffective)
		{
			this.RaisePropertyChanged(nameof(HasFocus));
			this.RaisePropertyChanged(nameof(Background));
		}
	}

	public bool HasNoMatchesWithDefaultExclusions
	{
		get
		{
			if (!IsInlineSearchMode
				|| SearchContext.IsSearching
				|| _hasPendingInlineSearchDebounce
				|| SearchContext.Stats is null
				|| IsSearchEmptyQuery
				|| SearchContext.HasValidationErrors)
			{
				return false;
			}

			if (SearchContext.ActiveSpec is not { } spec)
			{
				return false;
			}

			var analyzed = PaneSearchViewModel.AnalyzeSpec(spec);
			if (analyzed.Parsed.HasContentFacet && string.IsNullOrEmpty(analyzed.EffectiveContentPattern))
			{
				return false;
			}

			var hasResultRows = _allEntries.Any(e => e is SearchResultFileViewModel);
			if (hasResultRows)
			{
				return false;
			}

			return analyzed.Parsed.RespectIgnoreFiles || !analyzed.Parsed.IncludeHidden;
		}
	}

	public string SearchNoMatchesHintText
	{
		get
		{
			if (SearchContext.ActiveSpec is not { } spec)
			{
				return "No matches";
			}

			var parsed = SearchQueryParser.Parse(spec.RawQuery);
			if (parsed.RespectIgnoreFiles && !parsed.IncludeHidden)
			{
				return "No matches (hidden & .gitignore files excluded)";
			}

			if (parsed.RespectIgnoreFiles)
			{
				return "No matches (.gitignore files excluded)";
			}

			if (!parsed.IncludeHidden)
			{
				return "No matches (hidden files excluded)";
			}

			return "No matches";
		}
	}

	private void RaiseInlineSearchUiProperties()
	{
		this.RaisePropertyChanged(nameof(IsInlineContentSearchMode));
		this.RaisePropertyChanged(nameof(IsSearchEmptyQuery));
		this.RaisePropertyChanged(nameof(HasNoMatchesWithDefaultExclusions));
		this.RaisePropertyChanged(nameof(SearchNoMatchesHintText));
	}

	private CancellationTokenSource? _inlineSearchDebounceCts;

	public void OpenOrFocusInlineSearch(bool seedContentPrefix)
	{
		var root = IsInlineSearchMode
			? (SearchContext.ActiveSpec?.RootPath ?? GetTabOriginPath(_activeTab))
			: CurrentPath;
		if (string.IsNullOrWhiteSpace(root))
		{
			root = CurrentPath;
		}

		if (IsInlineSearchMode && SearchContext.ActiveSpec is { } existing)
		{
			if (seedContentPrefix && !SearchQueryParser.Parse(existing.RawQuery).HasContentFacet)
			{
				CancelPendingInlineSearchDebounce();
				var nextQuery = string.IsNullOrWhiteSpace(existing.RawQuery)
					? "content:"
					: existing.RawQuery.TrimEnd() + " content:";
				var updated = existing with { RawQuery = nextQuery, IsContentMode = true };
				SearchContext.ActiveSpec = updated;
				_activeTab.SavedSearchSpec = updated;
				RaiseInlineSearchUiProperties();
				SearchBarFocusRequested?.Invoke(this, false);
				return;
			}

			SearchBarFocusRequested?.Invoke(this, true);
			return;
		}

		var initialQuery = seedContentPrefix ? "content:" : string.Empty;
		var spec = new PaneSearchSpec(root, initialQuery, IsContentMode: seedContentPrefix, IsGrouped: true);
		EnterInlineSearchEmptyState(spec);
		SearchBarFocusRequested?.Invoke(this, false);
	}

	private void CancelPendingInlineSearchDebounce()
	{
		var prior = Interlocked.Exchange(ref _inlineSearchDebounceCts, null);
		_hasPendingInlineSearchDebounce = false;
		if (prior is not null)
		{
			try { prior.Cancel(); } catch (ObjectDisposedException) { }
			prior.Dispose();
		}
	}

	private void EnterInlineSearchEmptyState(PaneSearchSpec spec)
	{
		CancelEditPath();
		CancelPendingInlineSearchDebounce();
		CancelPendingNavigationCore();
		NotifyInlineSearchInputLostFocus();
		var targetTab = _activeTab;
		if (!IsInlineSearchMode && !string.IsNullOrWhiteSpace(CurrentPath))
		{
			CaptureCurrentViewState();
			CapturePreSearchState(targetTab, CurrentPath);
		}

		ListingMode = PaneListingMode.InlineSearch;
		SearchContext.ActiveSpec = spec;
		SearchContext.IsGrouped = spec.IsGrouped;
		SearchContext.IsSearching = false;
		SearchContext.IsCachedSnapshot = false;
		SearchContext.ValidationErrors = Array.Empty<SearchValidationError>();
		SearchContext.Stats = null;
		SearchContext.StatusSummaryText = string.Empty;
		targetTab.SavedSearchSpec = spec;
		_allEntries = [];
		ApplyFilter();
		EmptyMessage = string.Empty;
		RaiseInlineSearchUiProperties();
		RefreshNavigationState();
		NotifyTabsStateChanged();
	}

	public void UpdateInlineSearchQueryText(string queryText, bool executeImmediately = false)
	{
		var safeQuery = queryText ?? string.Empty;
		var root = SearchContext.ActiveSpec?.RootPath ?? GetTabOriginPath(_activeTab);
		if (string.IsNullOrWhiteSpace(root))
		{
			root = CurrentPath;
		}

		var parsed = SearchQueryParser.Parse(safeQuery);
		var isContent = parsed.HasContentFacet || (SearchContext.ActiveSpec?.IsContentMode == true && parsed.HasContentQuery);
		var spec = new PaneSearchSpec(root, safeQuery, IsContentMode: isContent, IsGrouped: SearchContext.IsGrouped);
		SearchContext.ActiveSpec = spec;
		SearchContext.ValidationErrors = parsed.Errors;
		_activeTab.SavedSearchSpec = spec;
		RaiseInlineSearchUiProperties();

		CancelPendingInlineSearchDebounce();

		if (string.IsNullOrWhiteSpace(safeQuery))
		{
			_hasPendingInlineSearchDebounce = false;
			Search.CancelAndInvalidateSearch();
			SearchContext.Stats = null;
			_allEntries = [];
			ApplyFilter();
			SearchContext.StatusSummaryText = string.Empty;
			RaiseInlineSearchUiProperties();
			return;
		}

		if (!parsed.IsValid)
		{
			_hasPendingInlineSearchDebounce = false;
			Search.CancelAndInvalidateSearch();
			RaiseInlineSearchUiProperties();
			return;
		}

		if (executeImmediately)
		{
			_hasPendingInlineSearchDebounce = false;
			_ = StartInlineSearchAsync(spec, recordHistory: true);
			return;
		}

		var cts = new CancellationTokenSource();
		var token = cts.Token;
		_inlineSearchDebounceCts = cts;
		_hasPendingInlineSearchDebounce = true;
		RaiseInlineSearchUiProperties();
		_ = Task.Run(async () =>
		{
			try
			{
				await Task.Delay(SearchBenchmarkConstants.RemoteOrInternalDebounceMs, token).ConfigureAwait(false);
				if (token.IsCancellationRequested)
				{
					return;
				}

				await RunOnUiThreadAsync(() =>
				{
					if (token.IsCancellationRequested
						|| !IsInlineSearchMode
						|| !ReferenceEquals(Volatile.Read(ref _inlineSearchDebounceCts), cts))
					{
						return;
					}

					_hasPendingInlineSearchDebounce = false;
					_ = StartInlineSearchAsync(spec, recordHistory: true);
				}).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
			{
			}
			catch (Exception ex)
			{
				Logger.Error($"Debounced inline search failed: {ex.Message}");
				_hasPendingInlineSearchDebounce = false;
			}
		});
	}

	public void SetInlineSearchGrouped(bool grouped)
	{
		if (SearchContext.IsGrouped != grouped)
		{
			ToggleSearchGroupMode();
		}
	}

	public Task ExitInlineSearchAsync()
	{
		ExitInlineSearch();
		return Task.CompletedTask;
	}

	public void RequestBookmarkCurrentSearch() => BookmarkSearchRequested?.Invoke(this, EventArgs.Empty);

	public PaneListingMode ListingMode
	{
		get => _listingMode;
		private set
		{
			if (_listingMode == value)
			{
				return;
			}

			_listingMode = value;
			this.RaisePropertyChanged(nameof(ListingMode));
			this.RaisePropertyChanged(nameof(IsInlineSearchMode));
			this.RaisePropertyChanged(nameof(CanSwitchToGridView));
			this.RaisePropertyChanged(nameof(GridViewButtonToolTip));
			this.RaisePropertyChanged(nameof(PathDisplayToolTip));
			RaiseBookmarkStateChanged();
			UpdateDirectoryWatcher();
		}
	}

	public bool IsInlineSearchMode => _listingMode == PaneListingMode.InlineSearch;

	public bool CanSwitchToGridView => !IsInlineSearchMode;

	public string GridViewButtonToolTip => IsInlineSearchMode
		? "Search results are shown in Details view"
		: "Thumbnail grid view (Ctrl+2 / Ctrl+3)";

	public string PathDisplayToolTip => IsComputerRoot
		? FileSystemPath.ComputerRootDisplayName
		: CurrentPath;

	public int ActiveTabIndex => Tabs.IndexOf(_activeTab);

	public bool CanCloseActiveTab => Tabs.Count > 1 && !_activeTab.IsPinned;

	public bool CanReopenClosedTab => _closedTabs.Count > 0;

	public int ClosedTabCount => _closedTabs.Count;

	public int PinnedTabCount => CountPinnedTabs();

	public bool CanMoveActiveTabLeft
	{
		get
		{
			var idx = ActiveTabIndex;
			return idx > 0 && Tabs[idx].IsPinned == Tabs[idx - 1].IsPinned;
		}
	}

	public bool CanMoveActiveTabRight
	{
		get
		{
			var idx = ActiveTabIndex;
			return idx >= 0 && idx < Tabs.Count - 1 && Tabs[idx].IsPinned == Tabs[idx + 1].IsPinned;
		}
	}

	/// <summary>Columns displayed by this pane's file list and column header bar.</summary>
	public IReadOnlyList<FileColumnDefinition> Columns => _columns;

	/// <summary>Sort specification for the currently active tab.</summary>
	public TabSortSpec ActiveSort => _activeTab.Sort;

	public string SortColumnId => _activeTab.Sort.ColumnId;

	public SortDirection SortDirection => _activeTab.Sort.Direction;

	/// <summary>Per-pane thumbnail loader wired to the shared pipeline and L1 bitmap cache.</summary>
	public ThumbnailGridLoader ThumbnailLoader { get; }

	/// <summary>Raised on the UI thread when decoded thumbnails or cache clears require repainting.</summary>
	public event EventHandler? ThumbnailsUpdated;

	/// <summary>Raised when in-app cut/copy clipboard state changes and cut-item dimming must repaint.</summary>
	public event EventHandler? ClipboardStateChanged;

	internal void NotifyClipboardStateChanged()
	{
		RebuildCutPathsCache();
		ClipboardStateChanged?.Invoke(this, EventArgs.Empty);
	}

	public PaneViewMode ViewMode => _activeTab.ViewMode;

	public int ThumbnailSize => _activeTab.ThumbnailSize;

	public bool IsDetailsView => ViewMode == PaneViewMode.Details;

	public bool IsThumbnailView => ViewMode.IsThumbnailMode();

	public bool IsThumbnailBelow => ViewMode == PaneViewMode.Thumbnails;

	public bool IsThumbnailOverlay => ViewMode == PaneViewMode.ThumbnailsOverlay;

	public bool IsSize64 => ThumbnailSize == 64;

	public bool IsSize128 => ThumbnailSize == 128;

	public bool IsSize256 => ThumbnailSize == 256;

	public bool IsSize512 => ThumbnailSize == 512;

	public string ActiveSortLabel => ActiveSort.IsSorted
		? (ActiveSort.ColumnId switch
		{
			FileColumnIds.Name => "Name",
			FileColumnIds.Location => "Location",
			FileColumnIds.Hits => "Hits",
			FileColumnIds.Extension => "Ext",
			FileColumnIds.Size => "Size",
			FileColumnIds.Modified => "Modified",
			FileColumnIds.Type => "Type",
			FileColumnIds.FileSystem => "File system",
			FileColumnIds.FreeSpace => "Free space",
			FileColumnIds.TotalSize => "Total size",
			_ => ActiveSort.ColumnId,
		})
		: "Default";

	public string ActiveSortDirectionGlyph => !ActiveSort.IsSorted
		? string.Empty
		: (ActiveSort.Direction == SortDirection.Ascending ? "\uf062" : "\uf063");

	public bool HasActiveSortDirection => ActiveSort.IsSorted;

	public bool IsThumbnailUnavailable => _thumbnailProgress.UnavailableReason is not null;

	public bool IsThumbnailLoading => !IsThumbnailUnavailable && _thumbnailProgress.IsLoading;

	public double ThumbnailProgressValue => _thumbnailProgress.TotalCount > 0
		? Math.Clamp(100.0 * _thumbnailProgress.CompletedCount / _thumbnailProgress.TotalCount, 0.0, 100.0)
		: 0.0;

	public string ThumbnailProgressText => _thumbnailProgress.TotalCount > 0
		? $"{_thumbnailProgress.CompletedCount}/{_thumbnailProgress.TotalCount}"
		: string.Empty;

	public string ThumbnailStatusText => IsThumbnailUnavailable ? "Thumbnails unavailable" : string.Empty;

	public string ThumbnailStatusToolTip
	{
		get
		{
			if (IsThumbnailUnavailable)
			{
				return _thumbnailProgress.UnavailableReason ?? string.Empty;
			}

			if (!IsThumbnailLoading)
			{
				return string.Empty;
			}

			var sb = new System.Text.StringBuilder();
			sb.Append($"Loading thumbnails ({_thumbnailProgress.CompletedCount} of {_thumbnailProgress.TotalCount} done, {_thumbnailProgress.InFlightCount} active)");
			if (!string.IsNullOrEmpty(_thumbnailProgress.ActiveFileName))
			{
				sb.Append($"\nCurrent: {_thumbnailProgress.ActiveFileName}");
			}
			if (_thumbnailProgress.ActiveFileNames.Count > 1)
			{
				var queued = string.Join(", ", _thumbnailProgress.ActiveFileNames.Take(4));
				if (_thumbnailProgress.ActiveFileNames.Count > 4)
				{
					queued += ", …";
				}
				sb.Append($"\nQueue: {queued}");
			}
			if (_thumbnailProgress.FailedCount > 0)
			{
				sb.Append($"\nSkipped/failed: {_thumbnailProgress.FailedCount}");
			}
			sb.Append(_thumbnailProgress.IsLocal ? "\nSource: Local worker" : "\nSource: Remote server");
			return sb.ToString();
		}
	}

	public bool HasThumbnailStatus => IsThumbnailUnavailable || IsThumbnailLoading;

	public ICommand SetDetailsViewCommand { get; }
	public ICommand SetThumbnailsViewCommand { get; }
	public ICommand SetThumbnailsOverlayViewCommand { get; }
	public ICommand ToggleGridModeCommand { get; }
	public ICommand ToggleThumbnailOverlayCommand { get; }
	public ICommand SetThumbnailSize64Command { get; }
	public ICommand SetThumbnailSize128Command { get; }
	public ICommand SetThumbnailSize256Command { get; }
	public ICommand SetThumbnailSize512Command { get; }
	public ICommand SortByNameCommand { get; }
	public ICommand SortByExtensionCommand { get; }
	public ICommand SortBySizeCommand { get; }
	public ICommand SortByModifiedCommand { get; }
	public ICommand SortByTypeCommand { get; }
	public ICommand SortByLocationCommand { get; }
	public ICommand SortByHitsCommand { get; }
	public ICommand SortByFileSystemCommand { get; }
	public ICommand SortByFreeSpaceCommand { get; }
	public ICommand SortByTotalSizeCommand { get; }
	public ICommand ToggleSortDirectionCommand { get; }

	public ICommand OpenNewTabCommand { get; }

	public ICommand GoBackCommand { get; }

	public ICommand GoForwardCommand { get; }

	public ICommand RefreshCommand { get; }

	public ICommand OpenHistoryCommand { get; }

	public ICommand ToggleBookmarkCommand { get; }

	public ICommand OpenBookmarksCommand { get; }

	public ICommand OpenDrivePickerCommand { get; }

	public ICommand DeleteCommand { get; }

	public ICommand PermanentDeleteCommand { get; }

	public ICommand ClipboardCopyCommand { get; }

	public ICommand ClipboardCutCommand { get; }

	public ICommand ClipboardPasteCommand { get; }

	public ICommand ClipboardPasteMoveCommand { get; }

	public ICommand CopyPathsCommand { get; }

	public ICommand SelectAllCommand { get; }

	public ICommand DeselectAllCommand { get; }

	public ICommand InvertSelectionCommand { get; }

	public ICommand SelectByPatternCommand { get; }

	public ICommand DeselectByPatternCommand { get; }

	public ICommand SelectSameExtensionCommand { get; }

	public ICommand ShowThumbnailUnavailableDetailsCommand { get; }

	public async Task ShowThumbnailUnavailableDetailsAsync()
	{
		var reason = _thumbnailProgress.UnavailableReason;
		if (string.IsNullOrWhiteSpace(reason))
		{
			return;
		}

		await _main.ShowFailureAsync(
			"Thumbnails unavailable",
			"Thumbnails could not be generated on this server. Expand Details below or click Copy all for remediation steps.",
			detail: reason,
			errorClass: ErrorClass.Unknown,
			canRetry: false);
		RequestFocus();
	}

	public KeyGesture ClipboardCopyGesture => CommandGestures.ClipboardCopyGesture;

	public KeyGesture ClipboardCutGesture => CommandGestures.ClipboardCutGesture;

	public KeyGesture ClipboardPasteGesture => CommandGestures.ClipboardPasteGesture;

	public KeyGesture ClipboardPasteMoveGesture => CommandGestures.ClipboardPasteMoveGesture;

	public KeyGesture CopyPathsGesture => CommandGestures.CopyPathsGesture;

	public KeyGesture SelectAllGesture => CommandGestures.SelectAllGesture;

	public KeyGesture DeselectAllGesture => CommandGestures.DeselectAllGesture;

	public KeyGesture InvertSelectionGesture => CommandGestures.InvertSelectionGesture;

	public KeyGesture SelectByPatternGesture => CommandGestures.SelectByPatternGesture;

	public KeyGesture DeselectByPatternGesture => CommandGestures.DeselectByPatternGesture;

	public KeyGesture SelectSameExtensionGesture => CommandGestures.SelectSameExtensionGesture;

	private IReadOnlyList<DriveVolume>? _knownDrives;

	public string CurrentDriveLabel => ComputeDriveLabel(CurrentPath, _knownDrives);

	public string DriveButtonText => $"{CurrentDriveLabel} ▾";

	internal void UpdateKnownDrives(IReadOnlyList<DriveVolume> drives)
	{
		_knownDrives = drives;
		this.RaisePropertyChanged(nameof(CurrentDriveLabel));
		this.RaisePropertyChanged(nameof(DriveButtonText));
	}

	public static string ComputeDriveLabel(string? currentPath, IReadOnlyList<DriveVolume>? knownDrives = null)
	{
		if (string.IsNullOrWhiteSpace(currentPath))
		{
			return "/";
		}

		if (FileSystemPath.IsComputerRoot(currentPath))
		{
			return FileSystemPath.ComputerRootDisplayName;
		}

		if (knownDrives is { Count: > 0 })
		{
			var matchedIndex = DrivePickerViewModel.FindCurrentDriveIndex(currentPath, knownDrives);
			if (matchedIndex >= 0)
			{
				var root = knownDrives[matchedIndex].RootPath;
				if (root.Length >= 2 && root[1] == ':' && char.IsAsciiLetter(root[0]))
				{
					return $"{char.ToUpperInvariant(root[0])}:\\";
				}

				if (root == "/")
				{
					return "/";
				}

				if (root.StartsWith("/Volumes/", StringComparison.Ordinal) && root.Length > "/Volumes/".Length)
				{
					return root["/Volumes/".Length..].TrimEnd('/');
				}

				if (root.Length <= 16)
				{
					return root;
				}

				var tail = Path.GetFileName(root.TrimEnd('/'));
				return string.IsNullOrWhiteSpace(tail) ? root : tail;
			}
		}

		if (currentPath.Length >= 2 && currentPath[1] == ':' && char.IsAsciiLetter(currentPath[0]))
		{
			return $"{char.ToUpperInvariant(currentPath[0])}:\\";
		}

		return "/";
	}

	public ObservableCollection<NavigationHistoryItem> HistoryItems { get; } = [];

	public bool CanGoBack => _activeTab.CanGoBack;

	public bool CanGoForward => _activeTab.CanGoForward;

	public bool HasHistory => _activeTab.HistoryCount > 0;

	public string BackToolTip => _activeTab.TryStepBackEntry(out _, out var backEntry)
		? $"Back to {backEntry.Title} ({CommandGestures.NavigateBack})"
		: $"Back ({CommandGestures.NavigateBack})";

	public string ForwardToolTip => _activeTab.TryStepForwardEntry(out _, out var forwardEntry)
		? $"Forward to {forwardEntry.Title} ({CommandGestures.NavigateForward})"
		: $"Forward ({CommandGestures.NavigateForward})";

	public bool IsCurrentPathBookmarked => IsInlineSearchMode
		? SearchContext.ActiveSpec is { } spec && _main.Bookmarks.IsSearchBookmarked(spec)
		: !string.IsNullOrWhiteSpace(CurrentPath) && _main.Bookmarks.IsBookmarked(CurrentPath);

	public string BookmarkStarGlyph => IsCurrentPathBookmarked ? "★" : "☆";

	public string BookmarkStarToolTip => IsInlineSearchMode
		? (IsCurrentPathBookmarked
			? $"Remove saved search bookmark ({CommandGestures.ToggleBookmark})"
			: $"Bookmark this search ({CommandGestures.ToggleBookmark})")
		: (IsCurrentPathBookmarked
			? $"Remove bookmark ({CommandGestures.ToggleBookmark})"
			: $"Bookmark this folder ({CommandGestures.ToggleBookmark})");

	public void ToggleBookmark()
	{
		if (IsInlineSearchMode)
		{
			if (SearchContext.ActiveSpec is { } spec && !string.IsNullOrWhiteSpace(spec.RootPath))
			{
				_main.Bookmarks.ToggleSavedSearchBookmark(spec);
			}

			RequestFocus();
			return;
		}

		if (string.IsNullOrWhiteSpace(CurrentPath))
		{
			RequestFocus();
			return;
		}

		_main.Bookmarks.ToggleBookmark(CurrentPath);
		RequestFocus();
	}

	public void OpenBookmarks()
	{
		CancelEditPath();
		_main.Bookmarks.Open(this);
	}

	private void RaiseBookmarkStateChanged()
	{
		this.RaisePropertyChanged(nameof(IsCurrentPathBookmarked));
		this.RaisePropertyChanged(nameof(BookmarkStarGlyph));
		this.RaisePropertyChanged(nameof(BookmarkStarToolTip));
	}

	/// <summary>Raised when tabs are opened, closed, switched, reordered, or navigated.</summary>
	public event EventHandler? TabsStateChanged;

	/// <summary>Raised when a tab interaction should return keyboard focus to this pane's file list.</summary>
	public event EventHandler? FocusRequested;

	/// <summary>Raised when navigation history dropdown should open for this pane.</summary>
	public event EventHandler? HistoryPopupRequested;

	/// <summary>Raised when an operation wants the file list to place its cursor on a specific row.</summary>
	public event EventHandler<FileViewModel>? CursorSelectionRequested;

	/// <summary>Raised when the pane wants the editable path box focused with all text selected.</summary>
	public event EventHandler? PathEditRequested;

	/// <summary>Raised after Tab autocomplete inserts text so the path box moves the caret to the end.</summary>
	public event EventHandler? PathCompletionApplied;

	internal void RequestFocus() => FocusRequested?.Invoke(this, EventArgs.Empty);

	public bool IsEditingPath
	{
		get => _isEditingPath;
		private set
		{
			if (_isEditingPath == value)
			{
				return;
			}

			var hadFocus = HasFocus;
			_isEditingPath = value;
			this.RaisePropertyChanged(nameof(IsEditingPath));
			this.RaisePropertyChanged(nameof(ShowStandaloneDriveButton));
			if (HasFocus != hadFocus)
			{
				this.RaisePropertyChanged(nameof(HasFocus));
				this.RaisePropertyChanged(nameof(Background));
			}

			if (!value)
			{
				ScheduleFlushPendingAutoRefresh();
			}
		}
	}

	public string EditablePathText
	{
		get => _editablePathText;
		set
		{
			if (_editablePathText == value)
			{
				return;
			}

			_editablePathText = value;
			this.RaisePropertyChanged(nameof(EditablePathText));
			if (!_applyingCompletion)
			{
				InvalidatePendingPathSubmission();
				CancelPathCompletion();
				ResetPathCompletionSession();
				if (_isPathEditError)
				{
					ClearError();
				}
			}
		}
	}

	public void BeginEditPath()
	{
		_main.NotifyPaneFocused(this);
		if (!IsEditingPath)
		{
			CancelPathCompletion();
			SetEditablePathTextWithoutReset(CurrentPath);
			ResetPathCompletionSession();
			IsEditingPath = true;
		}

		PathEditRequested?.Invoke(this, EventArgs.Empty);
	}

	public void CancelEditPath(bool focusFileList = false)
	{
		InvalidatePendingPathSubmission();
		CancelPathCompletion();
		ResetPathCompletionSession();

		if (IsEditingPath)
		{
			IsEditingPath = false;
			SetEditablePathTextWithoutReset(CurrentPath);
		}

		if (_isPathEditError)
		{
			ClearError();
		}

		if (focusFileList)
		{
			RequestFocus();
		}
	}

	private void SetEditablePathTextWithoutReset(string value)
	{
		_applyingCompletion = true;
		try
		{
			EditablePathText = value;
		}
		finally
		{
			_applyingCompletion = false;
		}
	}

	private void InvalidatePendingPathSubmission()
	{
		Interlocked.Increment(ref _pathSubmitGeneration);
		var navGen = Interlocked.Exchange(ref _pathSubmitNavigationGeneration, 0);
		if (navGen != 0 && navGen == Volatile.Read(ref _navigationGeneration))
		{
			CancelActiveNavigationForEmptyPath();
		}
	}

	private (int Generation, CancellationToken Token) BeginPathCompletionOperation()
	{
		CancellationTokenSource? priorCompletionCts;
		CancellationTokenSource nextCompletionCts;
		int generation;

		lock (_navigationSync)
		{
			generation = Interlocked.Increment(ref _completionGeneration);
			priorCompletionCts = _completionCts;
			nextCompletionCts = new CancellationTokenSource();
			_completionCts = nextCompletionCts;
		}

		CancelAndDisposeCts(priorCompletionCts);
		return (generation, nextCompletionCts.Token);
	}

	private void CancelPathCompletion()
	{
		CancellationTokenSource? priorCompletionCts;

		lock (_navigationSync)
		{
			Interlocked.Increment(ref _completionGeneration);
			priorCompletionCts = _completionCts;
			_completionCts = null;
		}

		CancelAndDisposeCts(priorCompletionCts);
	}

	private bool IsSubmitCurrent(int navigationGeneration, int submitGeneration, CancellationToken ct) =>
		!ct.IsCancellationRequested &&
		navigationGeneration == Volatile.Read(ref _navigationGeneration) &&
		submitGeneration == Volatile.Read(ref _pathSubmitGeneration) &&
		IsEditingPath;

	private void ClearLoadingIfCurrentGeneration(int generation)
	{
		if (generation == Volatile.Read(ref _navigationGeneration))
		{
			IsDelayedLoadingVisible = false;
			IsLoading = false;
		}
	}

	private Task ClearSubmitLoadingIfCurrentAsync(int generation) =>
		RunOnUiThreadAsync(() => ClearLoadingIfCurrentGeneration(generation));

	private void ClearLoadingAndPendingFilterIfCurrentGeneration(int generation)
	{
		if (generation == Volatile.Read(ref _navigationGeneration))
		{
			ClearPendingFilterOnLoad();
			IsDelayedLoadingVisible = false;
			IsLoading = false;
		}
	}

	private Task ClearSilentAutoRefreshFailureIfCurrentAsync(int generation) =>
		RunOnUiThreadAsync(() => ClearLoadingAndPendingFilterIfCurrentGeneration(generation));

	private Task ShowSubmitErrorAsync(int navigationGeneration, int submitGeneration, CancellationToken ct, string message) =>
		RunOnUiThreadAsync(() =>
		{
			if (!IsSubmitCurrent(navigationGeneration, submitGeneration, ct))
			{
				ClearLoadingIfCurrentGeneration(navigationGeneration);
				return;
			}

			_isPathEditError = true;
			ShowError(message);
		});

	public async Task<bool> SubmitEditablePathAsync()
	{
		if (!IsEditingPath)
		{
			return false;
		}

		CancelPathCompletion();
		ResetPathCompletionSession();

		var stripped = FileSystemPath.StripSurroundingQuotes(EditablePathText);
		if (string.IsNullOrEmpty(stripped))
		{
			CancelEditPath(focusFileList: true);
			return false;
		}

		var submitGeneration = Interlocked.Increment(ref _pathSubmitGeneration);
		string? targetPath = null;
		if (!FileSystemPath.UsesHomeShortcut(stripped))
		{
			targetPath = FileSystemPath.ResolveUserInputPath(stripped, CurrentPath, homeDirectory: null);
			if (string.IsNullOrEmpty(targetPath))
			{
				await RunOnUiThreadAsync(() =>
				{
					if (submitGeneration != Volatile.Read(ref _pathSubmitGeneration) || !IsEditingPath)
					{
						return;
					}

					_isPathEditError = true;
					var message = string.IsNullOrWhiteSpace(CurrentPath)
						? $"Could not resolve '{stripped}'. Enter an absolute path because no current directory is open."
						: FileSystemPath.IsComputerRoot(CurrentPath)
							? $"Could not resolve '{stripped}'. Enter a full path or '{FileSystemPath.ComputerRootDisplayName}'."
							: $"Could not resolve '{stripped}'. Enter a valid path.";
					ShowError(message);
				});
				return false;
			}
		}

		var (generation, ct) = BeginNavigationOperation();
		Volatile.Write(ref _pathSubmitNavigationGeneration, generation);
		try
		{
			await RunOnUiThreadAsync(() =>
			{
				if (IsSubmitCurrent(generation, submitGeneration, ct))
				{
					IsLoading = true;
					StartLoadingDelayTimer(generation, ct, targetPath ?? stripped);
				}
			});

			if (!IsSubmitCurrent(generation, submitGeneration, ct))
			{
				await ClearSubmitLoadingIfCurrentAsync(generation);
				return false;
			}

			if (FileSystemPath.UsesHomeShortcut(stripped))
			{
				string? homeDirectory;
				try
				{
					homeDirectory = await _fileProvider.GetHomePath(ct).WaitAsync(ct);
				}
				catch (OperationCanceledException) when (ct.IsCancellationRequested)
				{
					await ClearSubmitLoadingIfCurrentAsync(generation);
					return false;
				}
				catch (Exception ex)
				{
					if (!IsSubmitCurrent(generation, submitGeneration, ct))
					{
						await ClearSubmitLoadingIfCurrentAsync(generation);
						return false;
					}

					Logger.Error($"Exception resolving home directory for '{stripped}': {ex}");
					await ShowSubmitErrorAsync(generation, submitGeneration, ct, $"Could not resolve '~'. {FailureText.Describe(ex)}");
					return false;
				}

				if (!IsSubmitCurrent(generation, submitGeneration, ct))
				{
					await ClearSubmitLoadingIfCurrentAsync(generation);
					return false;
				}

				if (string.IsNullOrWhiteSpace(homeDirectory))
				{
					await ShowSubmitErrorAsync(generation, submitGeneration, ct, "Could not resolve '~'. Home directory is unavailable.");
					return false;
				}

				targetPath = FileSystemPath.ResolveUserInputPath(stripped, CurrentPath, homeDirectory);
				if (string.IsNullOrEmpty(targetPath))
				{
					await ShowSubmitErrorAsync(generation, submitGeneration, ct, $"Could not resolve '{stripped}'.");
					return false;
				}
			}

			try
			{
				var listing = await _fileProvider.GetDirectoryListing(targetPath!, ct).WaitAsync(ct);
				ct.ThrowIfCancellationRequested();
				if (!IsSubmitCurrent(generation, submitGeneration, ct))
				{
					await ClearSubmitLoadingIfCurrentAsync(generation);
					return false;
				}

				var applied = false;
				await RunOnUiThreadAsync(() =>
				{
					if (!IsSubmitCurrent(generation, submitGeneration, ct))
					{
						ClearLoadingIfCurrentGeneration(generation);
						return;
					}

					_isPathEditError = false;
					IsEditingPath = false;
					if (!string.IsNullOrEmpty(CurrentPath) && !PaneTabViewModel.AreSameViewStatePath(CurrentPath, listing.FullPath))
					{
						CaptureCurrentViewState(allowWhileLoading: true);
					}
					ApplyListing(listing.FullPath, listing.Entries, listing.ParentPath, recordHistory: true, historyIndexToCommit: null);
					RequestFocus();
					applied = true;
				});
				return applied;
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				await ClearSubmitLoadingIfCurrentAsync(generation);
				return false;
			}
			catch (Exception ex)
			{
				if (!IsSubmitCurrent(generation, submitGeneration, ct))
				{
					await ClearSubmitLoadingIfCurrentAsync(generation);
					return false;
				}

				var fileFallback = await TryResolveFileParentListingAsync(targetPath!, ex, ct);
				if (!IsSubmitCurrent(generation, submitGeneration, ct))
				{
					await ClearSubmitLoadingIfCurrentAsync(generation);
					return false;
				}

				if (fileFallback is not null)
				{
					var (parentListing, fileEntry) = fileFallback.Value;
					var applied = false;
					await RunOnUiThreadAsync(() =>
					{
						if (!IsSubmitCurrent(generation, submitGeneration, ct))
						{
							ClearLoadingIfCurrentGeneration(generation);
							return;
						}

						_isPathEditError = false;
						IsEditingPath = false;
						if (!string.IsNullOrEmpty(CurrentPath) && !PaneTabViewModel.AreSameViewStatePath(CurrentPath, parentListing.FullPath))
						{
							CaptureCurrentViewState(allowWhileLoading: true);
						}
						ApplyListing(
							parentListing.FullPath,
							parentListing.Entries,
							parentListing.ParentPath,
							recordHistory: true,
							historyIndexToCommit: null,
							selectFullPath: fileEntry.FullPath,
							selectName: fileEntry.Name);
						RequestFocus();
						applied = true;
					});
					return applied;
				}

				Logger.Error($"Exception navigating to editable path '{targetPath}': {ex}");
				await ShowSubmitErrorAsync(generation, submitGeneration, ct, $"Could not read '{targetPath}'. {FailureText.Describe(ex)}");
				return false;
			}
		}
		finally
		{
			StopLoadingDelayTimer(generation);
			Interlocked.CompareExchange(ref _pathSubmitNavigationGeneration, 0, generation);
		}
	}

	public async Task<bool> CompleteEditablePathAsync(bool reverse = false)
	{
		if (!IsEditingPath)
		{
			return false;
		}

		InvalidatePendingPathSubmission();

		if (_completionMatches.Count > 0 && string.Equals(EditablePathText, _completionLastAppliedText, StringComparison.Ordinal))
		{
			var count = _completionMatches.Count;
			_completionIndex = _completionIndex < 0
				? (reverse ? count - 1 : 0)
				: (_completionIndex + (reverse ? -1 : 1) + count) % count;

			ApplyCompletionText(_completionDisplayBase + _completionMatches[_completionIndex], clearSession: false);
			return true;
		}

		var (completionGeneration, completionCt) = BeginPathCompletionOperation();
		var rawInput = EditablePathText;
		string? homeDirectory = null;
		if (FileSystemPath.UsesHomeShortcut(rawInput))
		{
			try
			{
				homeDirectory = await _fileProvider.GetHomePath(completionCt).WaitAsync(completionCt);
			}
			catch (OperationCanceledException) when (completionCt.IsCancellationRequested)
			{
				return false;
			}
			catch
			{
				return false;
			}

			if (completionCt.IsCancellationRequested ||
				completionGeneration != Volatile.Read(ref _completionGeneration) ||
				!IsEditingPath)
			{
				return false;
			}
		}

		if (!FileSystemPath.TrySplitForCompletion(
			rawInput,
			CurrentPath,
			homeDirectory,
			out var parentDirectory,
			out var namePrefix,
			out var displayBase,
			out var separator,
			out var isWindows))
		{
			return false;
		}

		DirectoryListing listing;
		try
		{
			listing = await _fileProvider.GetDirectoryListing(parentDirectory, completionCt).WaitAsync(completionCt);
		}
		catch (OperationCanceledException) when (completionCt.IsCancellationRequested)
		{
			return false;
		}
		catch
		{
			return false;
		}

		if (completionCt.IsCancellationRequested ||
			completionGeneration != Volatile.Read(ref _completionGeneration) ||
			!IsEditingPath)
		{
			return false;
		}

		var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		var comparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
		var matches = listing.Entries
			.Where(e => e.Directory is not null
				&& !string.IsNullOrEmpty(e.Name)
				&& e.Name.StartsWith(namePrefix, comparison))
			.Select(e => e.Name)
			.Distinct(comparer)
			.OrderBy(n => n, comparer)
			.ToList();

		if (matches.Count == 0)
		{
			return false;
		}

		if (matches.Count == 1)
		{
			var completed = $"{displayBase}{matches[0]}{separator}";
			var applied = false;
			await RunOnUiThreadAsync(() =>
			{
				if (!completionCt.IsCancellationRequested &&
					completionGeneration == Volatile.Read(ref _completionGeneration) &&
					IsEditingPath)
				{
					ApplyCompletionText(completed, clearSession: true);
					applied = true;
				}
			});
			return applied;
		}

		var lcp = ComputeLongestCommonPrefix(matches, comparison);
		var cycleApplied = false;
		await RunOnUiThreadAsync(() =>
		{
			if (completionCt.IsCancellationRequested ||
				completionGeneration != Volatile.Read(ref _completionGeneration) ||
				!IsEditingPath)
			{
				return;
			}

			_completionDisplayBase = displayBase;
			_completionMatches = matches;
			if (lcp.Length > namePrefix.Length)
			{
				_completionIndex = -1;
				ApplyCompletionText(displayBase + lcp, clearSession: false);
			}
			else
			{
				_completionIndex = reverse ? matches.Count - 1 : 0;
				ApplyCompletionText(displayBase + matches[_completionIndex], clearSession: false);
			}
			cycleApplied = true;
		});
		return cycleApplied;
	}

	private async Task<(DirectoryListing ParentListing, FileOrDirectory FileEntry)?> TryResolveFileParentListingAsync(
		string targetPath,
		Exception originalFailure,
		CancellationToken cancellationToken)
	{
		if (originalFailure is UnauthorizedAccessException)
		{
			return null;
		}

		var errorClass = ErrorCatalog.Classify(originalFailure);
		if (errorClass is ErrorClass.Transport or ErrorClass.ServerNotListening or ErrorClass.CertificateExpired)
		{
			return null;
		}

		if (originalFailure is Grpc.Core.RpcException rpc &&
			rpc.StatusCode is Grpc.Core.StatusCode.PermissionDenied
				or Grpc.Core.StatusCode.Unavailable
				or Grpc.Core.StatusCode.DeadlineExceeded
				or Grpc.Core.StatusCode.Cancelled
				or Grpc.Core.StatusCode.Unauthenticated)
		{
			return null;
		}

		var parentPath = FileSystemPath.GetParentDirectory(targetPath);
		var fileName = FileSystemPath.GetFileName(targetPath);
		if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(fileName))
		{
			return null;
		}

		try
		{
			var parentListing = await _fileProvider.GetDirectoryListing(parentPath, cancellationToken).WaitAsync(cancellationToken);
			cancellationToken.ThrowIfCancellationRequested();
			var comparison = FileSystemPath.IsWindowsPath(targetPath)
				? StringComparison.OrdinalIgnoreCase
				: StringComparison.Ordinal;
			var match = parentListing.Entries.FirstOrDefault(e =>
				e.File is not null && string.Equals(e.Name, fileName, comparison));
			return match is null ? null : (parentListing, match);
		}
		catch
		{
			return null;
		}
	}

	private void ApplyCompletionText(string completedText, bool clearSession)
	{
		if (clearSession)
		{
			ResetPathCompletionSession();
		}
		else
		{
			_completionLastAppliedText = completedText;
		}

		SetEditablePathTextWithoutReset(completedText);

		if (_isPathEditError)
		{
			ClearError();
		}

		PathCompletionApplied?.Invoke(this, EventArgs.Empty);
	}

	private void ResetPathCompletionSession()
	{
		_completionDisplayBase = string.Empty;
		_completionMatches = [];
		_completionIndex = -1;
		_completionLastAppliedText = null;
	}

	private static string ComputeLongestCommonPrefix(IReadOnlyList<string> values, StringComparison comparison)
	{
		if (values.Count == 0)
		{
			return string.Empty;
		}

		var prefix = values[0];
		for (var i = 1; i < values.Count && prefix.Length > 0; i++)
		{
			var candidate = values[i];
			var max = Math.Min(prefix.Length, candidate.Length);
			var len = 0;
			while (len < max && prefix.AsSpan(len, 1).Equals(candidate.AsSpan(len, 1), comparison))
			{
				len++;
			}

			prefix = prefix[..len];
		}

		return prefix;
	}

	private static Task RunOnUiThreadAsync(Action action)
	{
		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			action();
			return Task.CompletedTask;
		}

		return Dispatcher.UIThread.InvokeAsync(action).GetTask();
	}

	public void RequestOpenHistory()
	{
		if (!HasHistory)
		{
			return;
		}

		RefreshHistoryItems();
		HistoryPopupRequested?.Invoke(this, EventArgs.Empty);
	}

	public void RefreshHistoryMenu() => RefreshHistoryItems();

	private void RefreshNavigationState()
	{
		this.RaisePropertyChanged(nameof(CanGoBack));
		this.RaisePropertyChanged(nameof(CanGoForward));
		this.RaisePropertyChanged(nameof(HasHistory));
		this.RaisePropertyChanged(nameof(BackToolTip));
		this.RaisePropertyChanged(nameof(ForwardToolTip));
		this.RaisePropertyChanged(nameof(CurrentDriveLabel));
		this.RaisePropertyChanged(nameof(DriveButtonText));
		RaiseBookmarkStateChanged();
		RefreshHistoryItems();
	}

	private void RefreshHistoryItems()
	{
		HistoryItems.Clear();
		foreach (var snapshot in _activeTab.GetHistorySnapshot())
		{
			var targetIndex = snapshot.Index;
			HistoryItems.Add(new NavigationHistoryItem(
				snapshot.Index,
				snapshot.Title,
				snapshot.Path,
				snapshot.IsCurrent,
				new ActionCommand<object>(_ => JumpToHistoryIndex(targetIndex))));
		}
	}

	public void GoBack()
	{
		CancelEditPath();
		if (!_activeTab.TryStepBackEntry(out var targetIndex, out var entry))
		{
			return;
		}

		NavigateToHistoryEntry(targetIndex, entry);
		RequestFocus();
	}

	public void GoForward()
	{
		CancelEditPath();
		if (!_activeTab.TryStepForwardEntry(out var targetIndex, out var entry))
		{
			return;
		}

		NavigateToHistoryEntry(targetIndex, entry);
		RequestFocus();
	}

	public void Refresh()
	{
		CancelEditPath();
		if (IsInlineSearchMode)
		{
			_ = RefreshInlineSearchAsync();
			RequestFocus();
			return;
		}

		if (string.IsNullOrWhiteSpace(CurrentPath))
		{
			Initialize();
			return;
		}

		var restore = BuildRefreshRestore();
		SetPendingFilterOnLoad(string.IsNullOrEmpty(Filter) ? null : Filter);
		_ = TryNavigateTo(CurrentPath, recordHistory: false, viewStateRestore: restore);
		RequestFocus();
	}

	internal Task RefreshWithoutFocusAsync()
	{
		if (IsInlineSearchMode)
		{
			return Task.CompletedTask;
		}

		if (string.IsNullOrWhiteSpace(CurrentPath))
		{
			return Task.CompletedTask;
		}

		var restore = BuildRefreshRestore();
		SetPendingFilterOnLoad(string.IsNullOrEmpty(Filter) ? null : Filter);
		return TryNavigateTo(CurrentPath, recordHistory: false, viewStateRestore: restore);
	}

	internal Task NavigateToRewrittenPathWithoutFocusAsync(string fullPath, bool clearFilter)
	{
		if (IsInlineSearchMode)
		{
			return Task.CompletedTask;
		}

		if (string.IsNullOrWhiteSpace(fullPath))
		{
			return Task.CompletedTask;
		}

		SetPendingFilterOnLoad(clearFilter || string.IsNullOrEmpty(Filter) ? null : Filter);
		return TryNavigateTo(fullPath, recordHistory: false);
	}

	public void JumpToHistoryIndex(int index)
	{
		CancelEditPath();
		if (!_activeTab.TryGetHistoryEntryAt(index, out var entry))
		{
			return;
		}

		if (index == _activeTab.HistoryIndex)
		{
			RequestFocus();
			return;
		}

		NavigateToHistoryEntry(index, entry);
		RequestFocus();
	}

	public void NavigateToPath(string fullPath)
	{
		CancelEditPath();
		if (string.IsNullOrWhiteSpace(fullPath))
		{
			return;
		}

		CaptureCurrentViewState();
		ClearPendingFilterOnLoad();
		_ = TryNavigateTo(fullPath);
		RequestFocus();
	}

	private void NavigateToHistoryEntry(int targetIndex, TabHistoryEntry entry)
	{
		CancelPendingInlineSearchDebounce();
		CaptureCurrentViewState();
		switch (entry)
		{
			case DirectoryHistoryEntry dirEntry:
				ClearPendingFilterOnLoad();
				var restore = BuildHistoryRestore(dirEntry.FullPath);
				_ = TryNavigateTo(dirEntry.FullPath, recordHistory: false, historyIndexToCommit: targetIndex, viewStateRestore: restore);
				break;

			case SearchHistoryEntry searchEntry:
				CancelActiveNavigationForEmptyPath();
				Search.CancelAndInvalidateSearch();
				_activeTab.CommitHistoryIndex(targetIndex);
				if (searchEntry.CachedSnapshot is { } snapshot)
				{
					RestoreInlineSearchSnapshot(snapshot, isCachedSnapshot: true);
				}
				else
				{
					_ = StartInlineSearchAsync(searchEntry.Spec, recordHistory: false);
				}
				break;
		}
	}

	public async Task StartInlineSearchAsync(PaneSearchSpec spec, bool recordHistory = true)
	{
		ArgumentNullException.ThrowIfNull(spec);
		CancelPendingInlineSearchDebounce();
		CancelEditPath();
		CancelActiveNavigationForEmptyPath();
		var (generation, ct) = Search.BeginSearch();

		var targetTab = _activeTab;
		if (!IsInlineSearchMode)
		{
			CaptureCurrentViewState();
			var originPath = !string.IsNullOrWhiteSpace(CurrentPath)
				? CurrentPath
				: (!string.IsNullOrWhiteSpace(targetTab.Path) ? targetTab.Path : spec.RootPath);
			CapturePreSearchState(targetTab, originPath);
		}
		else if (!_tabOriginPaths.TryGetValue(targetTab, out _))
		{
			_tabOriginPaths.AddOrUpdate(targetTab, ResolveOriginPathFromTab(targetTab) ?? spec.RootPath);
		}

		var analyzed = PaneSearchViewModel.AnalyzeSpec(spec);
		var isContentLayout = spec.IsContentMode || analyzed.UseContentSearch;

		ListingMode = PaneListingMode.InlineSearch;
		SyncColumnsAndSortForInlineSearch(isContentLayout);

		_parentPath = null;
		ClearPendingFilterOnLoad();
		_filter = string.Empty;
		_filterVersion++;
		this.RaisePropertyChanged(nameof(Filter));
		this.RaisePropertyChanged(nameof(HasFilter));

		targetTab.SavedListingMode = PaneListingMode.InlineSearch;
		targetTab.SavedSearchSpec = spec;
		targetTab.SavedSearchSnapshot = null;

		CurrentPath = spec.RootPath;
		IsDelayedLoadingVisible = false;
		IsLoading = false;
		_isPathEditError = false;
		ErrorMessage = string.Empty;

		SearchContext.ActiveSpec = spec;
		SearchContext.IsGrouped = spec.IsGrouped;
		SearchContext.IsCachedSnapshot = false;
		_tabSearchIsCached.AddOrUpdate(targetTab, new SearchCachedBox(false));
		SearchContext.Stats = null;
		SearchContext.ElapsedMs = 0;
		SearchContext.EngineUsed = string.Empty;
		SearchContext.FallbackReason = string.Empty;
		SearchContext.ValidationErrors = analyzed.Parsed.Errors;

		if (!analyzed.Parsed.IsValid)
		{
			SearchContext.IsSearching = false;
			SearchContext.StatusSummaryText = analyzed.Parsed.Errors[0].Message;
			_allEntries = [];
			RefreshSortedEntries();
			RecomputeUnfilteredCounts();
			ApplyFilter();
			var invalidSnapshot = Search.BuildSnapshot(spec, _allEntries, SearchContext.Stats);
			targetTab.SavedSearchSnapshot = invalidSnapshot;
			targetTab.UpdateCurrentSearchSnapshot(invalidSnapshot);
			RaiseInlineSearchUiProperties();
			RefreshNavigationState();
			NotifyTabsStateChanged();
			return;
		}

		if (string.IsNullOrWhiteSpace(spec.RawQuery)
			|| (analyzed.Parsed.HasContentFacet && string.IsNullOrEmpty(analyzed.EffectiveContentPattern)))
		{
			SearchContext.IsSearching = false;
			SearchContext.StatusSummaryText = string.Empty;
			_allEntries = [];
			RefreshSortedEntries();
			RecomputeUnfilteredCounts();
			ApplyFilter();
			var emptySnapshot = Search.BuildSnapshot(spec, _allEntries, SearchContext.Stats);
			targetTab.SavedSearchSnapshot = emptySnapshot;
			targetTab.UpdateCurrentSearchSnapshot(emptySnapshot);
			RaiseInlineSearchUiProperties();
			RefreshNavigationState();
			NotifyTabsStateChanged();
			return;
		}

		if (recordHistory)
		{
			targetTab.RecordSearchVisit(spec, snapshot: null);
			if (_searchHistoryStore is not null && !string.IsNullOrWhiteSpace(spec.RawQuery))
			{
				_searchHistoryStore.Record(_serverKey, SearchHistoryStore.KindInlineSearch, spec.RawQuery);
				RefreshRecentSearchQueries();
			}
		}

		_collapsedSearchResultPaths.Clear();
		_prunedSearchRoots.Clear();
		_allEntries = [];
		RefreshSortedEntries();
		RecomputeUnfilteredCounts();
		ApplyFilter();
		EmptyMessage = string.Empty;
		SearchContext.IsSearching = true;
		SearchContext.StatusSummaryText = "Searching...";
		RefreshNavigationState();
		NotifyTabsStateChanged();

		var rootPaths = string.IsNullOrWhiteSpace(spec.RootPath)
			? Array.Empty<string>()
			: new[] { spec.RootPath };

		var accumulated = new List<SearchResultFileViewModel>();
		Common.Search.SearchProgressStats? lastStats = null;
		var resultCount = 0;

		try
		{

			if (analyzed.UseContentSearch)
			{
				var contentQuery = analyzed.Parsed.ToSearchContentQuery(rootPaths: rootPaths);
				if ((_settingsService ?? _main.SettingsService) is { } settingsService)
				{
					var cfg = settingsService.Current;
					var defaultExcludes = ParseSemicolonGlobs(cfg.SearchDefaultExcludeGlobs);
					var mergedExcludes = defaultExcludes.Count > 0
						? contentQuery.ExcludeGlobs.Concat(defaultExcludes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
						: contentQuery.ExcludeGlobs;
					var maxBytes = cfg.SearchMaxFileSizeMb > 0 ? cfg.SearchMaxFileSizeMb * 1024L * 1024L : contentQuery.MaxFileSizeBytes;
					contentQuery = contentQuery with { ExcludeGlobs = mergedExcludes, MaxFileSizeBytes = maxBytes };
				}
				await foreach (var batch in _fileProvider.SearchContent(contentQuery, ct).WithCancellation(ct))
				{
					if (!Search.IsActiveGeneration(generation, ct) || !ReferenceEquals(_activeTab, targetTab) || !IsInlineSearchMode)
					{
						return;
					}

					foreach (var fileResult in batch.Files)
					{
						var location = PaneSearchViewModel.ComputeRelativeLocation(spec.RootPath, fileResult.File.FullPath);
						var sr = new SearchResultFileViewModel(
							fileResult.File,
							location,
							fileResult.TotalMatchesInFile,
							isGroupedContentRow: (SearchContext.ActiveSpec ?? spec).IsGrouped,
							isExpanded: true,
							matches: fileResult.Lines,
							searchMatchedIndices: null,
							activated: _activateEntryCommand);
						accumulated.Add(sr);
					}

					lastStats = batch.Progress;
					await RunOnUiThreadAsync(() =>
					{
						if (!Search.IsActiveGeneration(generation, ct) || !ReferenceEquals(_activeTab, targetTab) || !IsInlineSearchMode)
						{
							return;
						}

						resultCount = ApplyStreamingSearchUpdate(spec, accumulated, lastStats, isSearching: !batch.IsFinal, isContentSearch: true);
					});
				}
			}
			else
			{
				var filesQuery = analyzed.Parsed.ToSearchFilesQuery(rootPaths: rootPaths, activeDirectoryHint: spec.RootPath);
				if ((_settingsService ?? _main.SettingsService) is { } settingsService)
				{
					var defaultExcludes = ParseSemicolonGlobs(settingsService.Current.SearchDefaultExcludeGlobs);
					if (defaultExcludes.Count > 0)
					{
						filesQuery = filesQuery with
						{
							ExcludeGlobs = filesQuery.ExcludeGlobs.Concat(defaultExcludes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
						};
					}
				}
				await foreach (var batch in _fileProvider.SearchFiles(filesQuery, ct).WithCancellation(ct))
				{
					if (!Search.IsActiveGeneration(generation, ct) || !ReferenceEquals(_activeTab, targetTab) || !IsInlineSearchMode)
					{
						return;
					}

					foreach (var hit in batch.Hits)
					{
						var location = PaneSearchViewModel.ComputeRelativeLocation(spec.RootPath, hit.Entry.FullPath);
						var sr = new SearchResultFileViewModel(
							hit.Entry,
							location,
							hitCount: 0,
							isGroupedContentRow: false,
							isExpanded: false,
							matches: null,
							searchMatchedIndices: hit.MatchedIndices,
							activated: _activateEntryCommand);
						Search.RecordRankScore(sr, hit.RankScore);
						accumulated.Add(sr);
					}

					lastStats = batch.Progress;
					await RunOnUiThreadAsync(() =>
					{
						if (!Search.IsActiveGeneration(generation, ct) || !ReferenceEquals(_activeTab, targetTab) || !IsInlineSearchMode)
						{
							return;
						}

						resultCount = ApplyStreamingSearchUpdate(spec, accumulated, lastStats, isSearching: !batch.IsFinal, isContentSearch: false);
					});
				}
			}

			await RunOnUiThreadAsync(() =>
			{
				if (!Search.IsActiveGeneration(generation, ct) || !ReferenceEquals(_activeTab, targetTab) || !IsInlineSearchMode)
				{
					return;
				}

				var effectiveSpec = SearchContext.ActiveSpec ?? spec;
				var displayedCount = _allEntries.OfType<SearchResultFileViewModel>().Count();
				resultCount = displayedCount;
				SearchContext.IsSearching = false;
				SearchContext.Stats = lastStats;
				if (lastStats is not null)
				{
					SearchContext.ElapsedMs = lastStats.ElapsedMs;
					SearchContext.EngineUsed = lastStats.EngineUsed;
					SearchContext.FallbackReason = lastStats.FallbackReason;
				}
				SearchContext.StatusSummaryText = PaneSearchViewModel.FormatStatusSummary(
					lastStats,
					displayedCount,
					isSearching: false,
					isContentSearch: analyzed.UseContentSearch);
				EmptyMessage = displayedCount > 0 || HasNoMatchesWithDefaultExclusions || IsSearchEmptyQuery || SearchContext.HasValidationErrors ? string.Empty : "no matches";

				var finalSnapshot = Search.BuildSnapshot(effectiveSpec, _allEntries, lastStats);
				targetTab.SavedSearchSnapshot = finalSnapshot;
				targetTab.UpdateCurrentSearchSnapshot(finalSnapshot);
				RefreshNavigationState();
				NotifyTabsStateChanged();
			});
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			await RunOnUiThreadAsync(() =>
			{
				if (!Search.IsLatestStartedGeneration(generation)
					|| SearchContext.ActiveSpec is not { } activeSpec
					|| !string.Equals(activeSpec.RawQuery, spec.RawQuery, StringComparison.Ordinal)
					|| activeSpec.IsContentMode != spec.IsContentMode
					|| !ReferenceEquals(_activeTab, targetTab)
					|| !IsInlineSearchMode)
				{
					return;
				}

				var displayedCount = _allEntries.OfType<SearchResultFileViewModel>().Count();
				SearchContext.IsSearching = false;
				SearchContext.Stats = lastStats;
				if (lastStats is not null)
				{
					SearchContext.ElapsedMs = lastStats.ElapsedMs;
					SearchContext.EngineUsed = lastStats.EngineUsed;
					SearchContext.FallbackReason = lastStats.FallbackReason;
				}
				SearchContext.StatusSummaryText = $"Cancelled · {displayedCount} {(displayedCount == 1 ? "result" : "results")}";
				EmptyMessage = displayedCount > 0 || HasNoMatchesWithDefaultExclusions || IsSearchEmptyQuery || SearchContext.HasValidationErrors ? string.Empty : "no matches";

				var partialSnapshot = Search.BuildSnapshot(activeSpec, _allEntries, lastStats);
				targetTab.SavedSearchSnapshot = partialSnapshot;
				targetTab.UpdateCurrentSearchSnapshot(partialSnapshot);
				RefreshNavigationState();
				NotifyTabsStateChanged();
			});
		}
		catch (Exception ex)
		{
			Logger.Error($"Inline search failed for '{spec.RawQuery}' in '{spec.RootPath}': {ex}");
			await RunOnUiThreadAsync(() =>
			{
				if (!Search.IsActiveGeneration(generation, ct) || !ReferenceEquals(_activeTab, targetTab) || !IsInlineSearchMode)
				{
					return;
				}

				SearchContext.IsSearching = false;
				SearchContext.StatusSummaryText = $"Search failed: {FailureText.Describe(ex)}";
				ShowError($"Search failed: {FailureText.Describe(ex)}");
			});
		}
	}

	private int ApplyStreamingSearchUpdate(
		PaneSearchSpec spec,
		List<SearchResultFileViewModel> accumulated,
		Common.Search.SearchProgressStats? stats,
		bool isSearching,
		bool isContentSearch)
	{
		var previousCursor = CursorItem;
		var effectiveSpec = SearchContext.ActiveSpec ?? spec;
		var liveGrouped = isContentSearch && effectiveSpec.IsGrouped;
		var hasPruned = _prunedSearchRoots.Count > 0;
		var nextEntries = new List<FileViewModel>(accumulated.Count);
		var displayedCount = 0;

		for (var i = 0; i < accumulated.Count; i++)
		{
			var sr = accumulated[i];
			if (hasPruned && MatchesAnyDeletedRoot(sr.FullPath, _prunedSearchRoots))
			{
				continue;
			}

			sr.IsGroupedContentRow = liveGrouped;
			if (liveGrouped)
			{
				var isExpanded = !_collapsedSearchResultPaths.Contains(sr.FullPath);
				sr.IsExpanded = isExpanded;
				nextEntries.Add(sr);
				if (isExpanded && sr.Matches.Count > 0)
				{
					for (var m = 0; m < sr.Matches.Count; m++)
					{
						nextEntries.Add(new SearchMatchLineFileViewModel(sr, sr.Matches[m], _activateEntryCommand));
					}

					var hidden = sr.HitCount - PaneSearchViewModel.CountMatchLines(sr.Matches);
					if (hidden > 0)
					{
						nextEntries.Add(new SearchMoreMatchesRowViewModel(sr, hidden, _activateEntryCommand));
					}
				}
			}
			else
			{
				nextEntries.Add(sr);
			}

			displayedCount++;
		}

		_allEntries = nextEntries;
		RefreshSortedEntries();
		RecomputeUnfilteredCounts();
		ApplyFilter();

		if (previousCursor is not null && _files.Contains(previousCursor))
		{
			CursorItem = previousCursor;
			CursorSelectionRequested?.Invoke(this, previousCursor);
		}

		SearchContext.IsSearching = isSearching;
		SearchContext.Stats = stats;
		if (stats is not null)
		{
			SearchContext.ElapsedMs = stats.ElapsedMs;
			SearchContext.EngineUsed = stats.EngineUsed;
			SearchContext.FallbackReason = stats.FallbackReason;
		}
		SearchContext.StatusSummaryText = PaneSearchViewModel.FormatStatusSummary(stats, displayedCount, isSearching, isContentSearch);
		if (isSearching && displayedCount == 0)
		{
			EmptyMessage = string.Empty;
		}
		RaiseInlineSearchUiProperties();

		return displayedCount;
	}

	public void ExitInlineSearch()
	{
		if (!IsInlineSearchMode)
		{
			return;
		}

		CancelEditPath();
		NotifyInlineSearchInputLostFocus();
		var targetTab = _activeTab;
		var originPath = GetTabOriginPath(targetTab);
		if (string.IsNullOrWhiteSpace(originPath))
		{
			originPath = CurrentPath;
		}

		BeginSuppressWatcherUpdates();
		try
		{
			TeardownInlineSearchForDirectoryExit(targetTab, originPath);

			if (!string.IsNullOrWhiteSpace(originPath))
			{
				CurrentPath = originPath;
				targetTab.Path = originPath;
				ClearPendingFilterOnLoad();
				_ = TryNavigateTo(originPath, recordHistory: true, viewStateRestore: BuildHistoryRestore(originPath));
			}
			else
			{
				Initialize();
			}
		}
		finally
		{
			EndSuppressWatcherUpdates();
		}

		RefreshNavigationState();
		NotifyTabsStateChanged();
		RequestFocus();
	}

	private void TeardownInlineSearchForDirectoryExit(PaneTabViewModel targetTab, string? targetPath)
	{
		CancelPendingInlineSearchDebounce();
		NotifyInlineSearchInputLostFocus();
		SearchBar.ClosePopups();
		Search.CancelAndInvalidateSearch();
		SearchContext.Reset();
		_collapsedSearchResultPaths.Clear();
		_prunedSearchRoots.Clear();
		_tabSearchIsCached.Remove(targetTab);

		if (_preSearchViewModes.TryGetValue(targetTab, out var priorMode))
		{
			_preSearchViewModes.Remove(targetTab);
			targetTab.ViewMode = priorMode.Mode;
			RaiseViewModeChanged();
		}

		if (_preSearchSorts.TryGetValue(targetTab, out var priorSort))
		{
			_preSearchSorts.Remove(targetTab);
			targetTab.Sort = priorSort;
			RaiseActiveSortChanged();
		}

		targetTab.SavedListingMode = PaneListingMode.Directory;
		targetTab.SavedSearchSpec = null;
		targetTab.SavedSearchSnapshot = null;
		ListingMode = PaneListingMode.Directory;
		SyncColumnsAndSortForPath(targetPath);
	}

	internal void UpdateInlineSearchOriginForDeletedDirectory(string survivingOriginPath)
	{
		if (!IsInlineSearchMode || string.IsNullOrWhiteSpace(survivingOriginPath))
		{
			return;
		}

		_tabOriginPaths.AddOrUpdate(_activeTab, survivingOriginPath);
	}

	internal void UpdateInlineSearchRootForDeletedDirectory(string survivingRootPath)
	{
		if (!IsInlineSearchMode || string.IsNullOrWhiteSpace(survivingRootPath))
		{
			return;
		}

		_activeTab.Path = survivingRootPath;
		CurrentPath = survivingRootPath;
		if (SearchContext.ActiveSpec is { } spec)
		{
			var updated = spec with { RootPath = survivingRootPath };
			SearchContext.ActiveSpec = updated;
			_activeTab.SavedSearchSpec = updated;
			var updatedSnapshot = Search.BuildSnapshot(updated, _allEntries, SearchContext.Stats);
			_activeTab.SavedSearchSnapshot = updatedSnapshot;
			_activeTab.UpdateCurrentSearchSnapshot(updatedSnapshot);
		}

		RefreshNavigationState();
		NotifyTabsStateChanged();
	}

	internal bool ReconcileDeletedDirectoryForInactiveTab(PaneTabViewModel tab, string survivingPath)
	{
		ArgumentNullException.ThrowIfNull(tab);
		if (string.IsNullOrWhiteSpace(survivingPath))
		{
			return false;
		}

		var changed = tab.ReplacePathForDeletedDirectory(survivingPath);
		_tabOriginPaths.Remove(tab);
		_tabSearchIsCached.Remove(tab);

		if (_preSearchViewModes.TryGetValue(tab, out var priorMode))
		{
			_preSearchViewModes.Remove(tab);
			tab.ViewMode = priorMode.Mode;
			changed = true;
		}

		if (_preSearchSorts.TryGetValue(tab, out var priorSort))
		{
			_preSearchSorts.Remove(tab);
			tab.Sort = NormalizeSortForPath(priorSort, survivingPath, GetColumnsForPath(survivingPath));
			changed = true;
		}
		else
		{
			var normalized = NormalizeSortForPath(tab.Sort, survivingPath, GetColumnsForPath(survivingPath));
			if (tab.Sort != normalized)
			{
				tab.Sort = normalized;
				changed = true;
			}
		}

		return changed;
	}

	public Task RefreshInlineSearchAsync()
	{
		if (!IsInlineSearchMode || SearchContext.ActiveSpec is not { } spec)
		{
			return Task.CompletedTask;
		}

		return StartInlineSearchAsync(spec, recordHistory: false);
	}

	public void ToggleSearchGroupMode()
	{
		if (!IsInlineSearchMode || SearchContext.ActiveSpec is not { } spec)
		{
			return;
		}

		var nextGrouped = !SearchContext.IsGrouped;
		var nextSpec = spec with { IsGrouped = nextGrouped };
		var analyzed = PaneSearchViewModel.AnalyzeSpec(nextSpec);
		var isContentMode = nextSpec.IsContentMode || analyzed.UseContentSearch;

		SearchContext.IsGrouped = nextGrouped;
		SearchContext.ActiveSpec = nextSpec;
		_activeTab.SavedSearchSpec = nextSpec;

		var previousCursor = CursorItem is not null ? ResolveSearchMatchLineItem(CursorItem) : null;
		var previousCursorPath = previousCursor?.FullPath;

		_allEntries = Search.RebuildForGroupMode(_allEntries, isContentMode, nextGrouped, _activateEntryCommand);
		RefreshSortedEntries();
		RecomputeUnfilteredCounts();
		ApplyFilter();

		if (!string.IsNullOrEmpty(previousCursorPath))
		{
			ApplyPendingCursorSelection(previousCursorPath, previousCursor?.Name);
		}

		var snapshot = Search.BuildSnapshot(nextSpec, _allEntries, SearchContext.Stats);
		_activeTab.SavedSearchSnapshot = snapshot;
		_activeTab.UpdateCurrentSearchSnapshot(snapshot);
		RefreshNavigationState();
		NotifyTabsStateChanged();
		RequestFocus();
	}

	public void ToggleSearchResultExpanded(SearchResultFileViewModel item)
	{
		ArgumentNullException.ThrowIfNull(item);
		if (!IsInlineSearchMode || !item.IsGroupedContentRow || item.Matches.Count == 0)
		{
			return;
		}

		var itemIndex = _allEntries.IndexOf(item);
		if (itemIndex < 0)
		{
			return;
		}

		item.IsExpanded = !item.IsExpanded;
		if (item.IsExpanded)
		{
			_collapsedSearchResultPaths.Remove(item.FullPath);
		}
		else
		{
			_collapsedSearchResultPaths.Add(item.FullPath);
		}

		for (var i = _allEntries.Count - 1; i >= 0; i--)
		{
			if ((_allEntries[i] is SearchMatchLineFileViewModel ml && ReferenceEquals(ml.ParentResult, item))
				|| (_allEntries[i] is SearchMoreMatchesRowViewModel mm && ReferenceEquals(mm.ParentResult, item)))
			{
				_allEntries.RemoveAt(i);
			}
		}

		if (item.IsExpanded)
		{
			var insertAt = _allEntries.IndexOf(item) + 1;
			var children = new List<FileViewModel>(item.Matches.Count + 1);
			foreach (var match in item.Matches)
			{
				children.Add(new SearchMatchLineFileViewModel(item, match, _activateEntryCommand));
			}

			var hidden = item.HitCount - PaneSearchViewModel.CountMatchLines(item.Matches);
			if (hidden > 0)
			{
				children.Add(new SearchMoreMatchesRowViewModel(item, hidden, _activateEntryCommand));
			}

			_allEntries.InsertRange(insertAt, children);
		}

		RefreshSortedEntries();
		ApplyFilter();

		if (_files.Contains(item))
		{
			CursorItem = item;
			CursorSelectionRequested?.Invoke(this, item);
		}

		if (SearchContext.ActiveSpec is { } spec)
		{
			var snapshot = Search.BuildSnapshot(spec, _allEntries, SearchContext.Stats);
			_activeTab.SavedSearchSnapshot = snapshot;
			_activeTab.UpdateCurrentSearchSnapshot(snapshot);
		}
	}

	public Task RevealInFolder(FileViewModel? item = null)
	{
		if (!TryResolveRevealTarget(item, out var parentDir, out var fullPath, out var name))
		{
			return Task.CompletedTask;
		}

		CancelEditPath();
		ClearPendingFilterOnLoad();
		var navTask = TryNavigateTo(parentDir, recordHistory: true, selectFullPath: fullPath, selectName: name);
		RequestFocus();
		return navTask;
	}

	public Task RevealInOppositePane(FileViewModel? item = null)
	{
		if (!TryResolveRevealTarget(item, out var parentDir, out var fullPath, out var name))
		{
			return Task.CompletedTask;
		}

		var opposite = _main.GetOppositePane(this);
		return opposite.NavigateAndSelectWithoutStealingFocusAsync(parentDir, fullPath, name);
	}

	internal Task NavigateAndSelectWithoutStealingFocusAsync(string directoryPath, string selectFullPath, string? selectName)
	{
		CancelEditPath();
		ClearPendingFilterOnLoad();
		return TryNavigateTo(directoryPath, recordHistory: true, selectFullPath: selectFullPath, selectName: selectName);
	}

	internal Task NavigateWithoutStealingFocusAsync(string directoryPath)
	{
		CancelEditPath(focusFileList: false);
		if (string.IsNullOrWhiteSpace(directoryPath))
		{
			return Task.CompletedTask;
		}

		CaptureCurrentViewState();
		ClearPendingFilterOnLoad();
		return TryNavigateTo(directoryPath, recordHistory: true);
	}

	private bool TryResolveRevealTarget(
		FileViewModel? item,
		out string parentDir,
		out string fullPath,
		out string name)
	{
		parentDir = string.Empty;
		fullPath = string.Empty;
		name = string.Empty;

		var target = item ?? CursorItem ?? PickedItems?.GetItems().FirstOrDefault();
		if (target is SearchMatchLineFileViewModel matchLine)
		{
			target = matchLine.ParentResult;
		}
		else if (target is SearchMoreMatchesRowViewModel moreMatches)
		{
			target = moreMatches.ParentResult;
		}

		if (target is null or ParentDirectoryFileViewModel)
		{
			return false;
		}

		fullPath = target.FullPath;
		name = target.Name;
		if (string.IsNullOrWhiteSpace(fullPath))
		{
			return false;
		}

		var resolvedParent = FileSystemPath.GetParentDirectory(fullPath);
		if (string.IsNullOrWhiteSpace(resolvedParent))
		{
			if (FileSystemPath.IsWindowsPath(fullPath) && FileSystemPath.IsRootPath(fullPath))
			{
				resolvedParent = FileSystemPath.ComputerRootPath;
			}
			else if (FileSystemPath.IsRootPath(fullPath))
			{
				resolvedParent = "/";
			}
			else
			{
				return false;
			}
		}

		parentDir = resolvedParent;
		return true;
	}

	private void RestoreInlineSearchSnapshot(PaneSearchSnapshot snapshot, bool isCachedSnapshot)
	{
		CancelPendingInlineSearchDebounce();
		Search.CancelAndInvalidateSearch();
		var spec = snapshot.Spec;
		var targetTab = _activeTab;
		if (!_tabOriginPaths.TryGetValue(targetTab, out _))
		{
			var origin = !IsInlineSearchMode && !string.IsNullOrWhiteSpace(CurrentPath)
				? CurrentPath
				: (ResolveOriginPathFromTab(targetTab) ?? spec.RootPath);
			_tabOriginPaths.AddOrUpdate(targetTab, origin);
		}

		if (!IsInlineSearchMode)
		{
			CaptureCurrentViewState();
			if (!_preSearchSorts.TryGetValue(targetTab, out _))
			{
				_preSearchSorts.AddOrUpdate(targetTab, targetTab.Sort);
				if (targetTab.Sort.IsSorted)
				{
					targetTab.Sort = TabSortSpec.None;
					RaiseActiveSortChanged();
				}
			}

			if (targetTab.ViewMode != PaneViewMode.Details)
			{
				_preSearchViewModes.AddOrUpdate(targetTab, new PreSearchViewModeBox(targetTab.ViewMode));
				targetTab.ViewMode = PaneViewMode.Details;
				ThumbnailLoader.ResetListing();
				RaiseViewModeChanged();
			}
		}

		_collapsedSearchResultPaths.Clear();
		_prunedSearchRoots.Clear();

		var analyzed = PaneSearchViewModel.AnalyzeSpec(spec);
		var isContentLayout = spec.IsContentMode || analyzed.UseContentSearch;
		ListingMode = PaneListingMode.InlineSearch;
		SyncColumnsAndSortForInlineSearch(isContentLayout);

		_parentPath = null;
		ClearPendingFilterOnLoad();
		_filter = string.Empty;
		_filterVersion++;
		this.RaisePropertyChanged(nameof(Filter));
		this.RaisePropertyChanged(nameof(HasFilter));

		targetTab.SavedListingMode = PaneListingMode.InlineSearch;
		targetTab.SavedSearchSpec = spec;
		targetTab.SavedSearchSnapshot = snapshot;
		targetTab.Path = spec.RootPath;

		CurrentPath = spec.RootPath;
		IsDelayedLoadingVisible = false;
		IsLoading = false;
		_isPathEditError = false;
		ErrorMessage = string.Empty;

		_allEntries = Search.RestoreSnapshot(snapshot, _activateEntryCommand);
		_tabSearchIsCached.AddOrUpdate(targetTab, new SearchCachedBox(isCachedSnapshot));
		if (!isCachedSnapshot)
		{
			SearchContext.IsCachedSnapshot = false;
			SearchContext.StatusSummaryText = PaneSearchViewModel.FormatStatusSummary(
				snapshot.Stats,
				snapshot.Items.Count,
				isSearching: false,
				isContentSearch: isContentLayout);
		}

		RefreshSortedEntries();
		RecomputeUnfilteredCounts();
		ApplyFilter();
		RefreshNavigationState();
		NotifyTabsStateChanged();
	}

	internal string GetTabOriginPath(PaneTabViewModel tab)
	{
		if (ReferenceEquals(tab, _activeTab))
		{
			if (!IsInlineSearchMode)
			{
				return !string.IsNullOrEmpty(CurrentPath) ? CurrentPath : tab.Path;
			}

			if (_tabOriginPaths.TryGetValue(tab, out var activeOrigin) && !string.IsNullOrWhiteSpace(activeOrigin))
			{
				return activeOrigin;
			}
		}
		else if (tab.SavedListingMode == PaneListingMode.InlineSearch)
		{
			if (_tabOriginPaths.TryGetValue(tab, out var savedOrigin) && !string.IsNullOrWhiteSpace(savedOrigin))
			{
				return savedOrigin;
			}
		}
		else
		{
			return tab.Path;
		}

		return ResolveOriginPathFromTab(tab) ?? tab.Path;
	}

	private static string? ResolveOriginPathFromTab(PaneTabViewModel tab)
	{
		foreach (var snap in tab.GetHistorySnapshot())
		{
			if (tab.TryGetHistoryEntryAt(snap.Index, out var entry) && entry is DirectoryHistoryEntry dir)
			{
				return dir.FullPath;
			}
		}

		return string.IsNullOrWhiteSpace(tab.Path) ? null : tab.Path;
	}

	internal void ApplyRenameInPlaceInSearch(string oldFullPath, string newFullPath)
	{
		if (!IsInlineSearchMode || string.IsNullOrWhiteSpace(oldFullPath) || string.IsNullOrWhiteSpace(newFullPath))
		{
			return;
		}

		var activeSpec = SearchContext.ActiveSpec;
		var rootPath = activeSpec?.RootPath ?? CurrentPath;
		if (!string.IsNullOrWhiteSpace(rootPath)
			&& FileSystemPath.TryRewritePathPrefix(rootPath, oldFullPath, newFullPath, out var rewrittenRoot))
		{
			rootPath = rewrittenRoot;
			if (activeSpec is not null)
			{
				activeSpec = activeSpec with { RootPath = rewrittenRoot };
				SearchContext.ActiveSpec = activeSpec;
				_activeTab.SavedSearchSpec = activeSpec;
			}

			_activeTab.Path = rewrittenRoot;
			CurrentPath = rewrittenRoot;
		}

		if (_tabOriginPaths.TryGetValue(_activeTab, out var origin)
			&& FileSystemPath.TryRewritePathPrefix(origin, oldFullPath, newFullPath, out var rewrittenOrigin))
		{
			_tabOriginPaths.AddOrUpdate(_activeTab, rewrittenOrigin);
		}

		var previousCursor = CursorItem;
		var anyEntryChanged = false;
		foreach (var entry in _allEntries)
		{
			if (entry is not SearchResultFileViewModel sr)
			{
				continue;
			}

			if (FileSystemPath.TryRewritePathPrefix(sr.FullPath, oldFullPath, newFullPath, out var rewrittenEntryPath))
			{
				var oldEntryPath = sr.FullPath;
				var newName = FileSystemPath.GetFileName(rewrittenEntryPath);
				if (string.IsNullOrEmpty(newName))
				{
					newName = sr.Name;
				}

				var newLocation = PaneSearchViewModel.ComputeRelativeLocation(rootPath, rewrittenEntryPath);
				sr.ApplyRename(newName, rewrittenEntryPath, newLocation);
				if (_collapsedSearchResultPaths.Remove(oldEntryPath))
				{
					_collapsedSearchResultPaths.Add(rewrittenEntryPath);
				}
				anyEntryChanged = true;
			}
		}

		if (anyEntryChanged)
		{
			RefreshSortedEntries();
			RecomputeUnfilteredCounts();
			ApplyFilter();

			if (previousCursor is SearchResultFileViewModel prevSr && _files.Contains(prevSr))
			{
				CursorItem = prevSr;
				CursorSelectionRequested?.Invoke(this, prevSr);
			}
			else if (previousCursor is SearchMatchLineFileViewModel prevMl && _files.Contains(prevMl))
			{
				CursorItem = prevMl;
				CursorSelectionRequested?.Invoke(this, prevMl);
			}
			else if (previousCursor is SearchMoreMatchesRowViewModel prevMore && _files.Contains(prevMore))
			{
				CursorItem = prevMore;
				CursorSelectionRequested?.Invoke(this, prevMore);
			}
		}

		if (activeSpec is not null)
		{
			var snapshot = Search.BuildSnapshot(activeSpec, _allEntries, SearchContext.Stats);
			_activeTab.SavedSearchSnapshot = snapshot;
			_activeTab.UpdateCurrentSearchSnapshot(snapshot);
		}

		RewriteTabSearchSnapshotsForRename(_activeTab, oldFullPath, newFullPath);
		RefreshNavigationState();
		NotifyTabsStateChanged();
	}

	internal void RewriteSearchHistorySnapshotsForRename(string oldFullPath, string newFullPath)
	{
		foreach (var tab in Tabs)
		{
			if (!ReferenceEquals(tab, _activeTab) || !IsInlineSearchMode)
			{
				RewriteTabSearchSnapshotsForRename(tab, oldFullPath, newFullPath);
			}
		}
	}

	private static void RewriteTabSearchSnapshotsForRename(PaneTabViewModel tab, string oldFullPath, string newFullPath)
	{
		if (tab.SavedSearchSnapshot is { } savedSnap)
		{
			tab.SavedSearchSnapshot = RewriteSnapshotForRename(savedSnap, oldFullPath, newFullPath);
		}

		foreach (var snapInfo in tab.GetHistorySnapshot())
		{
			if (tab.TryGetHistoryEntryAt(snapInfo.Index, out var entry)
				&& entry is SearchHistoryEntry { CachedSnapshot: { } cached })
			{
				var updated = RewriteSnapshotForRename(cached, oldFullPath, newFullPath);
				if (!ReferenceEquals(updated, cached))
				{
					tab.UpdateSearchSnapshotAt(snapInfo.Index, updated);
				}
			}
		}
	}

	private static PaneSearchSnapshot RewriteSnapshotForRename(PaneSearchSnapshot snapshot, string oldFullPath, string newFullPath)
	{
		var spec = snapshot.Spec;
		var rootPath = spec.RootPath;
		var rootChanged = FileSystemPath.TryRewritePathPrefix(rootPath, oldFullPath, newFullPath, out var rewrittenRoot);
		if (rootChanged)
		{
			rootPath = rewrittenRoot;
			spec = spec with { RootPath = rewrittenRoot };
		}

		var anyItemChanged = false;
		var items = new List<SearchResultSnapshotItem>(snapshot.Items.Count);
		foreach (var item in snapshot.Items)
		{
			if (FileSystemPath.TryRewritePathPrefix(item.Entry.FullPath, oldFullPath, newFullPath, out var rewrittenEntryPath))
			{
				var cloned = item.Entry.Clone();
				cloned.FullPath = rewrittenEntryPath;
				var newName = FileSystemPath.GetFileName(rewrittenEntryPath);
				if (!string.IsNullOrEmpty(newName))
				{
					cloned.Name = newName;
				}

				var newLocation = PaneSearchViewModel.ComputeRelativeLocation(rootPath, rewrittenEntryPath);
				items.Add(item with { Entry = cloned, Location = newLocation });
				anyItemChanged = true;
			}
			else
			{
				items.Add(item);
			}
		}

		return (rootChanged || anyItemChanged)
			? new PaneSearchSnapshot(spec, items, snapshot.Stats)
			: snapshot;
	}

	internal void PruneSearchResultsInPlace(IReadOnlyList<string> deletedPaths, FileViewModel? selectCandidate = null)
	{
		if (!IsInlineSearchMode || deletedPaths.Count == 0)
		{
			return;
		}

		foreach (var deletedPath in deletedPaths)
		{
			if (!string.IsNullOrWhiteSpace(deletedPath))
			{
				_prunedSearchRoots.Add(deletedPath);
			}
		}

		var removedAny = false;
		for (var i = _allEntries.Count - 1; i >= 0; i--)
		{
			var fullPath = _allEntries[i] switch
			{
				SearchMatchLineFileViewModel ml => ml.ParentResult.FullPath,
				SearchMoreMatchesRowViewModel mm => mm.ParentResult.FullPath,
				SearchResultFileViewModel sr => sr.FullPath,
				_ => null,
			};

			if (fullPath is not null && MatchesAnyDeletedRoot(fullPath, deletedPaths))
			{
				_allEntries.RemoveAt(i);
				removedAny = true;
			}
		}

		if (removedAny)
		{
			RefreshSortedEntries();
			RecomputeUnfilteredCounts();
			ApplyFilter();

			if (selectCandidate is not null && _files.Contains(selectCandidate))
			{
				CursorItem = selectCandidate;
				CursorSelectionRequested?.Invoke(this, selectCandidate);
			}
		}

		if (SearchContext.ActiveSpec is { } activeSpec)
		{
			var snapshot = Search.BuildSnapshot(activeSpec, _allEntries, SearchContext.Stats);
			_activeTab.SavedSearchSnapshot = snapshot;
			_activeTab.UpdateCurrentSearchSnapshot(snapshot);
			if (!SearchContext.IsCachedSnapshot && !SearchContext.IsSearching)
			{
				var resultCount = _allEntries.Count(e => e is SearchResultFileViewModel);
				var isContentLayout = activeSpec.IsContentMode || PaneSearchViewModel.AnalyzeSpec(activeSpec).UseContentSearch;
				SearchContext.StatusSummaryText = PaneSearchViewModel.FormatStatusSummary(
					SearchContext.Stats,
					resultCount,
					isSearching: false,
					isContentSearch: isContentLayout);
			}
		}

		PruneTabSearchSnapshots(_activeTab, deletedPaths);
		RefreshNavigationState();
		NotifyTabsStateChanged();
	}

	internal void PruneSearchSnapshotsAcrossTabs(IReadOnlyList<string> deletedPaths)
	{
		if (deletedPaths.Count == 0)
		{
			return;
		}

		foreach (var tab in Tabs)
		{
			if (!ReferenceEquals(tab, _activeTab) || !IsInlineSearchMode)
			{
				PruneTabSearchSnapshots(tab, deletedPaths);
			}
		}
	}

	private static void PruneTabSearchSnapshots(PaneTabViewModel tab, IReadOnlyList<string> deletedPaths)
	{
		if (tab.SavedSearchSnapshot is { } savedSnap)
		{
			tab.SavedSearchSnapshot = PruneSnapshot(savedSnap, deletedPaths);
		}

		foreach (var snapInfo in tab.GetHistorySnapshot())
		{
			if (tab.TryGetHistoryEntryAt(snapInfo.Index, out var entry)
				&& entry is SearchHistoryEntry { CachedSnapshot: { } cached })
			{
				var pruned = PruneSnapshot(cached, deletedPaths);
				if (!ReferenceEquals(pruned, cached))
				{
					tab.UpdateSearchSnapshotAt(snapInfo.Index, pruned);
				}
			}
		}
	}

	private static PaneSearchSnapshot PruneSnapshot(PaneSearchSnapshot snapshot, IReadOnlyList<string> deletedPaths)
	{
		List<SearchResultSnapshotItem>? kept = null;
		for (var i = 0; i < snapshot.Items.Count; i++)
		{
			var item = snapshot.Items[i];
			if (MatchesAnyDeletedRoot(item.Entry.FullPath, deletedPaths))
			{
				if (kept is null)
				{
					kept = new List<SearchResultSnapshotItem>(snapshot.Items.Count - 1);
					for (var j = 0; j < i; j++)
					{
						kept.Add(snapshot.Items[j]);
					}
				}
			}
			else
			{
				kept?.Add(item);
			}
		}

		return kept is null ? snapshot : new PaneSearchSnapshot(snapshot.Spec, kept, snapshot.Stats);
	}

	private static bool MatchesAnyDeletedRoot(string candidatePath, IReadOnlyList<string> deletedRoots)
	{
		foreach (var root in deletedRoots)
		{
			if (FileSystemPath.IsSameOrDescendantPath(candidatePath, root))
			{
				return true;
			}
		}

		return false;
	}

	internal bool ShouldTakeInitialFocus(bool defaultTakeInitialFocus) =>
		_main.TabsInitialized ? _main.IsLastFocusedPane(this) : defaultTakeInitialFocus;

	private PaneTabViewModel CreateTab(
		string path,
		TabSortSpec? sort = null,
		bool initialIsActive = false,
		PaneViewMode viewMode = PaneViewMode.Details,
		int thumbnailSize = PaneViewModeCodec.DefaultThumbnailSize,
		bool initialIsPinned = false) =>
		new(path, SelectTab, tab => _ = CloseTab(tab), sort, initialIsActive, viewMode, thumbnailSize, initialIsPinned);

	private int CountPinnedTabs()
	{
		var count = 0;
		for (var i = 0; i < Tabs.Count; i++)
		{
			if (Tabs[i].IsPinned)
			{
				count++;
			}
		}

		return count;
	}

	private void UpdateTabClosable()
	{
		var hasMultiple = Tabs.Count > 1;
		foreach (var tab in Tabs)
		{
			tab.CanClose = hasMultiple && !tab.IsPinned;
		}

		this.RaisePropertyChanged(nameof(CanCloseActiveTab));
		this.RaisePropertyChanged(nameof(PinnedTabCount));
		this.RaisePropertyChanged(nameof(CanMoveActiveTabLeft));
		this.RaisePropertyChanged(nameof(CanMoveActiveTabRight));
		this.RaisePropertyChanged(nameof(CanReopenClosedTab));
	}

	public bool CanCloseTab(PaneTabViewModel? tab) =>
		tab is not null && Tabs.Count > 1 && Tabs.Contains(tab) && !tab.IsPinned;

	public bool CanCloseOtherTabs(PaneTabViewModel? tab = null)
	{
		if (Tabs.Count <= 1)
		{
			return false;
		}

		var keep = tab is not null && Tabs.Contains(tab) ? tab : _activeTab;
		for (var i = 0; i < Tabs.Count; i++)
		{
			var candidate = Tabs[i];
			if (!ReferenceEquals(candidate, keep) && !candidate.IsPinned)
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>Toggles the pinned state of <paramref name="tab"/> (or the active tab when null).</summary>
	public bool TogglePinTab(PaneTabViewModel? tab = null)
	{
		var target = tab is not null && Tabs.Contains(tab) ? tab : _activeTab;
		return SetTabPinned(target, !target.IsPinned);
	}

	/// <summary>Pins or unpins <paramref name="tab"/> while keeping pinned tabs grouped on the left.</summary>
	public bool SetTabPinned(PaneTabViewModel tab, bool pinned)
	{
		ArgumentNullException.ThrowIfNull(tab);
		var currentIndex = Tabs.IndexOf(tab);
		if (currentIndex < 0 || tab.IsPinned == pinned)
		{
			return false;
		}

		var pinnedCount = CountPinnedTabs();
		var targetIndex = pinned ? pinnedCount : Math.Max(0, pinnedCount - 1);
		tab.IsPinned = pinned;
		if (currentIndex != targetIndex)
		{
			Tabs.Move(currentIndex, targetIndex);
		}

		UpdateTabClosable();
		this.RaisePropertyChanged(nameof(ActiveTabIndex));
		RequestFocus();
		NotifyTabsStateChanged();
		return true;
	}

	private void RecordClosedTab(PaneTabViewModel tab, int originalIndex)
	{
		if (tab.IsPinned)
		{
			return;
		}

		var path = GetTabOriginPath(tab);
		if (string.IsNullOrWhiteSpace(path))
		{
			return;
		}

		var sort = _preSearchSorts.TryGetValue(tab, out var preSortBox) ? preSortBox : tab.Sort;
		var viewMode = _preSearchViewModes.TryGetValue(tab, out var preModeBox) ? preModeBox.Mode : tab.ViewMode;
		var savedFilter = ReferenceEquals(tab, _activeTab) ? Filter : tab.SavedFilter;
		_closedTabs.Add(new ClosedTabSnapshot(
			path,
			sort,
			viewMode,
			tab.ThumbnailSize,
			savedFilter ?? string.Empty,
			originalIndex));

		while (_closedTabs.Count > MaxClosedTabs)
		{
			_closedTabs.RemoveAt(0);
		}

		this.RaisePropertyChanged(nameof(CanReopenClosedTab));
		this.RaisePropertyChanged(nameof(ClosedTabCount));
	}

	/// <summary>Reopens the most recently closed unpinned tab at its clamped original index.</summary>
	public PaneTabViewModel? ReopenClosedTab()
	{
		if (_closedTabs.Count == 0)
		{
			return null;
		}

		var closed = _closedTabs[^1];
		_closedTabs.RemoveAt(_closedTabs.Count - 1);
		this.RaisePropertyChanged(nameof(CanReopenClosedTab));
		this.RaisePropertyChanged(nameof(ClosedTabCount));

		CancelEditPath();
		SaveActiveTabState();

		var targetSort = NormalizeSortForPath(closed.Sort, closed.Path, GetColumnsForPath(closed.Path));
		var restored = CreateTab(
			closed.Path,
			targetSort,
			viewMode: closed.ViewMode,
			thumbnailSize: closed.ThumbnailSize,
			initialIsPinned: false);
		restored.SavedFilter = closed.SavedFilter ?? string.Empty;

		var insertIndex = Math.Clamp(closed.OriginalIndex, CountPinnedTabs(), Tabs.Count);
		Tabs.Insert(insertIndex, restored);
		UpdateTabClosable();
		ActivateTabAndNavigate(restored, closed.Path);

		RequestFocus();
		NotifyTabsStateChanged();
		return restored;
	}

	private IReadOnlyList<FileColumnDefinition> GetColumnsForPath(string? path) =>
		FileSystemPath.IsComputerRoot(path) ? FileColumns.ThisPcColumns : _directoryColumns;

	private static IReadOnlyList<FileColumnDefinition> GetColumnsForSearch(bool isContentLayout) =>
		isContentLayout ? FileColumns.ContentSearchColumns : FileColumns.FileSearchColumns;

	private bool IsSortSupportedForCurrentMode(
		string? columnId,
		string? path,
		IReadOnlyList<FileColumnDefinition> targetColumns)
	{
		if (IsInlineSearchMode)
		{
			if (string.IsNullOrWhiteSpace(columnId))
			{
				return false;
			}

			for (var i = 0; i < targetColumns.Count; i++)
			{
				if (string.Equals(targetColumns[i].Id, columnId, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}

			return false;
		}

		return IsSortSupportedForPath(columnId, path, targetColumns);
	}

	private void SyncColumnsAndSortForInlineSearch(bool isContentLayout)
	{
		var targetColumns = GetColumnsForSearch(isContentLayout);
		if (!ReferenceEquals(_columns, targetColumns))
		{
			_columns = targetColumns;
			this.RaisePropertyChanged(nameof(Columns));
		}

		var currentSort = _activeTab.Sort;
		if (currentSort.IsSorted && !IsSortSupportedForCurrentMode(currentSort.ColumnId, CurrentPath, targetColumns))
		{
			_activeTab.Sort = TabSortSpec.None;
			RaiseActiveSortChanged();
		}
	}

	private static bool IsSortSupportedForPath(
		string? columnId,
		string? path,
		IReadOnlyList<FileColumnDefinition> targetColumns)
	{
		if (string.IsNullOrWhiteSpace(columnId))
		{
			return false;
		}

		for (var i = 0; i < targetColumns.Count; i++)
		{
			if (string.Equals(targetColumns[i].Id, columnId, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}

		if (FileSystemPath.IsComputerRoot(path))
		{
			return false;
		}

		return string.Equals(columnId, FileColumnIds.Extension, StringComparison.OrdinalIgnoreCase)
			|| string.Equals(columnId, FileColumnIds.Type, StringComparison.OrdinalIgnoreCase);
	}

	private static TabSortSpec NormalizeSortForPath(
		TabSortSpec? sort,
		string? path,
		IReadOnlyList<FileColumnDefinition> targetColumns)
	{
		if (sort is null || !sort.IsSorted)
		{
			return TabSortSpec.None;
		}

		return IsSortSupportedForPath(sort.ColumnId, path, targetColumns)
			? sort
			: new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending);
	}

	private void SyncColumnsAndSortForPath(string? path)
	{
		var targetColumns = GetColumnsForPath(path);
		if (!ReferenceEquals(_columns, targetColumns))
		{
			_columns = targetColumns;
			this.RaisePropertyChanged(nameof(Columns));
		}

		var normalizedSort = NormalizeSortForPath(_activeTab.Sort, path, targetColumns);
		if (_activeTab.Sort != normalizedSort)
		{
			_activeTab.Sort = normalizedSort;
			RaiseActiveSortChanged();
		}
	}

	private void SetActiveTabReference(PaneTabViewModel tab, string? targetPath = null, bool resortCurrentEntries = false)
	{
		foreach (var existing in Tabs)
		{
			existing.IsActive = ReferenceEquals(existing, tab);
		}

		_activeTab = tab;
		if (tab.ViewMode.IsThumbnailMode())
		{
			_preferredThumbnailMode = tab.ViewMode;
		}
		ThumbnailLoader.ResetListing();
		if (tab.SavedListingMode != PaneListingMode.InlineSearch
			|| (tab.SavedSearchSnapshot is null && tab.SavedSearchSpec is null))
		{
			SyncColumnsAndSortForPath(targetPath ?? tab.Path);
		}
		this.RaisePropertyChanged(nameof(ActiveTab));
		this.RaisePropertyChanged(nameof(ActiveTabIndex));
		RaiseActiveSortChanged();
		RaiseViewModeChanged();
		if (resortCurrentEntries && _allEntries.Count > 0)
		{
			RefreshSortedEntries();
		}
		RefreshNavigationState();
	}

	private void RaiseActiveSortChanged()
	{
		this.RaisePropertyChanged(nameof(ActiveSort));
		this.RaisePropertyChanged(nameof(SortColumnId));
		this.RaisePropertyChanged(nameof(SortDirection));
		this.RaisePropertyChanged(nameof(ActiveSortLabel));
		this.RaisePropertyChanged(nameof(ActiveSortDirectionGlyph));
		this.RaisePropertyChanged(nameof(HasActiveSortDirection));
	}

	private void RaiseViewModeChanged()
	{
		this.RaisePropertyChanged(nameof(ViewMode));
		this.RaisePropertyChanged(nameof(ThumbnailSize));
		this.RaisePropertyChanged(nameof(IsDetailsView));
		this.RaisePropertyChanged(nameof(IsThumbnailView));
		this.RaisePropertyChanged(nameof(IsThumbnailBelow));
		this.RaisePropertyChanged(nameof(IsThumbnailOverlay));
		this.RaisePropertyChanged(nameof(IsSize64));
		this.RaisePropertyChanged(nameof(IsSize128));
		this.RaisePropertyChanged(nameof(IsSize256));
		this.RaisePropertyChanged(nameof(IsSize512));
		RaiseThumbnailStatusChanged();
	}

	private void RaiseThumbnailStatusChanged()
	{
		_thumbnailProgress = ThumbnailLoader.GetProgressSnapshot();
		this.RaisePropertyChanged(nameof(IsThumbnailUnavailable));
		this.RaisePropertyChanged(nameof(IsThumbnailLoading));
		this.RaisePropertyChanged(nameof(ThumbnailProgressValue));
		this.RaisePropertyChanged(nameof(ThumbnailProgressText));
		this.RaisePropertyChanged(nameof(ThumbnailStatusText));
		this.RaisePropertyChanged(nameof(ThumbnailStatusToolTip));
		this.RaisePropertyChanged(nameof(HasThumbnailStatus));
	}

	public void SetViewMode(PaneViewMode mode)
	{
		if (IsInlineSearchMode && mode != PaneViewMode.Details)
		{
			if (_activeTab.ViewMode != PaneViewMode.Details)
			{
				_activeTab.ViewMode = PaneViewMode.Details;
				ThumbnailLoader.ResetListing();
				RaiseViewModeChanged();
			}
			RequestFocus();
			return;
		}

		if (mode.IsThumbnailMode())
		{
			_preferredThumbnailMode = mode;
		}

		if (_activeTab.ViewMode == mode)
		{
			RequestFocus();
			return;
		}

		_activeTab.ViewMode = mode;
		ThumbnailLoader.ResetListing();
		RaiseViewModeChanged();
		RequestFocus();
		NotifyTabsStateChanged();
	}

	public void SetThumbnailSize(int size)
	{
		var quantized = PaneViewModeCodec.QuantizeThumbnailSize(size);
		if (!IsThumbnailView && !IsInlineSearchMode)
		{
			_activeTab.ViewMode = _preferredThumbnailMode;
		}

		if (_activeTab.ThumbnailSize == quantized)
		{
			RaiseViewModeChanged();
			RequestFocus();
			return;
		}

		_activeTab.ThumbnailSize = quantized;
		ThumbnailLoader.ResetListing();
		RaiseViewModeChanged();
		RequestFocus();
		NotifyTabsStateChanged();
	}

	public void StepThumbnailSize(int delta) =>
		SetThumbnailSize(PaneViewModeCodec.StepThumbnailSize(_activeTab.ThumbnailSize, delta));

	public void ToggleViewMode()
	{
		if (IsInlineSearchMode)
		{
			return;
		}

		SetViewMode(IsThumbnailView ? PaneViewMode.Details : _preferredThumbnailMode);
	}

	public void ToggleThumbnailOverlay() =>
		SetViewMode(ViewMode == PaneViewMode.ThumbnailsOverlay ? PaneViewMode.Thumbnails : PaneViewMode.ThumbnailsOverlay);

	public void ResetThumbnails()
	{
		ThumbnailLoader.ResetListing();
		NotifyThumbnailsUpdated();
	}

	private void ToggleCurrentSortDirection()
	{
		if (!ActiveSort.IsSorted)
		{
			ToggleSort(FileColumnIds.Name);
			return;
		}

		ToggleSort(ActiveSort.ColumnId);
	}

	private void NotifyThumbnailsUpdated()
	{
		if (Application.Current is null)
		{
			RaiseThumbnailStatusChanged();
			ThumbnailsUpdated?.Invoke(this, EventArgs.Empty);
			return;
		}

		if (Interlocked.Exchange(ref _thumbnailNotifyScheduled, 1) == 0)
		{
			Dispatcher.UIThread.Post(() =>
			{
				Interlocked.Exchange(ref _thumbnailNotifyScheduled, 0);
				RaiseThumbnailStatusChanged();
				ThumbnailsUpdated?.Invoke(this, EventArgs.Empty);
			}, DispatcherPriority.Render);
		}
	}

	/// <summary>
	/// Replaces the visible columns for this pane and re-sorts/re-renders the listing.
	/// </summary>
	public void SetColumns(IReadOnlyList<FileColumnDefinition> columns)
	{
		ArgumentNullException.ThrowIfNull(columns);
		if (columns.Count == 0)
		{
			throw new ArgumentException("At least one column definition is required.", nameof(columns));
		}

		var next = columns.ToList();
		if (!IsComputerRoot && !IsInlineSearchMode)
		{
			_directoryColumns = next;
		}
		_columns = next;
		this.RaisePropertyChanged(nameof(Columns));
		RefreshSortedEntries();
		ApplyFilter();
		RequestFocus();
	}

	/// <summary>
	/// Sorts the active tab by <paramref name="columnId"/>, toggling direction if that column is
	/// already active, and schedules persistence for the tab.
	/// </summary>
	public void ToggleSort(string columnId)
	{
		if (string.IsNullOrWhiteSpace(columnId))
		{
			return;
		}

		var column = _columns.FirstOrDefault(c => string.Equals(c.Id, columnId, StringComparison.OrdinalIgnoreCase))
			?? FileColumns.FindBuiltIn(columnId);
		if (column is null || !IsSortSupportedForCurrentMode(column.Id, CurrentPath, _columns))
		{
			return;
		}

		var current = _activeTab.Sort;
		var next = current.IsSorted && string.Equals(current.ColumnId, column.Id, StringComparison.OrdinalIgnoreCase)
			? new TabSortSpec(column.Id, current.Direction == SortDirection.Ascending ? SortDirection.Descending : SortDirection.Ascending)
			: new TabSortSpec(column.Id, column.DefaultSortDirection);

		SetSort(next);
	}

	/// <summary>Applies an explicit <see cref="TabSortSpec"/> to the currently active tab.</summary>
	public void SetSort(TabSortSpec sort)
	{
		ArgumentNullException.ThrowIfNull(sort);
		var effectiveSort = IsInlineSearchMode
			? (sort.IsSorted && IsSortSupportedForCurrentMode(sort.ColumnId, CurrentPath, _columns) ? sort : TabSortSpec.None)
			: NormalizeSortForPath(sort, CurrentPath, _columns);
		if (_activeTab.Sort == effectiveSort)
		{
			RequestFocus();
			return;
		}

		_activeTab.Sort = effectiveSort;
		RaiseActiveSortChanged();
		RefreshSortedEntries();
		ApplyFilter();
		RequestFocus();
		NotifyTabsStateChanged();
	}

	private void NotifyTabsStateChanged() => TabsStateChanged?.Invoke(this, EventArgs.Empty);

	private void SaveActiveTabState()
	{
		_activeTab.SavedFilter = Filter;
		_activeTab.SavedListingMode = ListingMode;
		if (IsInlineSearchMode)
		{
			_activeTab.SavedSearchSpec = SearchContext.ActiveSpec;
			_tabSearchIsCached.AddOrUpdate(_activeTab, new SearchCachedBox(SearchContext.IsCachedSnapshot));
			if (SearchContext.ActiveSpec is { } spec)
			{
				_activeTab.SavedSearchSnapshot = Search.BuildSnapshot(spec, _allEntries, SearchContext.Stats);
			}
			_activeTab.Path = GetTabOriginPath(_activeTab);
		}
		else
		{
			_activeTab.SavedSearchSpec = null;
			_activeTab.SavedSearchSnapshot = null;
			if (!string.IsNullOrEmpty(CurrentPath))
			{
				CaptureCurrentViewState();
				_activeTab.Path = CurrentPath;
			}
		}
	}

	/// <summary>
	/// Opens a new tab at <paramref name="path"/> (or the active tab's current directory when null),
	/// switches to it, and refreshes its listing.
	/// </summary>
	public PaneTabViewModel OpenNewTab(string? path = null)
	{
		CancelEditPath();
		var targetPath = !string.IsNullOrWhiteSpace(path)
			? path
			: (!string.IsNullOrEmpty(CurrentPath) ? CurrentPath : _activeTab.Path);

		SaveActiveTabState();
		CancelPendingInlineSearchDebounce();
		SearchBar.ClosePopups();
		if (IsInlineSearchMode)
		{
			NotifyInlineSearchInputLostFocus();
		}
		Search.CancelAndInvalidateSearch();
		SearchContext.Reset();
		BeginSuppressWatcherUpdates();
		try
		{
			ListingMode = PaneListingMode.Directory;

			var targetColumns = GetColumnsForPath(targetPath);
			var sourceSort = _preSearchSorts.TryGetValue(_activeTab, out var preSortBox) ? preSortBox : _activeTab.Sort;
			var initialSort = NormalizeSortForPath(sourceSort, targetPath, targetColumns);
			var newViewMode = _preSearchViewModes.TryGetValue(_activeTab, out var preBox) ? preBox.Mode : _activeTab.ViewMode;
			var tab = CreateTab(targetPath, initialSort, viewMode: newViewMode, thumbnailSize: _activeTab.ThumbnailSize);
			Tabs.Add(tab);
			UpdateTabClosable();
			SetActiveTabReference(tab, targetPath, resortCurrentEntries: false);

			ClearPendingFilterOnLoad();
			Filter = string.Empty;

			if (!string.IsNullOrEmpty(targetPath))
			{
				CurrentPath = targetPath;
				_ = TryNavigateTo(targetPath, fallbackToDefaultOnFailure: true);
			}
			else
			{
				CancelActiveNavigationForEmptyPath();
			}

			RequestFocus();
			NotifyTabsStateChanged();
			return tab;
		}
		finally
		{
			EndSuppressWatcherUpdates();
		}
	}

	/// <summary>Closes <paramref name="tab"/> unless it is pinned or the last remaining tab in the pane.</summary>
	public bool CloseTab(PaneTabViewModel tab)
	{
		if (!CanCloseTab(tab))
		{
			return false;
		}

		CancelEditPath();
		var index = Tabs.IndexOf(tab);
		var wasActive = ReferenceEquals(tab, _activeTab);
		RecordClosedTab(tab, index);
		Tabs.RemoveAt(index);
		UpdateTabClosable();

		if (wasActive)
		{
			var nextTab = Tabs[Math.Min(index, Tabs.Count - 1)];
			ActivateTabAndNavigate(nextTab, nextTab.Path);
		}
		else
		{
			this.RaisePropertyChanged(nameof(ActiveTabIndex));
			this.RaisePropertyChanged(nameof(CanMoveActiveTabLeft));
			this.RaisePropertyChanged(nameof(CanMoveActiveTabRight));
		}

		RequestFocus();
		NotifyTabsStateChanged();
		return true;
	}

	public PaneTabViewModel DuplicateTab(PaneTabViewModel? tab = null)
	{
		CancelEditPath();
		var source = tab is not null && Tabs.Contains(tab) ? tab : _activeTab;
		SaveActiveTabState();

		var targetPath = GetTabOriginPath(source);
		var sourceIndex = Tabs.IndexOf(source);
		var insertIndex = Math.Max(sourceIndex >= 0 ? sourceIndex + 1 : Tabs.Count, CountPinnedTabs());
		var sourceIsSearch = ReferenceEquals(source, _activeTab)
			? IsInlineSearchMode
			: source.SavedListingMode == PaneListingMode.InlineSearch;
		var sourceViewMode = _preSearchViewModes.TryGetValue(source, out var preBox) ? preBox.Mode : source.ViewMode;
		var sourcePreSort = _preSearchSorts.TryGetValue(source, out var preSortBox) ? preSortBox : source.Sort;
		var initialSort = sourceIsSearch
			? source.Sort
			: NormalizeSortForPath(source.Sort, targetPath, GetColumnsForPath(targetPath));

		var copy = CreateTab(
			targetPath,
			initialSort,
			viewMode: sourceViewMode,
			thumbnailSize: source.ThumbnailSize);
		copy.SavedFilter = ReferenceEquals(source, _activeTab) ? Filter : source.SavedFilter;

		if (sourceIsSearch)
		{
			var spec = ReferenceEquals(source, _activeTab) ? SearchContext.ActiveSpec : source.SavedSearchSpec;
			var snap = ReferenceEquals(source, _activeTab)
				? (spec is not null ? Search.BuildSnapshot(spec, _allEntries, SearchContext.Stats) : null)
				: source.SavedSearchSnapshot;
			if (spec is not null)
			{
				_tabOriginPaths.AddOrUpdate(copy, targetPath);
				_preSearchSorts.AddOrUpdate(copy, NormalizeSortForPath(sourcePreSort, targetPath, GetColumnsForPath(targetPath)));
				if (sourceViewMode != PaneViewMode.Details)
				{
					_preSearchViewModes.AddOrUpdate(copy, new PreSearchViewModeBox(sourceViewMode));
					copy.ViewMode = PaneViewMode.Details;
				}
				copy.SavedListingMode = PaneListingMode.InlineSearch;
				copy.SavedSearchSpec = spec;
				copy.SavedSearchSnapshot = snap;
				_tabSearchIsCached.AddOrUpdate(copy, new SearchCachedBox(_tabSearchIsCached.TryGetValue(source, out var cachedBox) && cachedBox.IsCached));
				copy.RecordSearchVisit(spec, snap);
			}
		}

		Tabs.Insert(insertIndex, copy);
		UpdateTabClosable();
		ActivateTabAndNavigate(copy, targetPath);

		RequestFocus();
		NotifyTabsStateChanged();
		return copy;
	}

	public void CloseOtherTabs(PaneTabViewModel? tab = null)
	{
		if (!CanCloseOtherTabs(tab))
		{
			return;
		}

		var keep = tab is not null && Tabs.Contains(tab) ? tab : _activeTab;
		CancelEditPath();

		var toClose = new List<(PaneTabViewModel Tab, int Index)>();
		for (var i = 0; i < Tabs.Count; i++)
		{
			var candidate = Tabs[i];
			if (!ReferenceEquals(candidate, keep) && !candidate.IsPinned)
			{
				toClose.Add((candidate, i));
			}
		}

		var activeClosed = false;
		foreach (var (candidate, originalIndex) in toClose)
		{
			if (ReferenceEquals(candidate, _activeTab))
			{
				activeClosed = true;
			}
			RecordClosedTab(candidate, originalIndex);
		}

		for (var i = toClose.Count - 1; i >= 0; i--)
		{
			Tabs.Remove(toClose[i].Tab);
		}

		UpdateTabClosable();
		if (activeClosed)
		{
			ActivateTabAndNavigate(keep, keep.Path);
		}
		else
		{
			this.RaisePropertyChanged(nameof(ActiveTabIndex));
			this.RaisePropertyChanged(nameof(CanMoveActiveTabLeft));
			this.RaisePropertyChanged(nameof(CanMoveActiveTabRight));
		}

		RequestFocus();
		NotifyTabsStateChanged();
	}

	public bool CanCloseTabsToRight(PaneTabViewModel? tab)
	{
		var target = tab is not null && Tabs.Contains(tab) ? tab : _activeTab;
		var index = Tabs.IndexOf(target);
		if (index < 0 || index >= Tabs.Count - 1)
		{
			return false;
		}

		for (var i = index + 1; i < Tabs.Count; i++)
		{
			if (!Tabs[i].IsPinned)
			{
				return true;
			}
		}

		return false;
	}

	public void CloseTabsToRight(PaneTabViewModel? tab = null)
	{
		var target = tab is not null && Tabs.Contains(tab) ? tab : _activeTab;
		var index = Tabs.IndexOf(target);
		if (!CanCloseTabsToRight(target))
		{
			return;
		}

		CancelEditPath();
		var activeClosed = false;
		var toClose = new List<(PaneTabViewModel Tab, int Index)>();
		for (var i = index + 1; i < Tabs.Count; i++)
		{
			var candidate = Tabs[i];
			if (!candidate.IsPinned)
			{
				toClose.Add((candidate, i));
				if (ReferenceEquals(candidate, _activeTab))
				{
					activeClosed = true;
				}
			}
		}

		foreach (var (candidate, originalIndex) in toClose)
		{
			RecordClosedTab(candidate, originalIndex);
		}

		for (var i = toClose.Count - 1; i >= 0; i--)
		{
			Tabs.Remove(toClose[i].Tab);
		}

		UpdateTabClosable();
		if (activeClosed)
		{
			ActivateTabAndNavigate(target, target.Path);
		}
		else
		{
			this.RaisePropertyChanged(nameof(ActiveTabIndex));
			this.RaisePropertyChanged(nameof(CanMoveActiveTabLeft));
			this.RaisePropertyChanged(nameof(CanMoveActiveTabRight));
		}

		RequestFocus();
		NotifyTabsStateChanged();
	}

	private void ActivateTabAndNavigate(PaneTabViewModel tab, string? targetPath)
	{
		DisposeDirectoryWatcher();
		CancelPendingInlineSearchDebounce();
		SearchBar.ClosePopups();
		if (tab.SavedListingMode == PaneListingMode.InlineSearch
			&& (tab.SavedSearchSnapshot is not null || tab.SavedSearchSpec is not null))
		{
			CancelActiveNavigationForEmptyPath();
			Search.CancelAndInvalidateSearch();
			SetActiveTabReference(tab, tab.SavedSearchSpec?.RootPath ?? targetPath, resortCurrentEntries: false);
			if (tab.SavedSearchSnapshot is { } snap)
			{
				var wasCached = _tabSearchIsCached.TryGetValue(tab, out var cachedBox) && cachedBox.IsCached;
				RestoreInlineSearchSnapshot(snap, isCachedSnapshot: wasCached);
				if (!string.IsNullOrEmpty(tab.SavedFilter))
				{
					Filter = tab.SavedFilter;
				}
			}
			else if (tab.SavedSearchSpec is { } spec)
			{
				_ = StartInlineSearchAsync(spec, recordHistory: false);
			}
			return;
		}

		BeginSuppressWatcherUpdates();
		try
		{
			if (IsInlineSearchMode)
			{
				NotifyInlineSearchInputLostFocus();
				Search.CancelAndInvalidateSearch();
				SearchContext.Reset();
				_collapsedSearchResultPaths.Clear();
				_prunedSearchRoots.Clear();
				ListingMode = PaneListingMode.Directory;
			}

			SetActiveTabReference(tab, targetPath, resortCurrentEntries: false);
			SetPendingFilterOnLoad(tab.SavedFilter);
			Filter = tab.SavedFilter;
			if (!string.IsNullOrEmpty(targetPath))
			{
				CurrentPath = targetPath;
				PendingViewStateRestore? restore = null;
				if (tab.TryGetViewState(targetPath, out var saved))
				{
					var hasSavedFilter = !string.IsNullOrEmpty(tab.SavedFilter);
					restore = new PendingViewStateRestore(
						CursorFullPath: saved.CursorFullPath,
						CursorName: saved.CursorName,
						FallbackCursorFullPath: null,
						FallbackCursorName: null,
						MarkedFullPaths: saved.MarkedFullPaths,
						ScrollState: hasSavedFilter ? null : saved,
						EnsureCursorVisible: hasSavedFilter);
				}

				_ = TryNavigateTo(targetPath, fallbackToDefaultOnFailure: true, recordHistory: false, viewStateRestore: restore);
			}
			else
			{
				ClearPendingFilterOnLoad();
				CancelActiveNavigationForEmptyPath();
			}
		}
		finally
		{
			EndSuppressWatcherUpdates();
		}
	}

	public bool CloseActiveTab() => CloseTab(_activeTab);

	/// <summary>Switches to <paramref name="tab"/>, preserving the outgoing tab's filter, search state, and path.</summary>
	public void SelectTab(PaneTabViewModel tab)
	{
		CancelEditPath();
		if (!Tabs.Contains(tab))
		{
			return;
		}

		if (ReferenceEquals(tab, _activeTab))
		{
			RequestFocus();
			return;
		}

		SaveActiveTabState();
		ActivateTabAndNavigate(tab, tab.Path);

		RequestFocus();
		NotifyTabsStateChanged();
	}

	public void SelectNextTab()
	{
		if (Tabs.Count <= 1)
		{
			return;
		}

		SelectTab(Tabs[(ActiveTabIndex + 1) % Tabs.Count]);
	}

	public void SelectPreviousTab()
	{
		if (Tabs.Count <= 1)
		{
			return;
		}

		SelectTab(Tabs[(ActiveTabIndex - 1 + Tabs.Count) % Tabs.Count]);
	}

	/// <summary>Reorders a tab within its pinned or unpinned zone.</summary>
	public bool MoveTab(int fromIndex, int toIndex)
	{
		if (fromIndex < 0 || fromIndex >= Tabs.Count || toIndex < 0 || toIndex >= Tabs.Count || fromIndex == toIndex)
		{
			return false;
		}

		if (Tabs[fromIndex].IsPinned != Tabs[toIndex].IsPinned)
		{
			return false;
		}

		Tabs.Move(fromIndex, toIndex);
		this.RaisePropertyChanged(nameof(ActiveTabIndex));
		this.RaisePropertyChanged(nameof(CanMoveActiveTabLeft));
		this.RaisePropertyChanged(nameof(CanMoveActiveTabRight));
		RequestFocus();
		NotifyTabsStateChanged();
		return true;
	}

	public bool MoveActiveTabLeft() => MoveTab(ActiveTabIndex, ActiveTabIndex - 1);

	public bool MoveActiveTabRight() => MoveTab(ActiveTabIndex, ActiveTabIndex + 1);

	/// <summary>Restores a previously persisted list of tabs, falling back to default init if empty.</summary>
	public async Task RestoreTabsAsync(IReadOnlyList<SavedTab> savedTabs)
	{
		var validRaw = savedTabs.Where(t => !string.IsNullOrWhiteSpace(t.Path)).ToList();
		if (validRaw.Count == 0)
		{
			await InitializeAsync();
			return;
		}

		// Stable partition so pinned tabs always precede unpinned tabs even if DB rows were reordered.
		var valid = validRaw.Where(t => t.IsPinned).Concat(validRaw.Where(t => !t.IsPinned)).ToList();
		var activeIndex = valid.FindIndex(t => t.IsActive);
		if (activeIndex < 0)
		{
			activeIndex = 0;
		}

		Tabs.Clear();
		for (var i = 0; i < valid.Count; i++)
		{
			var item = valid[i];
			var itemColumns = GetColumnsForPath(item.Path);
			var itemSort = NormalizeSortForPath(
				TabSortSpec.FromPersisted(item.SortColumn, item.SortDescending),
				item.Path,
				itemColumns);
			Tabs.Add(CreateTab(
				item.Path,
				itemSort,
				initialIsActive: i == activeIndex,
				viewMode: item.ViewMode,
				thumbnailSize: item.ThumbnailSize,
				initialIsPinned: item.IsPinned));
		}

		UpdateTabClosable();
		SetActiveTabReference(Tabs[activeIndex], Tabs[activeIndex].Path, resortCurrentEntries: false);
		ClearPendingFilterOnLoad();
		Filter = string.Empty;
		CurrentPath = _activeTab.Path;

		await TryNavigateTo(_activeTab.Path, fallbackToDefaultOnFailure: true);
	}

	/// <summary>Captures an ordered, immutable snapshot of this pane's tabs for persistence.</summary>
	public IReadOnlyList<SavedTab> CaptureTabsSnapshot()
	{
		var snapshot = new List<SavedTab>(Tabs.Count);
		foreach (var tab in Tabs)
		{
			var isActive = ReferenceEquals(tab, _activeTab);
			var path = GetTabOriginPath(tab);
			var persistedViewMode = _preSearchViewModes.TryGetValue(tab, out var preBox)
				? preBox.Mode
				: tab.ViewMode;
			var rawSort = _preSearchSorts.TryGetValue(tab, out var preSortBox)
				? preSortBox
				: tab.Sort;
			var persistedSort = NormalizeSortForPath(rawSort, path, GetColumnsForPath(path));
			if (!string.IsNullOrWhiteSpace(path))
			{
				snapshot.Add(new SavedTab(
					path,
					isActive,
					persistedSort.ColumnId,
					persistedSort.Direction == SortDirection.Descending,
					persistedViewMode,
					tab.ThumbnailSize,
					tab.IsPinned));
			}
		}

		if (snapshot.Count > 0 && !snapshot.Any(t => t.IsActive))
		{
			snapshot[0] = snapshot[0] with { IsActive = true };
		}

		return snapshot;
	}

	internal sealed record PaneSwapState(
		List<PaneTabViewModel> Tabs,
		PaneTabViewModel ActiveTab,
		List<ClosedTabSnapshot> ClosedTabs,
		Dictionary<PaneTabViewModel, string> TabOriginPaths,
		Dictionary<PaneTabViewModel, PaneViewMode> PreSearchViewModes,
		Dictionary<PaneTabViewModel, TabSortSpec> PreSearchSorts,
		Dictionary<PaneTabViewModel, bool> TabSearchIsCached,
		PaneViewMode PreferredThumbnailMode,
		IReadOnlyList<FileColumnDefinition> DirectoryColumns,
		IReadOnlyList<FileColumnDefinition> Columns,
		string CurrentPath,
		string? ParentPath,
		string Filter,
		PaneListingMode ListingMode,
		PaneSearchSpec? SearchSpec,
		bool SearchWasSearching,
		bool SearchPendingRecordHistory,
		bool SearchIsGrouped,
		bool SearchIsCached,
		string SearchStatusSummary,
		IReadOnlyList<CrabCommander.Common.Search.SearchValidationError> SearchValidationErrors,
		CrabCommander.Common.Search.SearchProgressStats? SearchStats,
		long SearchElapsedMs,
		string SearchEngineUsed,
		string SearchFallbackReason,
		Dictionary<SearchResultFileViewModel, int> SearchRankScores,
		List<string> CollapsedSearchResultPaths,
		List<string> PrunedSearchRoots,
		List<FileViewModel> AllEntries,
		string EmptyMessage,
		string ErrorMessage,
		bool IsPathEditError,
		DirectoryViewState? SavedViewState,
		PendingNavigationRequest? PendingNavigation,
		string? PendingFilterOnLoad,
		bool WasInitializing);

	internal PaneSwapState CaptureSwapState()
	{
		CancelEditPath(focusFileList: false);
		SaveActiveTabState();

		PendingNavigationRequest? pendingNavigation;
		bool wasInitializing;
		lock (_navigationSync)
		{
			pendingNavigation = _activeNavigationRequest;
			wasInitializing = _initializingGeneration is not null;
		}
		var pendingFilterOnLoad = pendingNavigation is not null ? _pendingFilterOnLoad : null;

		var searchPendingRecordHistory = IsInlineSearchMode && pendingNavigation is null && !wasInitializing && _hasPendingInlineSearchDebounce;
		var wasSearching = IsInlineSearchMode && pendingNavigation is null && !wasInitializing && (SearchContext.IsSearching || _hasPendingInlineSearchDebounce);

		CancelPendingInlineSearchDebounce();
		SearchBar.ClosePopups();

		var searchRankScores = new Dictionary<SearchResultFileViewModel, int>();
		foreach (var entry in _allEntries)
		{
			if (entry is SearchResultFileViewModel sr)
			{
				var score = Search.GetRankScore(sr);
				if (score != 0)
				{
					searchRankScores[sr] = score;
					Search.RemoveRankScore(sr);
				}
			}
		}

		var searchSpec = SearchContext.ActiveSpec;
		var searchIsGrouped = SearchContext.IsGrouped;
		var searchIsCached = SearchContext.IsCachedSnapshot;
		var searchStatusSummary = SearchContext.StatusSummaryText;
		var searchValidationErrors = SearchContext.ValidationErrors;
		var searchStats = SearchContext.Stats;
		var searchElapsedMs = SearchContext.ElapsedMs;
		var searchEngineUsed = SearchContext.EngineUsed;
		var searchFallbackReason = SearchContext.FallbackReason;

		var tabOriginPaths = new Dictionary<PaneTabViewModel, string>();
		var preSearchViewModes = new Dictionary<PaneTabViewModel, PaneViewMode>();
		var preSearchSorts = new Dictionary<PaneTabViewModel, TabSortSpec>();
		var tabSearchIsCached = new Dictionary<PaneTabViewModel, bool>();

		foreach (var tab in Tabs)
		{
			if (_tabOriginPaths.TryGetValue(tab, out var origin))
			{
				tabOriginPaths[tab] = origin;
			}
			if (_preSearchViewModes.TryGetValue(tab, out var modeBox))
			{
				preSearchViewModes[tab] = modeBox.Mode;
			}
			if (_preSearchSorts.TryGetValue(tab, out var sort))
			{
				preSearchSorts[tab] = sort;
			}
			if (_tabSearchIsCached.TryGetValue(tab, out var cachedBox))
			{
				tabSearchIsCached[tab] = cachedBox.IsCached;
			}
		}

		DirectoryViewState? savedViewState = null;
		if (!IsInlineSearchMode && !string.IsNullOrWhiteSpace(CurrentPath))
		{
			_activeTab.TryGetViewState(CurrentPath, out savedViewState);
		}
		else if (IsInlineSearchMode && pendingNavigation is null && !wasInitializing && !wasSearching && _allEntries.Count > 0)
		{
			var (cursorFullPath, cursorName, markedPaths) = ReadLiveCursorAndMarkedPaths();
			var scrollOffsetY = ReadLiveScrollOffsetY();
			savedViewState = new DirectoryViewState(
				scrollOffsetY,
				cursorFullPath,
				cursorName,
				markedPaths,
				ViewMode,
				ThumbnailSize,
				ActiveSort,
				HasScrollOffset: !HasFilter);
		}

		var state = new PaneSwapState(
			Tabs.ToList(),
			_activeTab,
			_closedTabs.ToList(),
			tabOriginPaths,
			preSearchViewModes,
			preSearchSorts,
			tabSearchIsCached,
			_preferredThumbnailMode,
			_directoryColumns,
			_columns,
			CurrentPath,
			_parentPath,
			Filter,
			ListingMode,
			searchSpec,
			wasSearching,
			searchPendingRecordHistory,
			searchIsGrouped,
			searchIsCached,
			searchStatusSummary,
			searchValidationErrors,
			searchStats,
			searchElapsedMs,
			searchEngineUsed,
			searchFallbackReason,
			searchRankScores,
			_collapsedSearchResultPaths.ToList(),
			_prunedSearchRoots.ToList(),
			_allEntries.ToList(),
			EmptyMessage,
			ErrorMessage,
			_isPathEditError,
			savedViewState,
			pendingNavigation,
			pendingFilterOnLoad,
			wasInitializing);

		if (IsInlineSearchMode)
		{
			Search.CancelAndInvalidateSearch();
			NotifyInlineSearchInputLostFocus();
		}

		CancelActiveNavigationForEmptyPath();
		return state;
	}

	internal void ApplySwapState(PaneSwapState state)
	{
		ArgumentNullException.ThrowIfNull(state);

		DisposeDirectoryWatcher();
		CancelPendingInlineSearchDebounce();
		SearchBar.ClosePopups();
		Search.CancelAndInvalidateSearch();

		// Clear old per-tab metadata entries before inserting incoming ones.
		foreach (var oldTab in Tabs)
		{
			_tabOriginPaths.Remove(oldTab);
			_preSearchViewModes.Remove(oldTab);
			_preSearchSorts.Remove(oldTab);
			_tabSearchIsCached.Remove(oldTab);
		}

		Tabs.Clear();
		foreach (var tab in state.Tabs)
		{
			tab.RebindHandlers(SelectTab, t => _ = CloseTab(t));
			tab.IsActive = ReferenceEquals(tab, state.ActiveTab);
			Tabs.Add(tab);
		}

		foreach (var (tab, origin) in state.TabOriginPaths)
		{
			_tabOriginPaths.AddOrUpdate(tab, origin);
		}
		foreach (var (tab, mode) in state.PreSearchViewModes)
		{
			_preSearchViewModes.AddOrUpdate(tab, new PreSearchViewModeBox(mode));
		}
		foreach (var (tab, sort) in state.PreSearchSorts)
		{
			_preSearchSorts.AddOrUpdate(tab, sort);
		}
		foreach (var (tab, isCached) in state.TabSearchIsCached)
		{
			_tabSearchIsCached.AddOrUpdate(tab, new SearchCachedBox(isCached));
		}

		_closedTabs.Clear();
		_closedTabs.AddRange(state.ClosedTabs);
		_activeTab = state.ActiveTab;
		_preferredThumbnailMode = state.PreferredThumbnailMode;
		_directoryColumns = state.DirectoryColumns;
		_columns = state.Columns;
		_parentPath = state.ParentPath;
		ClearPendingFilterOnLoad();
		_isPathEditError = state.IsPathEditError;

		_collapsedSearchResultPaths.Clear();
		foreach (var p in state.CollapsedSearchResultPaths)
		{
			_collapsedSearchResultPaths.Add(p);
		}

		_prunedSearchRoots.Clear();
		_prunedSearchRoots.AddRange(state.PrunedSearchRoots);

		BeginSuppressWatcherUpdates();
		try
		{
			ListingMode = state.ListingMode;
			if (state.ListingMode == PaneListingMode.InlineSearch)
			{
				SearchContext.ActiveSpec = state.SearchSpec;
				SearchContext.IsGrouped = state.SearchIsGrouped;
				SearchContext.IsCachedSnapshot = state.SearchIsCached;
				SearchContext.Stats = state.SearchStats;
				SearchContext.ElapsedMs = state.SearchElapsedMs;
				SearchContext.EngineUsed = state.SearchEngineUsed;
				SearchContext.FallbackReason = state.SearchFallbackReason;
				SearchContext.ValidationErrors = state.SearchValidationErrors;
				SearchContext.StatusSummaryText = state.SearchStatusSummary;
				SearchContext.IsSearching = false;
			}
			else
			{
				SearchContext.Reset();
			}

			foreach (var entry in state.AllEntries)
			{
				entry.RebindActivated(_activateEntryCommand);
			}
			foreach (var (sr, score) in state.SearchRankScores)
			{
				Search.RecordRankScore(sr, score);
			}

			_allEntries = state.AllEntries;
			CurrentPath = state.CurrentPath;
			_filter = state.Filter;
			_filterVersion++;
			this.RaisePropertyChanged(nameof(Filter));
			this.RaisePropertyChanged(nameof(HasFilter));
			this.RaisePropertyChanged(nameof(Columns));

			ThumbnailLoader.ResetListing();
			RaiseThumbnailStatusChanged();
			UpdateTabClosable();
			this.RaisePropertyChanged(nameof(ActiveTab));
			this.RaisePropertyChanged(nameof(ActiveTabIndex));
			this.RaisePropertyChanged(nameof(ClosedTabCount));
			RaiseActiveSortChanged();
			RaiseViewModeChanged();

			RefreshSortedEntries();
			RecomputeUnfilteredCounts();
			ApplyFilter();
			RaiseInlineSearchUiProperties();

			void RestoreSwapStatusAndRefresh()
			{
				ErrorMessage = state.ErrorMessage;
				if (!string.IsNullOrEmpty(state.ErrorMessage))
				{
					EmptyMessage = string.Empty;
				}
				else if (state.AllEntries.Count == 0 && !string.IsNullOrEmpty(state.EmptyMessage))
				{
					EmptyMessage = state.EmptyMessage;
				}

				RefreshNavigationState();
				RefreshVolumeSpace();
			}

			if (state.PendingNavigation is { } pendingNav)
			{
				SetPendingFilterOnLoad(state.PendingFilterOnLoad);
				RestoreSwapStatusAndRefresh();
				_ = TryNavigateTo(
					pendingNav.TargetPath,
					pendingNav.FallbackToDefaultOnFailure,
					pendingNav.RecordHistory,
					pendingNav.HistoryIndexToCommit,
					pendingNav.SelectFullPath,
					pendingNav.SelectName,
					pendingNav.ViewStateRestore);
				return;
			}

			if (state.WasInitializing)
			{
				RestoreSwapStatusAndRefresh();
				Initialize();
				return;
			}

			if (state.SavedViewState is { } saved)
			{
				var hasFilter = !string.IsNullOrEmpty(_filter);
				ApplyPendingViewStateRestoration(new PendingViewStateRestore(
					CursorFullPath: saved.CursorFullPath,
					CursorName: saved.CursorName,
					FallbackCursorFullPath: null,
					FallbackCursorName: null,
					MarkedFullPaths: saved.MarkedFullPaths,
					ScrollState: hasFilter || !saved.HasScrollOffset ? null : saved,
					EnsureCursorVisible: hasFilter));
			}

			RestoreSwapStatusAndRefresh();

			if (state.SearchWasSearching && state.ListingMode == PaneListingMode.InlineSearch && state.SearchSpec is { } activeSpec)
			{
				_ = StartInlineSearchAsync(activeSpec, recordHistory: state.SearchPendingRecordHistory);
			}
		}
		finally
		{
			EndSuppressWatcherUpdates();
		}
	}

	/// <summary>
	/// Points this pane at a client for the server that is up now, and lists where it was. A restarted
	/// server comes up under fresh certificates, so the client this pane was reading through is dead,
	/// and what it was showing came from a server that is gone.
	/// </summary>
	public void Reattach(IFileProvider fileProvider)
	{
		DisposeDirectoryWatcher();
		_fileProvider = fileProvider;
		_lastVolumeSpacePath = null;

		if (IsInlineSearchMode)
		{
			_activeTab.SavedListingMode = PaneListingMode.InlineSearch;
			_activeTab.SavedSearchSpec = SearchContext.ActiveSpec;
			if (SearchContext.IsSearching && SearchContext.ActiveSpec is { } activeSpec)
			{
				_ = StartInlineSearchAsync(activeSpec, recordHistory: false);
			}
			else if (SearchContext.ActiveSpec is { } spec)
			{
				_activeTab.SavedSearchSnapshot ??= Search.BuildSnapshot(spec, _allEntries, SearchContext.Stats);
			}
			return;
		}

		if (string.IsNullOrEmpty(CurrentPath))
		{
			Initialize();
		}
		else
		{
			_ = TryNavigateTo(CurrentPath, recordHistory: false);
		}
	}

	/// <summary>The file list theme this pane paints with; PaneView pushes it into the file list.</summary>
	public FileViewTheme Theme
	{
		get;
		set
		{
			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(Background));
		}
	} = FileViewTheme.Default;

	/// <summary>
	/// The colour behind this pane: the theme's active colour while the pane has focus, its inactive
	/// colour otherwise. PaneView paints it behind the file list, so the pane keeps its colour even
	/// when there is nothing to draw over it - an empty directory, or a filter that matched nothing.
	/// </summary>
	public IBrush Background => Brush.Parse(HasFocus ? Theme.ActiveBackground : Theme.InactiveBackground);

	public void Initialize() => _ = InitializeAsync();

	/// <summary>
	/// Reads where to start, then lists it. The read is awaited and its answer used rather than run
	/// as a continuation whose outcome nobody keeps: a provider that cannot say where to start is a
	/// failure the pane has to report, not a listing that silently never appears.
	/// </summary>
	private async Task InitializeAsync()
	{
		var (generation, ct) = BeginNavigationOperation();
		lock (_navigationSync)
		{
			if (_navigationGeneration == generation)
			{
				_initializingGeneration = generation;
			}
		}
		IsLoading = true;
		StartLoadingDelayTimer(generation, ct, null);

		string path;
		try
		{
			path = await _fileProvider.GetDefaultPath(ct).WaitAsync(ct);
			ct.ThrowIfCancellationRequested();
			if (generation != Volatile.Read(ref _navigationGeneration))
			{
				ClearInitializingGeneration(generation);
				return;
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			ClearInitializingGeneration(generation);
			StopLoadingDelayTimer(generation);
			if (generation == Volatile.Read(ref _navigationGeneration))
			{
				IsDelayedLoadingVisible = false;
				IsLoading = false;
			}
			return;
		}
		catch (Exception e)
		{
			ClearInitializingGeneration(generation);
			StopLoadingDelayTimer(generation);
			if (ct.IsCancellationRequested || generation != Volatile.Read(ref _navigationGeneration))
			{
				return;
			}

			Logger.Error($"Exception calling GetDefaultPath: {e}");
			// Nothing to list and no path to list it from: say so here, where the user is
			// looking, rather than leaving the pane blank as if the directory were empty.
			IsDelayedLoadingVisible = false;
			var summary = $"Could not read the server's default directory. {FailureText.Describe(e)}";
			ShowError(summary);
			await ReportFailure("Read the directory", summary, e, () =>
			{
				Initialize();
				return Task.CompletedTask;
			});
			return;
		}

		var indicatorText = FormatLoadingIndicatorText(path);
		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			LoadingIndicatorText = indicatorText;
		}
		else
		{
			await Dispatcher.UIThread.InvokeAsync(() =>
			{
				if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _navigationGeneration))
				{
					LoadingIndicatorText = indicatorText;
				}
			});
		}

		var promoted = false;
		lock (_navigationSync)
		{
			if (!ct.IsCancellationRequested && _navigationGeneration == generation)
			{
				_initializingGeneration = null;
				_activeNavigationRequest = new PendingNavigationRequest(
					generation,
					path,
					FallbackToDefaultOnFailure: false,
					RecordHistory: true,
					HistoryIndexToCommit: null,
					SelectFullPath: null,
					SelectName: null,
					ViewStateRestore: null);
				promoted = true;
			}
			else if (_initializingGeneration == generation)
			{
				_initializingGeneration = null;
			}
		}

		if (!promoted)
		{
			return;
		}

		var applied = false;
		Action applyPath = () =>
		{
			if (!ct.IsCancellationRequested && generation == Volatile.Read(ref _navigationGeneration))
			{
				_activeTab.Path = path;
				CurrentPath = path;
				applied = true;
			}
		};

		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			applyPath();
		}
		else
		{
			await Dispatcher.UIThread.InvokeAsync(applyPath);
		}

		if (!applied)
		{
			ClearActiveNavigationRequest(generation);
			return;
		}

		await TryNavigateToCoreAsync(
			generation,
			ct,
			path,
			fallbackToDefaultOnFailure: false,
			recordHistory: true,
			historyIndexToCommit: null,
			selectFullPath: null,
			selectName: null);
	}

	internal bool IsMacOsForLaunch { get; set; } = OperatingSystem.IsMacOS();

	internal static bool ShouldNavigateDirectory(FileViewModel item, bool canOpenLocally, bool isMacOs) =>
		item.IsDirectory
		&& (item is ParentDirectoryFileViewModel or DriveFileViewModel
			|| !canOpenLocally
			|| !ShellFileOpener.IsLaunchableBundle(item.FullPath, isDirectory: true, isMacOs));

	internal bool ShouldResetCursorOnActivate(FileViewModel item) =>
		ShouldNavigateDirectory(item, _main.CanOpenFilesLocally, IsMacOsForLaunch);

	private void ActivateEntry(FileViewModel? f)
	{
		Logger.Debug("ActivateEntry...");
		if (f == null)
		{
			Logger.Debug("  Null");
			return;
		}

		if (f is SearchMatchLineFileViewModel matchLine)
		{
			f = matchLine.ParentResult;
		}
		else if (f is SearchMoreMatchesRowViewModel moreMatches)
		{
			f = moreMatches.ParentResult;
		}

		if (ShouldResetCursorOnActivate(f))
		{
			Logger.Debug($"  Navigating to \"{f.FullPath}\"");
			CaptureCurrentViewState();
			ClearPendingFilterOnLoad();
			var restore = f is ParentDirectoryFileViewModel
				? BuildNavigateUpRestore(f.FullPath)
				: null;
			_ = TryNavigateTo(f.FullPath, viewStateRestore: restore);
			return;
		}

		Logger.Debug($"  Opening file \"{f.FullPath}\"");
		_ = OpenFileAsync(f);
	}

	private async Task OpenFileAsync(FileViewModel file)
	{
		if (!_main.CanOpenFilesLocally)
		{
			Logger.Debug($"Cannot open remote or mock file \"{file.FullPath}\" in the local OS shell.");
			await _main.ShowFailureAsync(
				"Cannot open file",
				$"Opening '{file.Name}' in a local application is only supported when browsing local files.",
				errorClass: ErrorClass.Unknown,
				canRetry: false);
			return;
		}

		try
		{
			await _main.ShellFileOpener.OpenAsync(file.FullPath);
		}
		catch (Exception ex)
		{
			Logger.Error($"Could not open \"{file.FullPath}\": {ex}");
			await _main.ShowFailureAsync(
				"Could not open file",
				$"Could not open '{file.Name}'. {FailureText.Describe(ex)}",
				ex.ToString(),
				ErrorCatalog.Classify(ex),
				canRetry: false);
		}
	}

	private sealed record PreparedListing(
		List<FileViewModel> AllEntries,
		IReadOnlyList<FileViewModel> SortedEntries);

	internal sealed record PendingViewStateRestore(
		string? CursorFullPath,
		string? CursorName,
		string? FallbackCursorFullPath,
		string? FallbackCursorName,
		IReadOnlyList<string>? MarkedFullPaths,
		DirectoryViewState? ScrollState,
		bool EnsureCursorVisible = true);

	private void CapturePreSearchState(PaneTabViewModel targetTab, string originPath)
	{
		_tabOriginPaths.AddOrUpdate(targetTab, originPath);
		if (!_preSearchSorts.TryGetValue(targetTab, out _))
		{
			_preSearchSorts.AddOrUpdate(targetTab, targetTab.Sort);
		}
		if (targetTab.Sort.IsSorted)
		{
			targetTab.Sort = TabSortSpec.None;
			RaiseActiveSortChanged();
		}
		if (targetTab.ViewMode != PaneViewMode.Details)
		{
			_preSearchViewModes.AddOrUpdate(targetTab, new PreSearchViewModeBox(targetTab.ViewMode));
			targetTab.ViewMode = PaneViewMode.Details;
			ThumbnailLoader.ResetListing();
			RaiseViewModeChanged();
		}
	}

	private bool IsScrollStateCompatible(DirectoryViewState saved) =>
		saved.HasScrollOffset
		&& saved.ViewMode == ViewMode
		&& saved.ThumbnailSize == ThumbnailSize
		&& saved.Sort == ActiveSort
		&& double.IsFinite(saved.ScrollOffsetY)
		&& saved.ScrollOffsetY >= 0;

	private (string? CursorFullPath, string? CursorName, List<string> MarkedFullPaths) ReadLiveCursorAndMarkedPaths()
	{
		var cursor = CursorItem;
		var cursorFullPath = cursor is ParentDirectoryFileViewModel ? null : cursor?.FullPath;
		var cursorName = cursor is ParentDirectoryFileViewModel ? null : cursor?.Name;

		List<string> markedPaths = [];
		var marked = MarkedItems?.GetItems();
		if (marked is not null)
		{
			foreach (var item in marked)
			{
				if (item is ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
				{
					continue;
				}

				if (!string.IsNullOrWhiteSpace(item.FullPath))
				{
					markedPaths.Add(item.FullPath);
				}
			}
		}

		return (cursorFullPath, cursorName, markedPaths);
	}

	private double ReadLiveScrollOffsetY()
	{
		var rawOffsetY = _selectionController?.GetScrollOffsetY() ?? 0;
		return double.IsFinite(rawOffsetY) && rawOffsetY >= 0 ? rawOffsetY : 0;
	}

	private void CaptureCurrentViewState(bool allowWhileLoading = false)
	{
		if (IsInlineSearchMode || string.IsNullOrWhiteSpace(CurrentPath) || (!allowWhileLoading && IsLoading) || _allEntries.Count == 0)
		{
			return;
		}

		var (cursorFullPath, cursorName, markedPaths) = ReadLiveCursorAndMarkedPaths();
		var scrollOffsetY = ReadLiveScrollOffsetY();
		var hasScrollOffset = true;

		if (HasFilter)
		{
			if (_activeTab.TryGetViewState(CurrentPath, out var existing)
				&& IsScrollStateCompatible(existing))
			{
				scrollOffsetY = existing.ScrollOffsetY;
				hasScrollOffset = true;
			}
			else
			{
				scrollOffsetY = 0;
				hasScrollOffset = false;
			}
		}

		_activeTab.SaveViewState(
			CurrentPath,
			new DirectoryViewState(
				scrollOffsetY,
				cursorFullPath,
				cursorName,
				markedPaths,
				ViewMode,
				ThumbnailSize,
				ActiveSort,
				hasScrollOffset));
	}

	private PendingViewStateRestore? BuildRefreshRestore()
	{
		if (IsInlineSearchMode || string.IsNullOrWhiteSpace(CurrentPath) || IsLoading || _allEntries.Count == 0)
		{
			return null;
		}

		if (!HasFilter)
		{
			CaptureCurrentViewState();
			if (!_activeTab.TryGetViewState(CurrentPath, out var saved))
			{
				return null;
			}

			return new PendingViewStateRestore(
				CursorFullPath: saved.CursorFullPath,
				CursorName: saved.CursorName,
				FallbackCursorFullPath: null,
				FallbackCursorName: null,
				MarkedFullPaths: saved.MarkedFullPaths,
				ScrollState: saved,
				EnsureCursorVisible: false);
		}

		var (cursorFullPath, cursorName, markedPaths) = ReadLiveCursorAndMarkedPaths();
		var hasScrollOffset = _selectionController is not null && !IsLoading;
		var scrollOffsetY = hasScrollOffset ? ReadLiveScrollOffsetY() : 0;
		var ephemeralState = new DirectoryViewState(
			scrollOffsetY,
			cursorFullPath,
			cursorName,
			markedPaths,
			ViewMode,
			ThumbnailSize,
			ActiveSort,
			hasScrollOffset);

		return new PendingViewStateRestore(
			CursorFullPath: cursorFullPath,
			CursorName: cursorName,
			FallbackCursorFullPath: null,
			FallbackCursorName: null,
			MarkedFullPaths: markedPaths,
			ScrollState: ephemeralState,
			EnsureCursorVisible: false);
	}

	private PendingViewStateRestore BuildNavigateUpRestore(string targetParentPath)
	{
		var previousPath = CurrentPath;
		var previousName = FileSystemPath.GetFileName(previousPath);
		_activeTab.TryGetViewState(targetParentPath, out var saved);
		return new PendingViewStateRestore(
			CursorFullPath: previousPath,
			CursorName: previousName,
			FallbackCursorFullPath: saved?.CursorFullPath,
			FallbackCursorName: saved?.CursorName,
			MarkedFullPaths: saved?.MarkedFullPaths,
			ScrollState: saved);
	}

	private PendingViewStateRestore? BuildHistoryRestore(string targetPath)
	{
		_activeTab.TryGetViewState(targetPath, out var saved);
		string? fallbackCursorPath = null;
		string? fallbackCursorName = null;
		if (!string.IsNullOrWhiteSpace(CurrentPath))
		{
			var currentParent = FileSystemPath.GetParentDirectory(CurrentPath);
			if (!string.IsNullOrEmpty(currentParent) && PaneTabViewModel.AreSameViewStatePath(currentParent, targetPath))
			{
				fallbackCursorPath = CurrentPath;
				fallbackCursorName = FileSystemPath.GetFileName(CurrentPath);
			}
		}

		if (saved is null && fallbackCursorPath is null)
		{
			return null;
		}

		return new PendingViewStateRestore(
			CursorFullPath: saved?.CursorFullPath,
			CursorName: saved?.CursorName,
			FallbackCursorFullPath: fallbackCursorPath,
			FallbackCursorName: fallbackCursorName,
			MarkedFullPaths: saved?.MarkedFullPaths,
			ScrollState: saved,
			EnsureCursorVisible: false);
	}

	private (int Generation, CancellationToken Token) BeginNavigationOperation()
	{
		CancellationTokenSource? priorNavCts;
		CancellationTokenSource? priorDelayCts;
		ITimer? priorTimer;
		CancellationTokenSource nextNavCts;
		int generation;

		lock (_navigationSync)
		{
			generation = Interlocked.Increment(ref _navigationGeneration);
			_activeNavigationRequest = null;
			_initializingGeneration = null;
			priorNavCts = _navigationCts;
			priorDelayCts = _loadingDelayCts;
			_loadingDelayCts = null;
			priorTimer = _loadingDelayTimer;
			_loadingDelayTimer = null;
			nextNavCts = new CancellationTokenSource();
			_navigationCts = nextNavCts;
		}

		priorTimer?.Dispose();
		CancelAndDisposeCts(priorDelayCts);
		CancelAndDisposeCts(priorNavCts);
		return (generation, nextNavCts.Token);
	}

	private void ClearActiveNavigationRequest(int generation)
	{
		lock (_navigationSync)
		{
			if (_activeNavigationRequest?.Generation == generation)
			{
				_activeNavigationRequest = null;
			}
		}
	}

	private void ClearInitializingGeneration(int generation)
	{
		lock (_navigationSync)
		{
			if (_initializingGeneration == generation)
			{
				_initializingGeneration = null;
			}
		}
	}

	private void CancelPendingNavigationCore()
	{
		CancellationTokenSource? priorNavCts;
		CancellationTokenSource? priorDelayCts;
		ITimer? priorTimer;

		lock (_navigationSync)
		{
			Interlocked.Increment(ref _navigationGeneration);
			_activeNavigationRequest = null;
			_initializingGeneration = null;
			priorNavCts = _navigationCts;
			_navigationCts = null;
			priorDelayCts = _loadingDelayCts;
			_loadingDelayCts = null;
			priorTimer = _loadingDelayTimer;
			_loadingDelayTimer = null;
		}

		priorTimer?.Dispose();
		CancelAndDisposeCts(priorDelayCts);
		CancelAndDisposeCts(priorNavCts);
	}

	private void CancelActiveNavigationForEmptyPath()
	{
		CancelPendingNavigationCore();
		IsDelayedLoadingVisible = false;
		IsLoading = false;
	}

	public void CancelNavigation()
	{
		ClearPendingFilterOnLoad();
		CancelPathCompletion();
		CancelActiveNavigationForEmptyPath();
	}

	private static void CancelAndDisposeCts(CancellationTokenSource? cts)
	{
		if (cts is null)
		{
			return;
		}

		try
		{
			cts.Cancel();
		}
		catch (ObjectDisposedException)
		{
		}
		finally
		{
			cts.Dispose();
		}
	}

	private static string FormatLoadingIndicatorText(string? fullPath)
	{
		if (string.IsNullOrWhiteSpace(fullPath))
		{
			return "Loading folder...";
		}

		if (FileSystemPath.IsComputerRoot(fullPath))
		{
			return $"Loading {FileSystemPath.ComputerRootDisplayName}...";
		}

		var name = FileSystemPath.GetFileName(fullPath);
		return string.IsNullOrWhiteSpace(name)
			? $"Loading {fullPath}..."
			: $"Loading {name}...";
	}

	private void StartLoadingDelayTimer(int generation, CancellationToken navCt, string? fullPath)
	{
		LoadingIndicatorText = FormatLoadingIndicatorText(fullPath);
		IsDelayedLoadingVisible = false;

		if (_loadingIndicatorDelay == TimeSpan.Zero)
		{
			if (!navCt.IsCancellationRequested && generation == Volatile.Read(ref _navigationGeneration))
			{
				IsDelayedLoadingVisible = true;
			}
			return;
		}

		CancellationTokenSource? delayCts = null;
		ITimer? timer = null;
		var started = false;

		lock (_navigationSync)
		{
			if (generation == _navigationGeneration && !navCt.IsCancellationRequested)
			{
				delayCts = CancellationTokenSource.CreateLinkedTokenSource(navCt);
				_loadingDelayCts = delayCts;
				var token = delayCts.Token;
				timer = _timeProvider.CreateTimer(
					_ => OnLoadingDelayElapsed(generation, token),
					null,
					_loadingIndicatorDelay,
					Timeout.InfiniteTimeSpan);
				_loadingDelayTimer = timer;
				started = true;
			}
		}

		if (!started)
		{
			timer?.Dispose();
			CancelAndDisposeCts(delayCts);
		}
	}

	private void StopLoadingDelayTimer(int generation)
	{
		CancellationTokenSource? delayCts = null;
		ITimer? timer = null;

		lock (_navigationSync)
		{
			if (generation == _navigationGeneration)
			{
				delayCts = _loadingDelayCts;
				_loadingDelayCts = null;
				timer = _loadingDelayTimer;
				_loadingDelayTimer = null;
			}
		}

		timer?.Dispose();
		CancelAndDisposeCts(delayCts);
	}

	private void OnLoadingDelayElapsed(int generation, CancellationToken token)
	{
		if (token.IsCancellationRequested || generation != Volatile.Read(ref _navigationGeneration))
		{
			return;
		}

		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			if (!token.IsCancellationRequested && generation == Volatile.Read(ref _navigationGeneration))
			{
				IsDelayedLoadingVisible = true;
			}
			return;
		}

		Dispatcher.UIThread.Post(() =>
		{
			if (!token.IsCancellationRequested && generation == Volatile.Read(ref _navigationGeneration))
			{
				IsDelayedLoadingVisible = true;
			}
		});
	}

	private const int OffUiThreadPrepareThreshold = 256;

	private Task<PreparedListing> PrepareListingOffUiThreadAsync(
		string fullPath,
		IReadOnlyList<FileOrDirectory> entries,
		string? parentPath,
		TabSortSpec capturedSort,
		IReadOnlyList<FileColumnDefinition> capturedColumns,
		CancellationToken ct)
	{
		var isComputerRoot = FileSystemPath.IsComputerRoot(fullPath);
		if (entries.Count < OffUiThreadPrepareThreshold)
		{
			if (ct.IsCancellationRequested)
			{
				return Task.FromCanceled<PreparedListing>(ct);
			}

			return Task.FromResult(PrepareListing(entries, parentPath, isComputerRoot, capturedSort, capturedColumns, ct));
		}

		return Task.Run(() => PrepareListing(entries, parentPath, isComputerRoot, capturedSort, capturedColumns, ct), ct);
	}

	private ParentDirectoryFileViewModel CreateParentDirectoryViewModel(string parentPath)
	{
		var parent = new FileOrDirectory
		{
			Name = FileSystemPath.GetFileName(parentPath),
			FullPath = parentPath,
			LastWriteTime = new Timestamp(),
			Directory = new(),
		};
		return new ParentDirectoryFileViewModel(parent, _activateEntryCommand);
	}

	private PreparedListing PrepareListing(
		IReadOnlyList<FileOrDirectory> entries,
		string? parentPath,
		bool isComputerRoot,
		TabSortSpec capturedSort,
		IReadOnlyList<FileColumnDefinition> capturedColumns,
		CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		var count = entries.Count;
		var allEntries = new List<FileViewModel>(parentPath != null ? count + 1 : count);
		if (parentPath != null)
		{
			allEntries.Add(CreateParentDirectoryViewModel(parentPath));
		}

		for (var i = 0; i < count; i++)
		{
			if ((i & 1023) == 0)
			{
				ct.ThrowIfCancellationRequested();
			}

			allEntries.Add(MakeFile(entries[i], isComputerRoot));
		}

		ct.ThrowIfCancellationRequested();
		var sortedEntries = FileColumnSorter.Sort(allEntries, capturedSort, capturedColumns);
		ct.ThrowIfCancellationRequested();
		return new PreparedListing(allEntries, sortedEntries);
	}

	private async Task PrepareAndApplyListingAsync(
		int generation,
		CancellationToken ct,
		DirectoryListing listing,
		bool recordHistory,
		int? historyIndexToCommit,
		string? selectFullPath,
		string? selectName,
		PendingViewStateRestore? viewStateRestore = null)
	{
		var capturedColumns = GetColumnsForPath(listing.FullPath);
		var capturedSort = NormalizeSortForPath(ActiveSort, listing.FullPath, capturedColumns);
		var prepared = await PrepareListingOffUiThreadAsync(
			listing.FullPath,
			listing.Entries,
			listing.ParentPath,
			capturedSort,
			capturedColumns,
			ct);

		StopLoadingDelayTimer(generation);
		// The provider's answer is prepared off the UI thread, then the listing is swapped on the UI
		// thread, re-applying the filter: superseded or cancelled navigation drops it.
		await ApplyPreparedListingOnUiThreadAsync(
			generation,
			ct,
			listing.FullPath,
			listing.ParentPath,
			prepared,
			capturedSort,
			capturedColumns,
			recordHistory,
			historyIndexToCommit,
			selectFullPath,
			selectName,
			viewStateRestore);
	}

	private async Task ApplyPreparedListingOnUiThreadAsync(
		int generation,
		CancellationToken ct,
		string fullPath,
		string? parentPath,
		PreparedListing prepared,
		TabSortSpec capturedSort,
		IReadOnlyList<FileColumnDefinition> capturedColumns,
		bool recordHistory,
		int? historyIndexToCommit,
		string? selectFullPath,
		string? selectName,
		PendingViewStateRestore? viewStateRestore = null)
	{
		if (ct.IsCancellationRequested || generation != Volatile.Read(ref _navigationGeneration))
		{
			return;
		}

		if (Application.Current is null)
		{
			lock (_headlessUiSync)
			{
				if (ct.IsCancellationRequested || generation != Volatile.Read(ref _navigationGeneration))
				{
					return;
				}

				ApplyPreparedListing(
					fullPath,
					parentPath,
					prepared,
					capturedSort,
					capturedColumns,
					recordHistory,
					historyIndexToCommit,
					selectFullPath,
					selectName,
					viewStateRestore);
			}
			return;
		}

		if (Dispatcher.UIThread.CheckAccess())
		{
			ApplyPreparedListing(
				fullPath,
				parentPath,
				prepared,
				capturedSort,
				capturedColumns,
				recordHistory,
				historyIndexToCommit,
				selectFullPath,
				selectName,
				viewStateRestore);
			return;
		}

		await Dispatcher.UIThread.InvokeAsync(() =>
		{
			if (ct.IsCancellationRequested || generation != Volatile.Read(ref _navigationGeneration))
			{
				return;
			}

			ApplyPreparedListing(
				fullPath,
				parentPath,
				prepared,
				capturedSort,
				capturedColumns,
				recordHistory,
				historyIndexToCommit,
				selectFullPath,
				selectName,
				viewStateRestore);
		});
	}

	private Task TryNavigateTo(
		string fullPath,
		bool fallbackToDefaultOnFailure = false,
		bool recordHistory = true,
		int? historyIndexToCommit = null,
		string? selectFullPath = null,
		string? selectName = null,
		PendingViewStateRestore? viewStateRestore = null,
		bool silentErrors = false)
	{
		if (IsInlineSearchMode)
		{
			var wasSearching = SearchContext.IsSearching;
			CancelPendingInlineSearchDebounce();
			SearchBar.ClosePopups();
			Search.CancelAndInvalidateSearch();
			SearchContext.IsSearching = false;
			if (wasSearching)
			{
				var displayedCount = _allEntries.OfType<SearchResultFileViewModel>().Count();
				SearchContext.StatusSummaryText = $"Cancelled · {displayedCount} {(displayedCount == 1 ? "result" : "results")}";
			}
		}

		var (generation, ct) = BeginNavigationOperation();
		lock (_navigationSync)
		{
			if (_navigationGeneration == generation)
			{
				_activeNavigationRequest = new PendingNavigationRequest(
					generation,
					fullPath,
					fallbackToDefaultOnFailure,
					recordHistory,
					historyIndexToCommit,
					selectFullPath,
					selectName,
					viewStateRestore);
			}
		}
		IsLoading = true;
		StartLoadingDelayTimer(generation, ct, fullPath);
		return TryNavigateToCoreAsync(
			generation,
			ct,
			fullPath,
			fallbackToDefaultOnFailure,
			recordHistory,
			historyIndexToCommit,
			selectFullPath,
			selectName,
			viewStateRestore,
			silentErrors);
	}

	private async Task TryNavigateToCoreAsync(
		int generation,
		CancellationToken ct,
		string fullPath,
		bool fallbackToDefaultOnFailure,
		bool recordHistory,
		int? historyIndexToCommit,
		string? selectFullPath,
		string? selectName,
		PendingViewStateRestore? viewStateRestore = null,
		bool silentErrors = false)
	{
		DirectoryListing listing;
		try
		{
			listing = await _fileProvider.GetDirectoryListing(fullPath, ct).WaitAsync(ct);
			ct.ThrowIfCancellationRequested();
			if (generation != Volatile.Read(ref _navigationGeneration))
			{
				return;
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			ClearActiveNavigationRequest(generation);
			StopLoadingDelayTimer(generation);
			if (silentErrors)
			{
				await ClearSilentAutoRefreshFailureIfCurrentAsync(generation);
			}
			else
			{
				await ClearSubmitLoadingIfCurrentAsync(generation);
			}
			return;
		}
		catch (Exception e)
		{
			if (ct.IsCancellationRequested || generation != Volatile.Read(ref _navigationGeneration))
			{
				ClearActiveNavigationRequest(generation);
				StopLoadingDelayTimer(generation);
				return;
			}

			if (fallbackToDefaultOnFailure)
			{
				Logger.Warn($"Could not restore saved directory '{fullPath}', falling back to default path: {e.Message}");
				try
				{
					var defaultPath = await _fileProvider.GetDefaultPath(ct).WaitAsync(ct);
					ct.ThrowIfCancellationRequested();
					var fallbackListing = await _fileProvider.GetDirectoryListing(defaultPath, ct).WaitAsync(ct);
					ct.ThrowIfCancellationRequested();
					if (generation != Volatile.Read(ref _navigationGeneration))
					{
						return;
					}

					await PrepareAndApplyListingAsync(
						generation,
						ct,
						fallbackListing,
						recordHistory: true,
						historyIndexToCommit: null,
						selectFullPath: null,
						selectName: null,
						viewStateRestore: null);
				}
				catch (OperationCanceledException) when (ct.IsCancellationRequested)
				{
					StopLoadingDelayTimer(generation);
					if (silentErrors)
					{
						await ClearSilentAutoRefreshFailureIfCurrentAsync(generation);
					}
					else
					{
						await ClearSubmitLoadingIfCurrentAsync(generation);
					}
				}
				catch (Exception fallbackEx)
				{
					StopLoadingDelayTimer(generation);
					if (ct.IsCancellationRequested || generation != Volatile.Read(ref _navigationGeneration))
					{
						return;
					}

					Logger.Error($"Exception calling GetDefaultPath/GetFiles fallback: {fallbackEx}");
					if (silentErrors)
					{
						await RunOnUiThreadAsync(() =>
						{
							if (ct.IsCancellationRequested
								|| generation != Volatile.Read(ref _navigationGeneration)
								|| Volatile.Read(ref _disposed) != 0)
							{
								ClearLoadingAndPendingFilterIfCurrentGeneration(generation);
								return;
							}

							ClearLoadingAndPendingFilterIfCurrentGeneration(generation);
							DisposeDirectoryWatcher(disposeSynchronously: false);
						});
					}
					else
					{
						IsDelayedLoadingVisible = false;
						ShowError($"Could not read '{fullPath}'. {e.Message}");
					}
				}
				finally
				{
					ClearActiveNavigationRequest(generation);
				}
				return;
			}

			StopLoadingDelayTimer(generation);
			ClearActiveNavigationRequest(generation);

			if (silentErrors)
			{
				if (e is DirectoryNotFoundException or FileNotFoundException)
				{
					Logger.Info($"Watched directory '{fullPath}' no longer exists; falling back to nearest surviving ancestor.");
					try
					{
						var surviving = await _main.FindNearestSurvivingAncestorAsync(fullPath, Array.Empty<string>(), ct);

						if (ct.IsCancellationRequested
							|| generation != Volatile.Read(ref _navigationGeneration)
							|| Volatile.Read(ref _disposed) != 0)
						{
							await ClearSilentAutoRefreshFailureIfCurrentAsync(generation);
							return;
						}

						if (!string.IsNullOrWhiteSpace(surviving)
							&& !PaneTabViewModel.AreSameViewStatePath(surviving, fullPath))
						{
							Task? fallbackTask = null;
							await RunOnUiThreadAsync(() =>
							{
								if (ct.IsCancellationRequested
									|| generation != Volatile.Read(ref _navigationGeneration)
									|| Volatile.Read(ref _disposed) != 0)
								{
									ClearLoadingAndPendingFilterIfCurrentGeneration(generation);
									return;
								}

								ClearPendingFilterOnLoad();
								fallbackTask = TryNavigateTo(
									surviving,
									fallbackToDefaultOnFailure: true,
									recordHistory: false,
									silentErrors: true);
							});
							if (fallbackTask is not null)
							{
								await fallbackTask;
							}
							return;
						}

						await RunOnUiThreadAsync(() =>
						{
							if (ct.IsCancellationRequested
								|| generation != Volatile.Read(ref _navigationGeneration)
								|| Volatile.Read(ref _disposed) != 0)
							{
								ClearLoadingAndPendingFilterIfCurrentGeneration(generation);
								return;
							}

							ClearLoadingAndPendingFilterIfCurrentGeneration(generation);
							DisposeDirectoryWatcher(disposeSynchronously: false);
						});
						return;
					}
					catch (OperationCanceledException) when (ct.IsCancellationRequested)
					{
						await ClearSilentAutoRefreshFailureIfCurrentAsync(generation);
						return;
					}
					catch (Exception fallbackEx)
					{
						Logger.Warn($"Ancestor fallback failed for deleted directory '{fullPath}': {fallbackEx.Message}");
						await ClearSilentAutoRefreshFailureIfCurrentAsync(generation);
						return;
					}
				}

				Logger.Warn($"Silent auto-refresh failed for '{fullPath}': {e.Message}");
				await ClearSilentAutoRefreshFailureIfCurrentAsync(generation);
				return;
			}

			Logger.Error($"Exception calling GetFiles: {e}");
			// A provider that stops answering - the server behind it went away - leaves the last
			// listing it did read where it is and says what failed, instead of emptying the pane.
			IsDelayedLoadingVisible = false;
			ShowError($"Could not read '{fullPath}'. {e.Message}");
			await ReportFailure("Read the directory", $"Could not read '{fullPath}'. {FailureText.Describe(e)}", e,
				() => TryNavigateTo(fullPath, fallbackToDefaultOnFailure, recordHistory, historyIndexToCommit, selectFullPath, selectName, viewStateRestore));
			return;
		}

		try
		{
			await PrepareAndApplyListingAsync(
				generation,
				ct,
				listing,
				recordHistory,
				historyIndexToCommit,
				selectFullPath,
				selectName,
				viewStateRestore);
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			StopLoadingDelayTimer(generation);
			if (silentErrors)
			{
				await ClearSilentAutoRefreshFailureIfCurrentAsync(generation);
			}
			else
			{
				await ClearSubmitLoadingIfCurrentAsync(generation);
			}
		}
		finally
		{
			ClearActiveNavigationRequest(generation);
		}
	}

	/// <summary>
	/// Swaps in a freshly read directory: the provider's entries in their own order - the visible
	/// order after filtering stays a subsequence of it - with the ".." row first, then re-applies
	/// the filter. Navigation always clears the filter (requirement 9), which is why that happens
	/// here rather than in the <see cref="Filter"/> setter.
	/// </summary>
	public void SetListing(string fullPath, IEnumerable<FileOrDirectory> entries)
		=> SetListing(fullPath, entries, FileSystemPath.GetParentDirectory(fullPath));

	public void SetListing(string fullPath, IEnumerable<FileOrDirectory> entries, string? parentPath)
	{
		CancelPendingNavigationCore();
		ApplyListing(fullPath, entries, parentPath, recordHistory: true, historyIndexToCommit: null);
	}

	private void ApplyPreparedListing(
		string fullPath,
		string? parentPath,
		PreparedListing prepared,
		TabSortSpec capturedSort,
		IReadOnlyList<FileColumnDefinition> capturedColumns,
		bool recordHistory,
		int? historyIndexToCommit,
		string? selectFullPath,
		string? selectName,
		PendingViewStateRestore? viewStateRestore = null)
	{
		var targetColumns = GetColumnsForPath(fullPath);
		var expectedSort = NormalizeSortForPath(ActiveSort, fullPath, targetColumns);
		var preSortedEntries = !IsInlineSearchMode && expectedSort == capturedSort && ReferenceEquals(targetColumns, capturedColumns)
			? prepared.SortedEntries
			: null;
		ApplyListingCore(
			fullPath,
			parentPath,
			prepared.AllEntries,
			preSortedEntries,
			recordHistory,
			historyIndexToCommit,
			selectFullPath,
			selectName,
			viewStateRestore);
	}

	private void ApplyListing(
		string fullPath,
		IEnumerable<FileOrDirectory> entries,
		string? parentPath,
		bool recordHistory,
		int? historyIndexToCommit,
		string? selectFullPath = null,
		string? selectName = null)
	{
		var isComputerRoot = FileSystemPath.IsComputerRoot(fullPath);
		var newFiles = entries.Select(e => MakeFile(e, isComputerRoot)).ToList();
		if (parentPath != null)
		{
			newFiles.Insert(0, CreateParentDirectoryViewModel(parentPath));
		}

		ApplyListingCore(
			fullPath,
			parentPath,
			newFiles,
			preSortedEntries: null,
			recordHistory,
			historyIndexToCommit,
			selectFullPath,
			selectName,
			viewStateRestore: null);
	}

	private void ApplyListingCore(
		string fullPath,
		string? parentPath,
		List<FileViewModel> allEntries,
		IReadOnlyList<FileViewModel>? preSortedEntries,
		bool recordHistory,
		int? historyIndexToCommit,
		string? selectFullPath,
		string? selectName,
		PendingViewStateRestore? viewStateRestore = null)
	{
		BeginSuppressWatcherUpdates();
		try
		{
			if (IsInlineSearchMode)
			{
				TeardownInlineSearchForDirectoryExit(_activeTab, fullPath);
			}
			else
			{
				SyncColumnsAndSortForPath(fullPath);
			}

			_tabOriginPaths.AddOrUpdate(_activeTab, fullPath);

			_parentPath = parentPath;
			_allEntries = allEntries;
			if (preSortedEntries is not null)
			{
				_sortedEntries = preSortedEntries;
			}
			else
			{
				RefreshSortedEntries();
			}

			var restoredFilter = _pendingFilterOnLoad;
			var silentFilterVersion = _silentAutoRefreshFilterVersion;
			ClearPendingFilterOnLoad();
			if (silentFilterVersion is int capturedVersion && _filterVersion != capturedVersion)
			{
				// User edited or cleared the quick filter while the silent auto-refresh was in flight;
				// keep the live Filter value instead of reverting to the stale snapshot.
			}
			else
			{
				_filter = restoredFilter ?? string.Empty;
				_filterVersion++;
				this.RaisePropertyChanged(nameof(Filter));
				this.RaisePropertyChanged(nameof(HasFilter));
			}

			if (historyIndexToCommit is int commitIndex)
			{
				_activeTab.CommitHistoryIndex(commitIndex);
			}
			else if (recordHistory)
			{
				_activeTab.RecordVisit(fullPath);
			}

			_activeTab.Path = fullPath;
			CurrentPath = fullPath;
			IsDelayedLoadingVisible = false;
			IsLoading = false;
			_isPathEditError = false;
			ErrorMessage = string.Empty;
			ThumbnailLoader.ResetListing();
			RaiseThumbnailStatusChanged();
			RecomputeUnfilteredCounts();
			ApplyFilter();
			if (viewStateRestore is not null)
			{
				ApplyPendingViewStateRestoration(viewStateRestore);
			}
			else
			{
				ApplyPendingCursorSelection(selectFullPath, selectName);
			}
			RefreshNavigationState();
			NotifyTabsStateChanged();
			RefreshVolumeSpace();
		}
		finally
		{
			EndSuppressWatcherUpdates();
		}
	}

	private void ApplyPendingViewStateRestoration(PendingViewStateRestore restore)
	{
		var cursorMatch = FindMatchingCursorEntry(restore.CursorFullPath, restore.CursorName)
			?? FindMatchingCursorEntry(restore.FallbackCursorFullPath, restore.FallbackCursorName);

		List<FileViewModel>? markedMatches = null;
		if (restore.MarkedFullPaths is { Count: > 0 } && _files.Count > 0)
		{
			var isWindows = FileSystemPath.IsWindowsPath(CurrentPath) || CurrentPath.StartsWith("//", StringComparison.Ordinal);
			var comparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
			var normalizedMarked = new HashSet<string>(restore.MarkedFullPaths.Count, comparer);
			for (var i = 0; i < restore.MarkedFullPaths.Count; i++)
			{
				var path = restore.MarkedFullPaths[i];
				if (!string.IsNullOrWhiteSpace(path))
				{
					normalizedMarked.Add(TransferPaths.Normalize(path));
				}
			}

			if (normalizedMarked.Count > 0)
			{
				markedMatches = [];
				for (var i = 0; i < _files.Count; i++)
				{
					var entry = _files[i];
					if (entry is ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
					{
						continue;
					}

					if (normalizedMarked.Contains(TransferPaths.Normalize(entry.FullPath)))
					{
						markedMatches.Add(entry);
					}
				}
			}
		}

		double? scrollOffsetToRestore = restore.ScrollState is { } saved && IsScrollStateCompatible(saved)
			? saved.ScrollOffsetY
			: null;

		if (_selectionController is not null)
		{
			var ensureCursorVisible = restore.EnsureCursorVisible || scrollOffsetToRestore is null;
			_selectionController.RestoreViewState(cursorMatch, markedMatches, scrollOffsetToRestore, ensureCursorVisible);
			if (cursorMatch is not null && !ReferenceEquals(CursorItem, cursorMatch))
			{
				CursorItem = cursorMatch;
			}
		}
		else if (cursorMatch is not null)
		{
			CursorItem = cursorMatch;
			CursorSelectionRequested?.Invoke(this, cursorMatch);
		}
	}

	private void ApplyPendingCursorSelection(string? selectFullPath, string? selectName)
	{
		var match = FindMatchingCursorEntry(selectFullPath, selectName);
		if (match is null)
		{
			return;
		}

		CursorItem = match;
		CursorSelectionRequested?.Invoke(this, match);
	}

	private FileViewModel? FindMatchingCursorEntry(string? selectFullPath, string? selectName)
	{
		if (string.IsNullOrEmpty(selectFullPath) && string.IsNullOrEmpty(selectName))
		{
			return null;
		}

		var normalizedTarget = string.IsNullOrEmpty(selectFullPath)
			? null
			: TransferPaths.Normalize(selectFullPath);

		FileViewModel? match = null;
		if (normalizedTarget is not null)
		{
			match = _files.FirstOrDefault(f =>
				f is not ParentDirectoryFileViewModel
				&& string.Equals(TransferPaths.Normalize(f.FullPath), normalizedTarget, StringComparison.Ordinal));
		}

		if (match is null && !string.IsNullOrEmpty(selectName))
		{
			match = _files.FirstOrDefault(f =>
				f is not ParentDirectoryFileViewModel
				&& string.Equals(f.Name, selectName, StringComparison.Ordinal));
		}

		if (match is null && !string.IsNullOrEmpty(selectName))
		{
			var normalizedName = selectName.Normalize(NormalizationForm.FormC);
			match = _files.FirstOrDefault(f =>
				f is not ParentDirectoryFileViewModel
				&& string.Equals(f.Name.Normalize(NormalizationForm.FormC), normalizedName, StringComparison.Ordinal));
		}

		if (match is null && normalizedTarget is not null)
		{
			match = _files.FirstOrDefault(f =>
				f is not ParentDirectoryFileViewModel
				&& string.Equals(TransferPaths.Normalize(f.FullPath), normalizedTarget, StringComparison.OrdinalIgnoreCase));
		}

		if (match is null && !string.IsNullOrEmpty(selectName))
		{
			match = _files.FirstOrDefault(f =>
				f is not ParentDirectoryFileViewModel
				&& string.Equals(f.Name, selectName, StringComparison.OrdinalIgnoreCase));
		}

		return match;
	}

	private FileViewModel MakeFile(FileOrDirectory f, bool isComputerRoot = false)
	{
		if (f.Directory?.DriveInfo is not null || isComputerRoot)
		{
			return new DriveFileViewModel(f, _activateEntryCommand);
		}

		return new FileViewModel(f, _activateEntryCommand);
	}

	public bool IsComputerRoot => !IsInlineSearchMode && FileSystemPath.IsComputerRoot(CurrentPath);

	// Always absolute path

	public string CurrentPath
	{
		get;
		private set
		{
			if (string.Equals(field, value, StringComparison.Ordinal))
			{
				return;
			}

			field = value;
			this.RaisePropertyChanged(nameof(CurrentPath));
			this.RaisePropertyChanged(nameof(IsComputerRoot));
			this.RaisePropertyChanged(nameof(PathDisplayToolTip));
			this.RaisePropertyChanged(nameof(Breadcrumbs));
			this.RaisePropertyChanged(nameof(ShowStandaloneDriveButton));
			UpdateDirectoryWatcher();
		}
	}

	public IReadOnlyList<BreadcrumbSegment> Breadcrumbs => PathBreadcrumbParser.Parse(CurrentPath);

	public bool ShowStandaloneDriveButton => IsEditingPath || Breadcrumbs.Count == 0;

	private readonly ObservableCollectionExtended<FileViewModel> _files = [];

	public ObservableCollection<FileViewModel> Files { get => _files; }

	public IQueryAdaptor<FileViewModel>? PickedItems
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	/// <summary>Adaptor returning only explicitly marked items (no cursor fallback).</summary>
	public IQueryAdaptor<FileViewModel>? MarkedItems
	{
		get;
		set
		{
			if (ReferenceEquals(field, value))
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref field, value);
			NotifyMarkedSelectionChanged();
		}
	}

	/// <summary>Raised when directory/filter counts, marked selection, operation telemetry, or volume space change.</summary>
	public event EventHandler? StatusTelemetryChanged;

	public int TotalDirectoryCount => _totalDirectoryCount;
	private int _totalDirectoryCount;

	public int TotalFileCount => _totalFileCount;
	private int _totalFileCount;

	public int TotalItemCount => _totalItemCount;
	private int _totalItemCount;

	public long TotalFileBytes => _totalFileBytes;
	private long _totalFileBytes;

	public int VisibleDirectoryCount => _visibleDirectoryCount;
	private int _visibleDirectoryCount;

	public int VisibleFileCount => _visibleFileCount;
	private int _visibleFileCount;

	public int VisibleItemCount => _visibleItemCount;
	private int _visibleItemCount;

	public long VisibleFileBytes => _visibleFileBytes;
	private long _visibleFileBytes;

	public int MarkedItemCount => _markedItemCount;
	private int _markedItemCount;

	public int MarkedDirectoryCount => _markedDirectoryCount;
	private int _markedDirectoryCount;

	public int MarkedFileCount => _markedFileCount;
	private int _markedFileCount;

	public long MarkedFileBytes => _markedFileBytes;
	private long _markedFileBytes;

	public PaneOperationTelemetry OperationTelemetry => Volatile.Read(ref _operationTelemetry);
	private PaneOperationTelemetry _operationTelemetry = PaneOperationTelemetry.Empty;
	private long _operationTelemetryVersion;

	public PaneOperationKind ActiveOperationKind => OperationTelemetry.Kind;

	public int OperationItemsDone => OperationTelemetry.ItemsDone;

	public int OperationItemsTotal => OperationTelemetry.ItemsTotal;

	public long OperationBytesDone => OperationTelemetry.BytesDone;

	public long OperationBytesTotal => OperationTelemetry.BytesTotal;

	public double? OperationBytesPerSecond => OperationTelemetry.BytesPerSecond;

	public double OperationPercent => OperationTelemetry.Percent;

	public VolumeSpaceInfo? VolumeSpace
	{
		get => _volumeSpace;
		private set => UpdateTelemetryProperty(ref _volumeSpace, value, nameof(VolumeSpace));
	}
	private VolumeSpaceInfo? _volumeSpace;

	public ICommand ClearFilterCommand { get; }

	/// <summary>Clears the active filter and notifies status telemetry listeners.</summary>
	public void ClearFilter()
	{
		if (!string.IsNullOrEmpty(_filter))
		{
			Filter = string.Empty;
		}
		else
		{
			StatusTelemetryChanged?.Invoke(this, EventArgs.Empty);
		}
	}

	/// <summary>Recomputes marked-item counts from <see cref="MarkedItems"/> and notifies status listeners.</summary>
	public void NotifyMarkedSelectionChanged()
	{
		RecomputeMarkedCounts();
		StatusTelemetryChanged?.Invoke(this, EventArgs.Empty);
	}

	internal void AttachSelectionController(IPaneSelectionController controller)
	{
		ArgumentNullException.ThrowIfNull(controller);
		_selectionController = controller;
	}

	internal void DetachSelectionController(IPaneSelectionController controller)
	{
		if (ReferenceEquals(_selectionController, controller))
		{
			_selectionController = null;
		}
	}

	public void SelectAll()
	{
		if (IsEditingPath)
		{
			return;
		}

		_selectionController?.SelectAll();
	}

	public void DeselectAll()
	{
		if (IsEditingPath)
		{
			return;
		}

		_selectionController?.DeselectAll();
	}

	public void InvertSelection()
	{
		if (IsEditingPath)
		{
			return;
		}

		_selectionController?.InvertSelection();
	}

	public Task PromptSelectByPatternAsync() => PromptSelectionPatternAsync(select: true);

	public Task PromptDeselectByPatternAsync() => PromptSelectionPatternAsync(select: false);

	public void SelectSameExtension()
	{
		if (IsEditingPath)
		{
			return;
		}

		_selectionController?.SelectSameExtension();
	}

	public void ToggleSelectionAndAdvance()
	{
		if (IsEditingPath)
		{
			return;
		}

		_selectionController?.ToggleSelectionAndAdvance();
	}

	private ActionCommand<object> CreatePaneInputGuardedCommand(Action execute) =>
		new(
			_ =>
			{
				if (!IsTextInputFocused() && !IsEditingPath)
				{
					execute();
				}
			},
			_ => !IsTextInputFocused() && !IsEditingPath);

	public int CountPatternMatches(string pattern, bool includeFolders, bool caseSensitive) =>
		CountPatternMatchesInEntries(_files, pattern, includeFolders, caseSensitive);

	public int CountMarkedPatternMatches(string pattern, bool includeFolders, bool caseSensitive) =>
		CountPatternMatchesInEntries(MarkedItems?.GetItems() ?? [], pattern, includeFolders, caseSensitive);

	private static int CountPatternMatchesInEntries(
		IEnumerable<FileViewModel> entries,
		string pattern,
		bool includeFolders,
		bool caseSensitive)
	{
		if (!WildcardMatcher.HasValidPattern(pattern))
		{
			return 0;
		}

		var count = 0;
		foreach (var item in entries)
		{
			if (item is ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
			{
				continue;
			}

			if (!includeFolders && item.IsDirectory)
			{
				continue;
			}

			if (WildcardMatcher.IsMatch(pattern, item.Name, caseSensitive))
			{
				count++;
			}
		}

		return count;
	}

	private async Task PromptSelectionPatternAsync(bool select)
	{
		if (IsEditingPath)
		{
			return;
		}

		var dialog = new SelectionPatternDialogViewModel(
			title: select ? "Select by pattern" : "Deselect by pattern",
			label: select ? "Select items matching wildcard pattern:" : "Deselect items matching wildcard pattern:",
			confirmLabel: select ? "Select" : "Deselect",
			initialPattern: _main.LastSelectionPattern,
			includeFolders: _main.LastSelectionIncludeFolders,
			caseSensitive: _main.LastSelectionCaseSensitive,
			recentPatterns: _main.RecentSelectionPatterns,
			countMatches: select ? CountPatternMatches : CountMarkedPatternMatches,
			isDeselect: !select);

		try
		{
			var confirmed = await _dialogService.ShowDialogAsync(_main, dialog);
			if (dialog.DialogResult == true || (confirmed == true && dialog.DialogResult != false))
			{
				var pattern = dialog.Pattern?.Trim() ?? string.Empty;
				if (WildcardMatcher.HasValidPattern(pattern))
				{
					_main.RecordSelectionPattern(pattern, dialog.IncludeFolders, dialog.CaseSensitive);
					var options = new WildcardPatternOptions(pattern, dialog.IncludeFolders, dialog.CaseSensitive);
					if (select)
					{
						_selectionController?.SelectByPattern(options);
					}
					else
					{
						_selectionController?.DeselectByPattern(options);
					}
				}
			}
		}
		catch (Exception ex)
		{
			Logger.Error($"Error showing selection pattern dialog: {ex}");
		}
		finally
		{
			RequestFocus();
		}
	}

	/// <summary>Refreshes volume free/total space for <see cref="CurrentPath"/> (cached for 5 seconds unless forced).</summary>
	public void RefreshVolumeSpace(bool force = false)
	{
		if (Volatile.Read(ref _disposed) != 0)
		{
			return;
		}

		var path = CurrentPath;
		if (string.IsNullOrWhiteSpace(path))
		{
			return;
		}

		var now = Environment.TickCount64;
		if (!force
			&& _lastVolumeSpacePath is not null
			&& string.Equals(_lastVolumeSpacePath, path, StringComparison.Ordinal)
			&& (now - _lastVolumeSpaceTick) < VolumeSpaceCacheMs)
		{
			return;
		}

		var generation = Interlocked.Increment(ref _volumeSpaceGeneration);
		var nextCts = new CancellationTokenSource();
		var ct = nextCts.Token;
		var priorCts = Interlocked.Exchange(ref _volumeSpaceCts, nextCts);
		CancelAndDisposeCts(priorCts);

		if (Volatile.Read(ref _disposed) != 0)
		{
			if (ReferenceEquals(Interlocked.CompareExchange(ref _volumeSpaceCts, null, nextCts), nextCts))
			{
				CancelAndDisposeCts(nextCts);
			}
			return;
		}

		var provider = _fileProvider;
		_ = RefreshVolumeSpaceCoreAsync(provider, path, generation, ct);
	}

	private async Task RefreshVolumeSpaceCoreAsync(
		IFileProvider provider,
		string path,
		long generation,
		CancellationToken ct)
	{
		try
		{
			var space = await provider.GetVolumeSpace(path, ct).ConfigureAwait(false);
			if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || generation != Volatile.Read(ref _volumeSpaceGeneration))
			{
				return;
			}

			void Apply()
			{
				if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || generation != Volatile.Read(ref _volumeSpaceGeneration))
				{
					return;
				}

				_lastVolumeSpacePath = path;
				_lastVolumeSpaceTick = Environment.TickCount64;
				if (!Equals(VolumeSpace, space))
				{
					VolumeSpace = space;
					StatusTelemetryChanged?.Invoke(this, EventArgs.Empty);
				}
			}

			if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
			{
				Apply();
			}
			else
			{
				Dispatcher.UIThread.Post(Apply);
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			Logger.Debug($"Could not query volume space for '{path}': {ex.Message}");
		}
	}

	internal Func<string, IDirectoryWatcher>? DirectoryWatcherFactory
	{
		get => _directoryWatcherFactory;
		set
		{
			_directoryWatcherFactory = value;
			UpdateDirectoryWatcher();
		}
	}

	internal string? ActiveWatchedPath => Volatile.Read(ref _directoryWatcher)?.WatchedPath;

	private void BeginSuppressWatcherUpdates() => _watcherUpdateSuppressCount++;

	private void EndSuppressWatcherUpdates(bool updateWatcher = true)
	{
		if (_watcherUpdateSuppressCount > 0)
		{
			_watcherUpdateSuppressCount--;
		}

		if (_watcherUpdateSuppressCount == 0 && updateWatcher)
		{
			UpdateDirectoryWatcher();
			ScheduleFlushPendingAutoRefresh();
		}
	}

	internal bool IsWatchingOrPendingPathOrDescendant(IReadOnlyList<string> affectedPaths)
	{
		if (affectedPaths.Count == 0)
		{
			return false;
		}

		string? watchedPath;
		string? pendingPath;
		lock (_watcherSync)
		{
			watchedPath = _directoryWatcher?.WatchedPath;
			pendingPath = _pendingWatchedPath;
		}

		var currentPath = CurrentPath;
		foreach (var rawAffected in affectedPaths)
		{
			if (string.IsNullOrWhiteSpace(rawAffected))
			{
				continue;
			}

			if (PathMatchesOrIsInside(watchedPath, rawAffected)
				|| PathMatchesOrIsInside(pendingPath, rawAffected)
				|| PathMatchesOrIsInside(currentPath, rawAffected))
			{
				return true;
			}
		}

		return false;

		static bool PathMatchesOrIsInside(string? candidate, string affected) =>
			!string.IsNullOrWhiteSpace(candidate)
			&& (TransferPaths.IsSamePath(candidate, affected) || TransferPaths.IsInside(candidate, affected));
	}

	internal async Task SuspendDirectoryWatcherForMutationAsync()
	{
		BeginSuppressWatcherUpdates();

		IDirectoryWatcher? oldWatcher;
		Task? pendingStart;
		Task? pendingDispose;
		lock (_watcherSync)
		{
			Interlocked.Increment(ref _watcherGeneration);
			_pendingWatchedPath = null;
			oldWatcher = _directoryWatcher;
			_directoryWatcher = null;
			pendingStart = _watcherStartTask;
			_watcherStartTask = null;
			pendingDispose = _watcherDisposeTask;
			_watcherDisposeTask = null;
		}
		Volatile.Write(ref _autoRefreshPendingPath, null);

		if (oldWatcher is not null)
		{
			UnsubscribeAndDisposeWatcher(oldWatcher, disposeSynchronously: true);
		}

		if (pendingStart is not null && !pendingStart.IsCompleted)
		{
			try { await pendingStart.ConfigureAwait(false); } catch { }
		}

		if (pendingDispose is not null && !pendingDispose.IsCompleted)
		{
			try { await pendingDispose.ConfigureAwait(false); } catch { }
		}
	}

	internal void ResumeDirectoryWatcherAfterMutation() => EndSuppressWatcherUpdates(updateWatcher: true);

	private bool CanWatchDirectory(string? path) =>
		Volatile.Read(ref _disposed) == 0
		&& _main.CanOpenFilesLocally
		&& _main.AutoRefreshLocalFolders
		&& _fileProvider is not InMemoryFileProvider
		&& !IsInlineSearchMode
		&& !string.IsNullOrWhiteSpace(path)
		&& !FileSystemPath.IsComputerRoot(path);

	internal void UpdateDirectoryWatcher()
	{
		if (_watcherUpdateSuppressCount > 0)
		{
			return;
		}

		var targetPath = CurrentPath;
		if (!CanWatchDirectory(targetPath))
		{
			DisposeDirectoryWatcher(disposeSynchronously: false);
			return;
		}

		IDirectoryWatcher? oldWatcher = null;
		var restartingInactiveSamePath = false;
		int generation;
		Func<string, IDirectoryWatcher> factory;
		lock (_watcherSync)
		{
			if (Volatile.Read(ref _disposed) != 0)
			{
				Interlocked.Increment(ref _watcherGeneration);
				_pendingWatchedPath = null;
				oldWatcher = _directoryWatcher;
				_directoryWatcher = null;
				generation = -1;
				factory = null!;
			}
			else if (_directoryWatcher is { } existing
				&& existing.IsActive
				&& PaneTabViewModel.AreSameViewStatePath(existing.WatchedPath, targetPath))
			{
				return;
			}
			else if (_pendingWatchedPath is { } pending
				&& PaneTabViewModel.AreSameViewStatePath(pending, targetPath))
			{
				return;
			}
			else
			{
				oldWatcher = _directoryWatcher;
				restartingInactiveSamePath = oldWatcher is not null
					&& !oldWatcher.IsActive
					&& PaneTabViewModel.AreSameViewStatePath(oldWatcher.WatchedPath, targetPath);
				_directoryWatcher = null;
				_pendingWatchedPath = targetPath;
				generation = Interlocked.Increment(ref _watcherGeneration);
				factory = _directoryWatcherFactory
					?? (p => new LocalDirectoryWatcher(p, timeProvider: _timeProvider));
			}
		}

		if (oldWatcher is not null)
		{
			UnsubscribeAndDisposeWatcher(oldWatcher, disposeSynchronously: false);
		}

		if (restartingInactiveSamePath)
		{
			Volatile.Write(ref _autoRefreshPendingPath, targetPath);
			ScheduleFlushPendingAutoRefresh();
		}

		if (generation < 0 || Volatile.Read(ref _disposed) != 0)
		{
			return;
		}

		var startTask = StartDirectoryWatcherAsync(generation, targetPath, factory);
		lock (_watcherSync)
		{
			if (generation == _watcherGeneration && !startTask.IsCompleted)
			{
				_watcherStartTask = startTask;
			}
		}
	}

	private Task StartDirectoryWatcherAsync(
		int generation,
		string targetPath,
		Func<string, IDirectoryWatcher> factory) =>
		Task.Run(() =>
		{
			try
			{
				if (Volatile.Read(ref _disposed) != 0
					|| generation != Volatile.Read(ref _watcherGeneration))
				{
					return;
				}

				bool exists;
				try
				{
					exists = System.IO.Directory.Exists(targetPath);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
				{
					exists = false;
				}

				if (!exists
					|| Volatile.Read(ref _disposed) != 0
					|| generation != Volatile.Read(ref _watcherGeneration))
				{
					ClearPendingWatchedPathIfCurrent(generation);
					return;
				}

				IDirectoryWatcher? candidate;
				try
				{
					candidate = factory(targetPath);
				}
				catch (Exception ex) when (ex is IOException
					or UnauthorizedAccessException
					or DirectoryNotFoundException
					or ArgumentException
					or NotSupportedException
					or PlatformNotSupportedException
					or ObjectDisposedException)
				{
					Logger.Warn($"Could not start directory watcher for '{targetPath}': {ex.Message}");
					ClearPendingWatchedPathIfCurrent(generation);
					return;
				}

				var attached = false;
				lock (_watcherSync)
				{
					if (Volatile.Read(ref _disposed) == 0
						&& generation == _watcherGeneration
						&& candidate.IsActive
						&& CanWatchDirectory(targetPath))
					{
						candidate.DirectoryChanged += OnWatchedDirectoryChanged;
						_directoryWatcher = candidate;
						_pendingWatchedPath = null;
						attached = true;
					}
					else if (generation == _watcherGeneration)
					{
						_pendingWatchedPath = null;
					}
				}

				if (!attached)
				{
					UnsubscribeAndDisposeWatcher(candidate, disposeSynchronously: true);
				}
				else
				{
					ScheduleFlushPendingAutoRefresh();
				}
			}
			finally
			{
				lock (_watcherSync)
				{
					if (generation == _watcherGeneration)
					{
						_watcherStartTask = null;
					}
				}
			}
		});

	private void ClearPendingWatchedPathIfCurrent(int generation)
	{
		lock (_watcherSync)
		{
			if (generation == _watcherGeneration)
			{
				_pendingWatchedPath = null;
			}
		}
	}

	private void DisposeDirectoryWatcher(bool disposeSynchronously = true)
	{
		IDirectoryWatcher? oldWatcher;
		lock (_watcherSync)
		{
			Interlocked.Increment(ref _watcherGeneration);
			_pendingWatchedPath = null;
			oldWatcher = _directoryWatcher;
			_directoryWatcher = null;
		}
		Volatile.Write(ref _autoRefreshPendingPath, null);

		if (oldWatcher is not null)
		{
			UnsubscribeAndDisposeWatcher(oldWatcher, disposeSynchronously);
		}
	}

	private void UnsubscribeAndDisposeWatcher(IDirectoryWatcher watcher, bool disposeSynchronously)
	{
		watcher.DirectoryChanged -= OnWatchedDirectoryChanged;
		if (disposeSynchronously)
		{
			DisposeWatcherSafe(watcher);
		}
		else
		{
			var disposeTask = Task.Run(() => DisposeWatcherSafe(watcher));
			lock (_watcherSync)
			{
				_watcherDisposeTask = _watcherDisposeTask is null || _watcherDisposeTask.IsCompleted
					? disposeTask
					: Task.WhenAll(_watcherDisposeTask, disposeTask);
			}
		}
	}

	private static void DisposeWatcherSafe(IDirectoryWatcher watcher)
	{
		try
		{
			watcher.Dispose();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
		{
		}
	}

	private void OnWatchedDirectoryChanged(object? sender, DirectoryChangedEventArgs e)
	{
		if (Volatile.Read(ref _disposed) != 0 || sender is not IDirectoryWatcher watcher)
		{
			return;
		}

		if (!ReferenceEquals(Volatile.Read(ref _directoryWatcher), watcher))
		{
			return;
		}

		_ = HandleWatchedDirectoryChangedAsync(watcher, e.DirectoryPath);
	}

	private void ScheduleFlushPendingAutoRefresh()
	{
		if (Volatile.Read(ref _disposed) != 0
			|| Volatile.Read(ref _autoRefreshInFlight) != 0
			|| Volatile.Read(ref _autoRefreshPendingPath) is null)
		{
			return;
		}

		Dispatcher.UIThread.Post(TryFlushPendingAutoRefresh, DispatcherPriority.Background);
	}

	private void TryFlushPendingAutoRefresh()
	{
		if (Volatile.Read(ref _disposed) != 0
			|| Volatile.Read(ref _autoRefreshInFlight) != 0
			|| Volatile.Read(ref _watcherUpdateSuppressCount) != 0
			|| IsTransferring
			|| IsEditingPath)
		{
			return;
		}

		var pendingPath = Interlocked.Exchange(ref _autoRefreshPendingPath, null);
		if (string.IsNullOrWhiteSpace(pendingPath))
		{
			return;
		}

		if (!CanWatchDirectory(pendingPath)
			|| !PaneTabViewModel.AreSameViewStatePath(CurrentPath, pendingPath))
		{
			return;
		}

		var watcher = Volatile.Read(ref _directoryWatcher);
		if (watcher is not null && !PaneTabViewModel.AreSameViewStatePath(watcher.WatchedPath, pendingPath))
		{
			return;
		}

		// watcher may be null when UpdateDirectoryWatcher cleared an inactive watcher after a
		// deletion or overflow event while a replacement start is still pending, failed, or exited
		// because the directory no longer exists; flush anyway so deletion triggers ancestor fallback.
		_ = StartSilentAutoRefreshAsync(pendingPath, requiredWatcher: watcher);
	}

	private Task HandleWatchedDirectoryChangedAsync(IDirectoryWatcher watcher, string watchedPath) =>
		StartSilentAutoRefreshAsync(watchedPath, requiredWatcher: watcher);

	private async Task StartSilentAutoRefreshAsync(string watchedPath, IDirectoryWatcher? requiredWatcher)
	{
		var claimed = false;
		try
		{
			Task? refreshTask = null;
			await RunOnUiThreadAsync(() =>
			{
				if (Volatile.Read(ref _disposed) != 0)
				{
					return;
				}

				if (requiredWatcher is not null
					&& !ReferenceEquals(Volatile.Read(ref _directoryWatcher), requiredWatcher))
				{
					return;
				}

				if (!_main.CanOpenFilesLocally
					|| !_main.AutoRefreshLocalFolders
					|| _fileProvider is InMemoryFileProvider
					|| IsInlineSearchMode
					|| IsComputerRoot
					|| string.IsNullOrWhiteSpace(CurrentPath))
				{
					DisposeDirectoryWatcher(disposeSynchronously: false);
					return;
				}

				if (!PaneTabViewModel.AreSameViewStatePath(CurrentPath, watchedPath))
				{
					return;
				}

				if (IsTransferring || IsEditingPath)
				{
					Volatile.Write(ref _autoRefreshPendingPath, watchedPath);
					return;
				}

				if (IsLoading || Interlocked.CompareExchange(ref _autoRefreshInFlight, 1, 0) != 0)
				{
					Interlocked.Exchange(ref _autoRefreshPendingPath, watchedPath);
					if (!IsLoading && Volatile.Read(ref _autoRefreshInFlight) == 0)
					{
						ScheduleFlushPendingAutoRefresh();
					}
					return;
				}

				claimed = true;
				Volatile.Write(ref _autoRefreshPendingPath, null);
				var restore = BuildRefreshRestore();
				SetPendingFilterOnLoad(string.IsNullOrEmpty(Filter) ? null : Filter, silentRefreshFilterVersion: _filterVersion);
				refreshTask = TryNavigateTo(
					CurrentPath,
					recordHistory: false,
					viewStateRestore: restore,
					silentErrors: true);
			});

			if (refreshTask is not null)
			{
				await refreshTask;
			}
		}
		catch (Exception ex)
		{
			Logger.Warn($"Live auto-refresh failed for '{watchedPath}': {ex.Message}");
		}
		finally
		{
			if (claimed)
			{
				Interlocked.Exchange(ref _autoRefreshInFlight, 0);
				ScheduleFlushPendingAutoRefresh();
			}
		}
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}
		DisposeDirectoryWatcher();
		CancelPendingInlineSearchDebounce();

		Search.Dispose();
		var volumeCts = Interlocked.Exchange(ref _volumeSpaceCts, null);
		CancelAndDisposeCts(volumeCts);
	}

	private static (int Dirs, int Files, long FileBytes) ComputeEntryStats(IEnumerable<FileViewModel> entries)
	{
		var dirs = 0;
		var files = 0;
		long fileBytes = 0;
		foreach (var entry in entries)
		{
			if (entry is ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
			{
				continue;
			}

			if (entry.IsDirectory)
			{
				dirs++;
			}
			else
			{
				files++;
				if (entry.SizeBytes > 0)
				{
					fileBytes += entry.SizeBytes;
				}
			}
		}

		return (dirs, files, fileBytes);
	}

	private void RecomputeUnfilteredCounts()
	{
		var (dirs, files, bytes) = ComputeEntryStats(_allEntries);
		UpdateTelemetryProperty(ref _totalDirectoryCount, dirs, nameof(TotalDirectoryCount));
		UpdateTelemetryProperty(ref _totalFileCount, files, nameof(TotalFileCount));
		UpdateTelemetryProperty(ref _totalItemCount, dirs + files, nameof(TotalItemCount));
		UpdateTelemetryProperty(ref _totalFileBytes, bytes, nameof(TotalFileBytes));
	}

	private void RecomputeVisibleCounts(IEnumerable<FileViewModel>? visibleEntries = null)
	{
		var (dirs, files, bytes) = ComputeEntryStats(visibleEntries ?? _files);
		UpdateTelemetryProperty(ref _visibleDirectoryCount, dirs, nameof(VisibleDirectoryCount));
		UpdateTelemetryProperty(ref _visibleFileCount, files, nameof(VisibleFileCount));
		UpdateTelemetryProperty(ref _visibleItemCount, dirs + files, nameof(VisibleItemCount));
		UpdateTelemetryProperty(ref _visibleFileBytes, bytes, nameof(VisibleFileBytes));
	}

	private void RecomputeMarkedCounts()
	{
		var marked = MarkedItems?.GetItems() ?? [];
		var (dirs, files, bytes) = ComputeEntryStats(marked);
		UpdateTelemetryProperty(ref _markedDirectoryCount, dirs, nameof(MarkedDirectoryCount));
		UpdateTelemetryProperty(ref _markedFileCount, files, nameof(MarkedFileCount));
		UpdateTelemetryProperty(ref _markedItemCount, dirs + files, nameof(MarkedItemCount));
		UpdateTelemetryProperty(ref _markedFileBytes, bytes, nameof(MarkedFileBytes));
	}

	private void SetOperationTelemetry(
		PaneOperationKind kind,
		int itemsDone,
		int itemsTotal,
		long bytesDone,
		long bytesTotal,
		double? bytesPerSecond,
		double percent)
	{
		var next = new PaneOperationTelemetry(kind, itemsDone, itemsTotal, bytesDone, bytesTotal, bytesPerSecond, percent);
		var version = Interlocked.Increment(ref _operationTelemetryVersion);

		void Apply()
		{
			if (Volatile.Read(ref _disposed) != 0 || version != Volatile.Read(ref _operationTelemetryVersion))
			{
				return;
			}

			var prev = Interlocked.Exchange(ref _operationTelemetry, next);
			if (Equals(prev, next))
			{
				return;
			}

			if (prev.Kind != next.Kind) this.RaisePropertyChanged(nameof(ActiveOperationKind));
			if (prev.ItemsDone != next.ItemsDone) this.RaisePropertyChanged(nameof(OperationItemsDone));
			if (prev.ItemsTotal != next.ItemsTotal) this.RaisePropertyChanged(nameof(OperationItemsTotal));
			if (prev.BytesDone != next.BytesDone) this.RaisePropertyChanged(nameof(OperationBytesDone));
			if (prev.BytesTotal != next.BytesTotal) this.RaisePropertyChanged(nameof(OperationBytesTotal));
			if (prev.BytesPerSecond != next.BytesPerSecond) this.RaisePropertyChanged(nameof(OperationBytesPerSecond));
			if (prev.Percent != next.Percent) this.RaisePropertyChanged(nameof(OperationPercent));
			this.RaisePropertyChanged(nameof(OperationTelemetry));
			StatusTelemetryChanged?.Invoke(this, EventArgs.Empty);
		}

		if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
		{
			Apply();
		}
		else
		{
			Dispatcher.UIThread.Post(Apply);
		}
	}

	private void ResetOperationTelemetry() =>
		SetOperationTelemetry(PaneOperationKind.None, 0, 0, 0, 0, null, 0);

	private bool UpdateTelemetryProperty<T>(ref T backingField, T value, string propertyName)
	{
		if (EqualityComparer<T>.Default.Equals(backingField, value))
		{
			return false;
		}

		backingField = value;
		this.RaisePropertyChanged(propertyName);
		return true;
	}

	/// <summary>The item currently under the pane's cursor; updated as the user moves through the list.</summary>
	public FileViewModel? CursorItem
	{
		get => _cursorItem;
		set
		{
			if (ReferenceEquals(_cursorItem, value))
			{
				return;
			}

			_cursorItem = value;
			this.RaisePropertyChanged(nameof(CursorItem));
			CursorItemChanged?.Invoke(this, value);
		}
	}

	private FileViewModel? _cursorItem;

	public event EventHandler<FileViewModel?>? CursorItemChanged;

	private static FileViewModel ResolveSearchMatchLineItem(FileViewModel item) => item switch
	{
		SearchMatchLineFileViewModel matchLine => matchLine.ParentResult,
		SearchMoreMatchesRowViewModel moreMatches => moreMatches.ParentResult,
		_ => item,
	};

	/// <summary>Returns the best single item candidate in this pane for previewing.</summary>
	public FileViewModel? GetPreviewCandidate()
	{
		var candidate = CursorItem ?? PickedItems?.GetItems().FirstOrDefault();
		return candidate is not null ? ResolveSearchMatchLineItem(candidate) : null;
	}

	public bool HasFocus
	{
		get => _fileListFocused || _isEditingPath || _isSearchInputFocused;
		set
		{
			var previousEffective = HasFocus;
			_fileListFocused = value;
			var nextEffective = HasFocus;
			if (previousEffective != nextEffective)
			{
				this.RaisePropertyChanged(nameof(HasFocus));
				this.RaisePropertyChanged(nameof(Background));
				if (nextEffective)
				{
					_main.NotifyPaneFocused(this);
				}
			}
			else if (value)
			{
				_main.NotifyPaneFocused(this);
			}
		}
	}

	public bool IsLoading
	{
		get;
		private set
		{
			var wasLoading = field;
			this.RaiseAndSetIfChanged(ref field, value);
			if (wasLoading && !value)
			{
				ScheduleFlushPendingAutoRefresh();
			}
		}
	}

	public bool IsDelayedLoadingVisible
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public string LoadingIndicatorText
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = "Loading folder...";

	public ICommand CancelNavigationCommand { get; }

	public bool IsTransferring
	{
		get;
		private set
		{
			var wasTransferring = field;
			this.RaiseAndSetIfChanged(ref field, value);
			if (wasTransferring && !value)
			{
				ScheduleFlushPendingAutoRefresh();
			}
		}
	}

	/// <summary>The line under the list: what the transfer is doing now, or how it ended.</summary>
	public string TransferStatus
	{
		get => _transferStatus;
		private set
		{
			this.RaiseAndSetIfChanged(ref _transferStatus, value);
			this.RaisePropertyChanged(nameof(HasTransferStatus));
		}
	}

	public bool HasTransferStatus => !string.IsNullOrEmpty(_transferStatus);

	public double Percent
	{
		get => _percent;
		private set => this.RaiseAndSetIfChanged(ref _percent, value);
	}

	public ICommand CancelTransferCommand { get; }

	public void CancelTransfer()
	{
		_transferCancellation?.Cancel();
	}

	/// <summary>
	/// The text typed into this pane's filter; empty means no filter. Cleared by Escape, by
	/// backspacing away the last character and by navigation, but it survives focus moving to the
	/// other pane - the filter belongs to the pane, not to the focus.
	/// </summary>
	public string Filter
	{
		get => _filter;
		private set
		{
			if (_filter == value)
			{
				return;
			}

			_filter = value;
			_filterVersion++;
			this.RaisePropertyChanged(nameof(Filter));
			this.RaisePropertyChanged(nameof(HasFilter));
			ApplyFilter();
		}
	}

	public bool HasFilter => !string.IsNullOrEmpty(_filter);

	/// <summary>The line the pane shows over an empty list: "no matches" or "no files".</summary>
	public string EmptyMessage
	{
		get => _emptyMessage;
		private set
		{
			if (_emptyMessage == value)
			{
				return;
			}

			_emptyMessage = value;
			this.RaisePropertyChanged(nameof(EmptyMessage));
			this.RaisePropertyChanged(nameof(HasEmptyMessage));
		}
	}

	public bool HasEmptyMessage => !string.IsNullOrEmpty(_emptyMessage);

	/// <summary>
	/// What went wrong reading this pane's directory, when something did. The list underneath is
	/// left as it was: a server that goes away mid-session is no reason to take the files the user
	/// was looking at off the screen, so the pane shows what failed over the listing instead of
	/// replacing it.
	/// </summary>
	public string ErrorMessage
	{
		get => _errorMessage;
		private set
		{
			if (_errorMessage == value)
			{
				return;
			}

			_errorMessage = value;
			this.RaisePropertyChanged(nameof(ErrorMessage));
			this.RaisePropertyChanged(nameof(HasError));
		}
	}

	public bool HasError => !string.IsNullOrEmpty(_errorMessage);

	/// <summary>
	/// Puts a failure in front of the user without emptying the pane, and takes down the "nothing
	/// here" line: it would be an answer to a question we never got answered. A listing that does
	/// arrive afterwards is that answer, so <see cref="SetListing"/> clears this again.
	/// </summary>
	public void ShowError(string message)
	{
		Logger.Error(message);
		ErrorMessage = message;
		IsDelayedLoadingVisible = false;
		IsLoading = false;
		EmptyMessage = string.Empty;
	}

	public void ClearError()
	{
		_isPathEditError = false;
		ErrorMessage = string.Empty;
		if (!string.IsNullOrEmpty(CurrentPath))
		{
			var hasVisibleEntries = _files.Any(f => f is not ParentDirectoryFileViewModel);
			EmptyMessage = hasVisibleEntries
				? string.Empty
				: HasFilter
					? "no matches"
					: "no files";
		}
	}

	/// <summary>
	/// Puts a failed read in front of the user in the one dialog as well as in the pane. The pane's
	/// line says what could not be read and keeps the last listing it did read; the dialog carries the
	/// full failure and offers to try again, which a line of text cannot.
	/// </summary>
	private async Task ReportFailure(string title, string summary, Exception failure, Func<Task> retry)
	{
		if (_main.IsReconnecting)
			return;

		var choice = await _main.ShowFailureAsync(
			title,
			summary,
			failure.ToString(),
			ErrorCatalog.Classify(failure));

		if (choice == ErrorDialogChoice.Retry)
		{
			await retry();
		}
	}

	/// <summary>
	/// Returns whether <paramref name="text"/> is printable filter input (rejecting whitespace-only
	/// strings, ASCII/Unicode control characters such as Escape/Delete/Backspace, and macOS
	/// function-key Private Use Area code points).
	/// </summary>
	public static bool IsPrintableFilterText(string? text)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return false;
		}

		foreach (var ch in text)
		{
			if (char.IsControl(ch) || (ch >= '\uF700' && ch <= '\uF8FF'))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Extends the filter with a printable character someone typed at a focused pane, and answers
	/// whether the pane took it. There is no shortcut to start filtering (requirement 1): the first
	/// character typed is already the filter.
	/// </summary>
	public bool HandleText(string? text)
	{
		if (!IsPrintableFilterText(text))
		{
			return false;
		}

		Filter += text;
		return true;
	}

	/// <summary>Drops the whole filter. False when there was no filter to drop.</summary>
	public bool HandleEscape()
	{
		if (!HasFilter)
		{
			return false;
		}

		Filter = string.Empty;
		return true;
	}

	/// <summary>
	/// The characters of a visible row's name that the filter matched, or null when the row is not
	/// highlighted at all (no filter, or a row the filter did not match). Built once by
	/// <see cref="ApplyFilter"/>, so the renderer can ask for it every frame without matching again.
	/// </summary>
	public IReadOnlyList<int>? GetMatchedIndices(FileViewModel file) =>
		_matchIndices != null && _matchIndices.TryGetValue(file, out var indices) ? indices : null;

	private void RefreshSortedEntries() =>
		_sortedEntries = FileColumnSorter.Sort(_allEntries, ActiveSort, _columns);

	/// <summary>
	/// Rewrites the visible list as the filtered subsequence of the cached sorted listing and
	/// recomputes the match mask the pane draws with. The ".." row is navigation: it is kept while
	/// no filter is set and hidden while one is, so the first visible row is the first match.
	/// </summary>
	private void ApplyFilter()
	{
		var ordered = _sortedEntries;
		var visible = new List<FileViewModel>(ordered.Count);
		var matchedIndices = HasFilter ? new Dictionary<FileViewModel, IReadOnlyList<int>>() : null;
		HashSet<SearchResultFileViewModel>? matchedParents = matchedIndices != null
			? new HashSet<SearchResultFileViewModel>(ReferenceEqualityComparer.Instance)
			: null;
		var filesShown = 0;
		foreach (var entry in ordered)
		{
			if (entry is ParentDirectoryFileViewModel)
			{
				// Review round 1: while a filter is set the ".." row is hidden, so the first
				// visible row is the first match and Enter goes straight into it.
				if (!HasFilter && !IsInlineSearchMode)
				{
					visible.Add(entry);
				}

				continue;
			}

			if (entry is SearchMatchLineFileViewModel matchLine)
			{
				if (matchedParents is null || matchedParents.Contains(matchLine.ParentResult))
				{
					visible.Add(matchLine);
				}
				continue;
			}

			if (entry is SearchMoreMatchesRowViewModel moreMatches)
			{
				if (matchedParents is null || matchedParents.Contains(moreMatches.ParentResult))
				{
					visible.Add(moreMatches);
				}
				continue;
			}

			if (matchedIndices != null)
			{
				var indices = FuzzyMatcher.Match(_filter, entry.Name);
				if (indices == null)
				{
					// Requirement 6: a row the filter hides leaves the list entirely.
					continue;
				}

				matchedIndices[entry] = indices;
				if (entry is SearchResultFileViewModel sr)
				{
					matchedParents?.Add(sr);
				}
			}

			visible.Add(entry);
			filesShown += 1;
		}

		_matchIndices = matchedIndices;
		ThumbnailLoader.ResetListing();
		_files.Load(visible);

		RecomputeVisibleCounts(visible);
		RecomputeMarkedCounts();
		StatusTelemetryChanged?.Invoke(this, EventArgs.Empty);

		EmptyMessage = filesShown > 0
			? string.Empty
			: IsInlineSearchMode && (SearchContext.IsSearching || IsSearchEmptyQuery || SearchContext.HasValidationErrors || HasNoMatchesWithDefaultExclusions)
				? string.Empty
				: HasFilter || IsInlineSearchMode
					? "no matches"
					: "no files";
	}

	public bool HasActivatableItem => (PickedItems?.GetItems().Any() ?? false) || CursorItem is not null;

	public bool HasActionableItem => GetPickedNonParentItems().Count > 0;

	public bool HasSingleFileSelected => GetPickedNonParentItems() is [var only] && !only.IsDirectory;

	public bool HandleEnter()
	{
		var picked = GetPickedNonParentItems();
		if (picked.Count == 0 && CursorItem is ParentDirectoryFileViewModel)
		{
			picked = [CursorItem];
		}

		if (picked.Count == 0)
		{
			Logger.Debug("No selected files.");
			return false;
		}

		if (picked.Count > 1)
		{
			Logger.Debug("Multiple files selected.");
			_ = ShowMultiOpenRefusalAsync(picked.Count);
			return true;
		}

		ActivateEntry(picked[0]);
		return true;
	}

	private async Task ShowMultiOpenRefusalAsync(int count)
	{
		await _main.ShowOperationFailuresAsync(
			"Open",
			"Cannot open multiple items",
			$"Select a single item to open ({count} items selected).",
			Array.Empty<OperationFailureItem>(),
			canRetry: false);
		RequestFocus();
	}

	public bool HandleBackspace()
	{
		if (HasFilter)
		{
			// Requirement 9: backspace edits the filter until it is empty, and only then does it
			// mean "up one directory" again. Slice by text elements so UTF-16 surrogate pairs
			// (such as emoji) and combining sequences are removed whole.
			var starts = System.Globalization.StringInfo.ParseCombiningCharacters(_filter);
			Filter = starts.Length > 1 ? _filter[..starts[^1]] : string.Empty;
			return true;
		}

		if (IsInlineSearchMode)
		{
			return false;
		}

		Logger.Debug("Navigate up...");
		var parent = _parentPath;
		if (parent == null)
		{
			Logger.Debug("  Null");
			return false;
		}

		Logger.Debug($"  Navigating to {parent}");
		CaptureCurrentViewState();
		ClearPendingFilterOnLoad();
		var restore = BuildNavigateUpRestore(parent);
		TryNavigateTo(parent, viewStateRestore: restore);
		return true;
	}

	/// <summary>
	/// Suggests the initial folder name for F7 based on the item under the cursor, falling back to
	/// <see cref="FileNameRules.DefaultNewFolderName"/> when nothing or <c>".."</c> is focused.
	/// </summary>
	internal string GetSuggestedNewFolderName()
	{
		var candidate = CursorItem ?? PickedItems?.GetItems().FirstOrDefault();
		if (candidate is ParentDirectoryFileViewModel)
		{
			candidate = null;
		}

		var isWindows = FileSystemPath.IsWindowsPath(CurrentPath);
		var existingNames = new HashSet<string>(
			_allEntries
				.Where(e => e is not ParentDirectoryFileViewModel)
				.Select(e => e.Name),
			StringComparer.OrdinalIgnoreCase);

		return FileNameRules.MakeUniqueFolderName(
			candidate?.Name,
			candidate?.IsDirectory ?? false,
			existingNames.Contains,
			isWindows);
	}

	/// <summary>
	/// F7: prompts for a new folder name in <see cref="CurrentPath"/>, validates syntax and existing
	/// listing collisions inline, creates it server-side, re-lists without adding duplicate history,
	/// and selects the new row.
	/// </summary>
	public async Task PromptNewFolder()
	{
		if (IsInlineSearchMode)
		{
			TransferStatus = "Cannot transfer or create files inside search results";
			Logger.Debug("Cannot create a folder inside search results.");
			return;
		}

		if (IsComputerRoot)
		{
			TransferStatus = $"Cannot create folders in {FileSystemPath.ComputerRootDisplayName}.";
			Logger.Debug("Cannot create a folder inside computer://.");
			return;
		}

		if (string.IsNullOrWhiteSpace(CurrentPath))
		{
			Logger.Debug("Cannot create a folder before the pane has a current path.");
			return;
		}

		var isWindows = FileSystemPath.IsWindowsPath(CurrentPath);
		var existingNames = new HashSet<string>(
			_allEntries
				.Where(e => e is not ParentDirectoryFileViewModel)
				.Select(e => e.Name),
			isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		var dialog = new TextInputDialogViewModel(
			"New folder",
			$"Create folder in {CurrentPath}:",
			GetSuggestedNewFolderName(),
			"Create",
			value =>
			{
				var syntaxError = FileNameRules.ValidateEntryName(value, isWindows);
				if (syntaxError is not null)
				{
					return syntaxError;
				}

				return existingNames.Contains(value)
					? $"An item named '{value}' already exists."
					: null;
			});

		bool? confirmed;
		try
		{
			confirmed = await _dialogService.ShowDialogAsync(_main, dialog);
		}
		catch (Exception ex)
		{
			Logger.Error($"Error showing new folder dialog: {ex}");
			return;
		}

		if (confirmed != true)
		{
			RequestFocus();
			return;
		}

		await CreateDirectoryAsync(dialog.Text);
	}

	/// <summary>
	/// Creates a single-level folder named <paramref name="name"/> in <see cref="CurrentPath"/>,
	/// reporting validation or provider errors in a dialog without silently renaming on collision.
	/// </summary>
	public async Task<bool> CreateDirectoryAsync(string name)
	{
		if (IsInlineSearchMode)
		{
			TransferStatus = "Cannot transfer or create files inside search results";
			return false;
		}

		if (IsComputerRoot)
		{
			TransferStatus = $"Cannot create folders in {FileSystemPath.ComputerRootDisplayName}.";
			return false;
		}

		if (string.IsNullOrWhiteSpace(CurrentPath))
		{
			return false;
		}

		var parentPath = CurrentPath;
		var validationError = FileNameRules.ValidateEntryName(name, FileSystemPath.IsWindowsPath(parentPath));
		if (validationError is not null)
		{
			await _main.ShowFailureAsync(
				"Invalid folder name",
				validationError,
				errorClass: ErrorClass.Filesystem,
				canRetry: false);
			RequestFocus();
			return false;
		}

		string createdPath;
		try
		{
			createdPath = await _fileProvider.CreateDirectory(parentPath, name);
		}
		catch (Exception ex)
		{
			Logger.Error($"Error creating folder '{name}' in '{parentPath}': {ex}");
			var errorClass = ex is ArgumentException ? ErrorClass.Filesystem : ErrorCatalog.Classify(ex);
			var choice = await _main.ShowFailureAsync(
				"Could not create folder",
				$"Could not create folder '{name}' in '{parentPath}'. {FailureText.Describe(ex)}",
				ex.ToString(),
				errorClass,
				canRetry: true);
			if (choice == ErrorDialogChoice.Retry && TransferPaths.IsSamePath(CurrentPath, parentPath))
			{
				return await CreateDirectoryAsync(name);
			}

			if (TransferPaths.IsSamePath(CurrentPath, parentPath))
			{
				RequestFocus();
			}
			return false;
		}

		if (TransferPaths.IsSamePath(CurrentPath, parentPath))
		{
			ClearPendingFilterOnLoad();
			await TryNavigateTo(parentPath, recordHistory: false, selectFullPath: createdPath, selectName: name);
			RequestFocus();
		}

		await _main.RefreshOppositePaneIfSameDirectoryAsync(this, parentPath);
		return true;
	}

	/// <summary>
	/// Shift+F6 / F2: prompts to rename the item currently under the cursor (ignoring multi-selection
	/// and never renaming <c>..</c>), validates inline, renames server-side, updates open tabs/opposite
	/// pane if a directory was renamed, and lands the cursor on the renamed row.
	/// </summary>
	public async Task PromptRename()
	{
		if (IsComputerRoot)
		{
			TransferStatus = $"Cannot rename items in {FileSystemPath.ComputerRootDisplayName}.";
			return;
		}

		if (IsTransferring || string.IsNullOrWhiteSpace(CurrentPath))
		{
			return;
		}

		var target = CursorItem ?? PickedItems?.GetItems().FirstOrDefault();
		if (target is SearchMatchLineFileViewModel matchLine)
		{
			target = matchLine.ParentResult;
		}
		else if (target is SearchMoreMatchesRowViewModel)
		{
			return;
		}

		if (target is null or ParentDirectoryFileViewModel or DriveFileViewModel)
		{
			Logger.Debug("Nothing under cursor to rename.");
			return;
		}

		var parentPath = FileSystemPath.GetParentDirectory(target.FullPath) ?? CurrentPath;
		var isWindows = FileSystemPath.IsWindowsPath(parentPath);
		var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		var stemLength = FileNameRules.GetStemSelectionLength(target.Name, target.IsDirectory);

		var dialog = new TextInputDialogViewModel(
			"Rename",
			$"Rename \"{target.Name}\" to:",
			target.Name,
			"Rename",
			validate: value =>
			{
				if (string.Equals(value, target.Name, StringComparison.Ordinal))
				{
					return null;
				}

				var syntaxError = FileNameRules.ValidateEntryName(value, isWindows);
				if (syntaxError is not null)
				{
					return syntaxError;
				}

				var collides = _allEntries.Any(e =>
					e is not ParentDirectoryFileViewModel
					and not SearchMatchLineFileViewModel
					and not SearchMoreMatchesRowViewModel
					&& (!IsInlineSearchMode || TransferPaths.IsSamePath(FileSystemPath.GetParentDirectory(e.FullPath) ?? string.Empty, parentPath))
					&& !string.Equals(e.Name, target.Name, StringComparison.Ordinal)
					&& string.Equals(e.Name, value, comparison));
				return collides ? $"An item named '{value}' already exists." : null;
			},
			initialSelectionStart: 0,
			initialSelectionEnd: stemLength);

		bool? confirmed;
		try
		{
			confirmed = await _dialogService.ShowDialogAsync(_main, dialog);
		}
		catch (Exception ex)
		{
			Logger.Error($"Error showing rename dialog: {ex}");
			return;
		}

		if (confirmed != true)
		{
			RequestFocus();
			return;
		}

		await RenameEntryAsync(target, dialog.Text);
	}

	/// <summary>
	/// Renames <paramref name="target"/> to <paramref name="newName"/>, handling no-ops silently,
	/// reporting expected filesystem errors via <see cref="OperationFailureDialogViewModel"/>, and
	/// landing the cursor on the renamed row.
	/// </summary>
	public async Task<bool> RenameEntryAsync(FileViewModel target, string newName)
	{
		ArgumentNullException.ThrowIfNull(target);
		if (target is SearchMatchLineFileViewModel matchLine)
		{
			target = matchLine.ParentResult;
		}
		else if (target is SearchMoreMatchesRowViewModel)
		{
			return false;
		}

		if (IsComputerRoot || target is DriveFileViewModel)
		{
			TransferStatus = $"Cannot rename items in {FileSystemPath.ComputerRootDisplayName}.";
			return false;
		}

		if (target is ParentDirectoryFileViewModel || string.IsNullOrWhiteSpace(CurrentPath))
		{
			return false;
		}

		if (string.Equals(target.Name, newName, StringComparison.Ordinal))
		{
			RequestFocus();
			return true;
		}

		var wasInlineSearch = IsInlineSearchMode;
		var activeDirectory = CurrentPath;
		var parentPath = FileSystemPath.GetParentDirectory(target.FullPath) ?? activeDirectory;
		var oldFullPath = target.FullPath;
		var isWindows = FileSystemPath.IsWindowsPath(parentPath);
		var validationError = FileNameRules.ValidateEntryName(newName, isWindows);
		if (validationError is not null)
		{
			await _main.ShowOperationFailuresAsync(
				"Invalid name",
				$"Could not rename \"{target.Name}\".",
				null,
				[new OperationFailureItem(target.FullPath, validationError)]);
			RequestFocus();
			return false;
		}

		string newFullPath;
		try
		{
			using var watcherScope = target.IsDirectory
				? await _main.SuspendDirectoryWatchersForPathsAsync([target.FullPath])
				: null;
			newFullPath = await _fileProvider.Rename(target.FullPath, newName);
		}
		catch (Exception ex)
		{
			Logger.Error($"Error renaming '{target.FullPath}' to '{newName}': {ex}");
			var errorClass = ex is ArgumentException ? ErrorClass.Filesystem : ErrorCatalog.Classify(ex);
			if (errorClass is ErrorClass.Filesystem or ErrorClass.DiskSpace)
			{
				await _main.ShowOperationFailuresAsync(
					"Rename failed",
					$"Could not rename \"{target.Name}\".",
					null,
					[new OperationFailureItem(target.FullPath, FailureText.Describe(ex))]);
				if (TransferPaths.IsSamePath(CurrentPath, activeDirectory))
				{
					RequestFocus();
				}
				return false;
			}

			var choice = await _main.ShowFailureAsync(
				"Rename failed",
				$"Could not rename \"{target.Name}\". {FailureText.Describe(ex)}",
				ex.ToString(),
				errorClass,
				canRetry: true);
			if (choice == ErrorDialogChoice.Retry && TransferPaths.IsSamePath(CurrentPath, activeDirectory))
			{
				return await RenameEntryAsync(target, newName);
			}

			if (TransferPaths.IsSamePath(CurrentPath, activeDirectory))
			{
				RequestFocus();
			}
			return false;
		}

		if (IsInlineSearchMode && wasInlineSearch)
		{
			ApplyRenameInPlaceInSearch(oldFullPath, newFullPath);
			RequestFocus();
		}
		else if (TransferPaths.IsSamePath(CurrentPath, activeDirectory))
		{
			SetPendingFilterOnLoad(HasFilter && FuzzyMatcher.Match(_filter, newName) is not null
				? _filter
				: null);
			await TryNavigateTo(
				activeDirectory,
				recordHistory: false,
				selectFullPath: newFullPath,
				selectName: newName);
			RequestFocus();
		}

		await _main.NotifyPathRenamedAsync(this, parentPath, oldFullPath, newFullPath, target.IsDirectory);
		return true;
	}

	/// <summary>
	/// F8 / Delete (Trash on local, permanent on remote/mock) or Shift+F8 / Shift+Delete (always
	/// permanent): confirms with async directory sizing, runs cancellable deletion, reports any
	/// per-item OS failures calmly without stack traces, and updates surviving cursor/tabs.
	/// </summary>
	public async Task PromptDelete(bool permanent = false)
	{
		if (IsComputerRoot)
		{
			TransferStatus = $"Cannot delete items in {FileSystemPath.ComputerRootDisplayName}.";
			return;
		}

		if (IsTransferring || string.IsNullOrWhiteSpace(CurrentPath))
		{
			return;
		}

		var picked = GetPickedNonParentItems().ToList();
		if (picked.Count == 0)
		{
			Logger.Debug("Nothing picked to delete.");
			return;
		}

		var useTrash = !permanent && _main.SupportsOsTrash;
		var paths = picked.Select(f => f.FullPath).ToList();
		var hasDirectories = picked.Any(f => f.IsDirectory);

		using var dialog = new DeleteConfirmDialogViewModel(
			picked,
			useTrash,
			isRemoteOrMock: !_main.SupportsOsTrash,
			sizeCalculator: hasDirectories
				? (progress, ct) => _fileProvider.CalculateSize(paths, progress, ct)
				: null);

		bool? confirmed;
		try
		{
			confirmed = await _dialogService.ShowDialogAsync(_main, dialog);
		}
		catch (Exception ex)
		{
			dialog.CancelSizing();
			Logger.Error($"Error showing delete confirmation dialog: {ex}");
			return;
		}

		dialog.CancelSizing();
		if (confirmed != true)
		{
			RequestFocus();
			return;
		}

		await DeleteItemsAsync(picked, useTrash);
	}

	/// <summary>Executes a confirmed delete / move-to-Trash batch and updates the pane.</summary>
	public async Task<bool> DeleteItemsAsync(IReadOnlyList<FileViewModel> items, bool useTrash)
	{
		var normalizedItems = NormalizeActionableItems(items);
		if (IsComputerRoot || normalizedItems.Any(f => f is DriveFileViewModel))
		{
			TransferStatus = $"Cannot delete items in {FileSystemPath.ComputerRootDisplayName}.";
			return false;
		}

		if (IsTransferring || normalizedItems.Count == 0 || string.IsNullOrWhiteSpace(CurrentPath))
		{
			return false;
		}

		var activeDirectory = CurrentPath;
		var survivingCandidate = FindSurvivingCursorCandidate(normalizedItems);
		var paths = normalizedItems
			.Select(f => f.FullPath)
			.ToList();
		if (paths.Count == 0)
		{
			return false;
		}

		var gerund = useTrash
			? (OperatingSystem.IsWindows() ? "Moving to Recycle Bin" : "Moving to Trash")
			: "Deleting";

		_transferCancellation?.Dispose();
		_transferCancellation = new CancellationTokenSource();
		var token = _transferCancellation.Token;

		var opKind = useTrash ? PaneOperationKind.Trash : PaneOperationKind.Delete;
		Percent = 0;
		TransferStatus = $"{gerund} {paths.Count} item(s)...";
		SetOperationTelemetry(opKind, 0, paths.Count, 0, 0, null, 0);
		IsTransferring = true;

		DeleteResult? result = null;
		IReadOnlyList<string> deletedRoots = Array.Empty<string>();
		OperationFailureDialogViewModel? pendingFailureDialog = null;
		Exception? transportFailure = null;
		var progressGate = new object();
		var deleteCompleted = false;

		try
		{
			var progress = new Progress<DeleteProgress>(p =>
			{
				void ApplyProgress()
				{
					lock (progressGate)
					{
						if (deleteCompleted || !IsTransferring || Volatile.Read(ref _disposed) != 0)
						{
							return;
						}

						var opPercent = p.ItemsTotal > 0 ? Math.Min(100.0, 100.0 * p.ItemsDone / p.ItemsTotal) : 0;
						Percent = opPercent;
						var itemName = FileSystemPath.GetFileName(p.CurrentPath);
						TransferStatus = p.ItemsTotal > 0
							? $"{gerund} {p.ItemsDone} of {p.ItemsTotal}: {itemName}"
							: $"{gerund}: {itemName}";
						SetOperationTelemetry(
							opKind,
							itemsDone: p.ItemsDone,
							itemsTotal: p.ItemsTotal > 0 ? p.ItemsTotal : paths.Count,
							bytesDone: 0,
							bytesTotal: 0,
							bytesPerSecond: null,
							percent: opPercent);
					}
				}

				if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
				{
					Dispatcher.UIThread.Post(ApplyProgress);
				}
				else
				{
					ApplyProgress();
				}
			});

			using (await _main.SuspendDirectoryWatchersForPathsAsync(paths))
			{
				result = await _fileProvider.DeleteFiles(
					new DeleteRequest { FullPaths = paths, UseTrash = useTrash },
					progress,
					token);
			}
			deletedRoots = result.DeletedRootPaths;
			lock (progressGate)
			{
				deleteCompleted = true;
				TransferStatus = DescribeDelete(result);
			}

			if (result.Failed)
			{
				var failureItems = result.Failures
					.Select(f => new OperationFailureItem(f.Path, f.Message))
					.ToList();
				var headline = result.DeletedRootPaths.Count > 0 || result.FilesDeleted > 0 || result.DirectoriesDeleted > 0
					? "Some items could not be deleted"
					: (result.UsedTrash ? "Could not move items to Trash" : "Could not delete items");
				var summary = BuildDeleteFailureSummary(result);
				pendingFailureDialog = new OperationFailureDialogViewModel(
					"Delete",
					headline,
					summary,
					failureItems);
			}
		}
		catch (OperationCanceledException)
		{
			lock (progressGate)
			{
				deleteCompleted = true;
				TransferStatus = "Cancelled delete.";
			}
		}
		catch (Exception ex)
		{
			Logger.Error($"Error deleting items: {ex}");
			lock (progressGate)
			{
				deleteCompleted = true;
				TransferStatus = $"Error: {FailureText.Describe(ex)}";
			}
			var errorClass = ex is ArgumentException ? ErrorClass.Filesystem : ErrorCatalog.Classify(ex);
			if (errorClass is ErrorClass.Filesystem or ErrorClass.DiskSpace)
			{
				pendingFailureDialog = new OperationFailureDialogViewModel(
					"Delete",
					useTrash ? "Could not move items to Trash" : "Could not delete items",
					null,
					[new OperationFailureItem(activeDirectory, FailureText.Describe(ex))]);
			}
			else
			{
				transportFailure = ex;
			}
		}
		finally
		{
			lock (progressGate)
			{
				deleteCompleted = true;
			}

			IsTransferring = false;
			Percent = 0;
			ResetOperationTelemetry();
			_transferCancellation?.Dispose();
			_transferCancellation = null;
		}

		var effectiveDeletedRoots = deletedRoots.Count > 0
			? deletedRoots
			: (result is { Cancelled: false, Failed: false } ? paths : Array.Empty<string>());

		if (IsInlineSearchMode)
		{
			if (effectiveDeletedRoots.Count > 0)
			{
				PruneSearchResultsInPlace(effectiveDeletedRoots, survivingCandidate);
			}
		}
		else if (TransferPaths.IsSamePath(CurrentPath, activeDirectory))
		{
			SetPendingFilterOnLoad(string.IsNullOrEmpty(Filter) ? null : Filter);
			await TryNavigateTo(
				activeDirectory,
				recordHistory: false,
				selectFullPath: survivingCandidate?.FullPath,
				selectName: survivingCandidate?.Name);
		}

		await _main.NotifyPathsDeletedAsync(this, activeDirectory, effectiveDeletedRoots);
		RefreshVolumeSpace(force: true);

		if (pendingFailureDialog is not null)
		{
			await _main.ShowOperationFailuresAsync(
				pendingFailureDialog.Title,
				pendingFailureDialog.Headline,
				pendingFailureDialog.Summary,
				pendingFailureDialog.Failures);
		}
		else if (transportFailure is not null)
		{
			await _main.ShowFailureAsync(
				"Delete failed",
				$"Could not complete delete. {FailureText.Describe(transportFailure)}",
				transportFailure.ToString(),
				ErrorCatalog.Classify(transportFailure),
				canRetry: false);
		}

		if (TransferPaths.IsSamePath(CurrentPath, activeDirectory))
		{
			RequestFocus();
		}

		return result is not null && !result.Cancelled && !result.Failed && transportFailure is null;
	}

	private FileViewModel? FindSurvivingCursorCandidate(IReadOnlyList<FileViewModel> deletedItems)
	{
		if (_files.Count == 0 || deletedItems.Count == 0)
		{
			return null;
		}

		var deletedPaths = deletedItems.Select(i => i.FullPath).ToList();

		var anchor = CursorItem is not null ? _files.IndexOf(CursorItem) : -1;
		if (anchor < 0)
		{
			anchor = _files.IndexOf(deletedItems[0]);
		}

		if (anchor < 0)
		{
			anchor = 0;
		}

		for (var i = anchor + 1; i < _files.Count; i++)
		{
			var candidate = _files[i];
			if (candidate is not ParentDirectoryFileViewModel
				and not SearchMatchLineFileViewModel
				and not SearchMoreMatchesRowViewModel
				&& !MatchesAnyDeletedRoot(candidate.FullPath, deletedPaths))
			{
				return candidate;
			}
		}

		for (var i = anchor - 1; i >= 0; i--)
		{
			var candidate = _files[i];
			if (candidate is not ParentDirectoryFileViewModel
				and not SearchMatchLineFileViewModel
				and not SearchMoreMatchesRowViewModel
				&& !MatchesAnyDeletedRoot(candidate.FullPath, deletedPaths))
			{
				return candidate;
			}
		}

		return null;
	}

	private static string DescribeDelete(DeleteResult result)
	{
		if (result.Cancelled)
		{
			var done = result.FilesDeleted + result.DirectoriesDeleted;
			return $"Cancelled delete after {done} item(s).";
		}

		var verb = result.UsedTrash
			? (OperatingSystem.IsWindows() ? "Moved to Recycle Bin" : "Moved to Trash")
			: "Deleted";

		if (result.Failed)
		{
			var firstName = FileSystemPath.GetFileName(result.Failures[0].Path);
			if (string.IsNullOrEmpty(firstName))
			{
				firstName = result.Failures[0].Path;
			}

			return $"{verb} {result.FilesDeleted} file(s) and {result.DirectoriesDeleted} folder(s); " +
				$"{result.Failures.Count} failed (e.g. {firstName}: {result.Failures[0].Message}).";
		}

		return $"{verb} {result.FilesDeleted} file(s) and {result.DirectoriesDeleted} folder(s): {result.BytesDeleted:N0} bytes.";
	}

	private static string BuildDeleteFailureSummary(DeleteResult result)
	{
		var deletedAny = result.FilesDeleted > 0 || result.DirectoriesDeleted > 0;
		if (!deletedAny)
		{
			return $"{result.Failures.Count} item(s) could not be {(result.UsedTrash ? "moved to Trash" : "deleted")}:";
		}

		var verb = result.UsedTrash
			? (OperatingSystem.IsWindows() ? "Moved to Recycle Bin" : "Moved to Trash")
			: "Deleted";
		return $"{verb} {result.FilesDeleted} file(s) and {result.DirectoriesDeleted} folder(s). " +
			$"{result.Failures.Count} item(s) could not be removed:";
	}

	/// <summary>
	/// F5 or F6: confirm where the picked items go, then hand the whole batch to the
	/// provider. One dialog, one batch, and the transfer reports its own progress.
	/// </summary>
	public async Task PromptTransfer(PaneViewModel target, TransferKind kind)
	{
		ArgumentNullException.ThrowIfNull(target);
		if (IsComputerRoot || target.IsComputerRoot)
		{
			TransferStatus = IsComputerRoot
				? $"Cannot copy or move items from {FileSystemPath.ComputerRootDisplayName}."
				: $"Cannot copy or move items into {FileSystemPath.ComputerRootDisplayName}.";
			Logger.Debug("Transfer refused because source or target pane is computer://.");
			return;
		}

		if (target.IsInlineSearchMode)
		{
			TransferStatus = "Cannot transfer or create files inside search results";
			Logger.Debug("Transfer refused because target pane is in inline search mode.");
			return;
		}

		// The ".." row is navigation, not an item: it can never be copied or moved.
		var picked = GetPickedNonParentItems();
		if (picked.Count == 0 || string.IsNullOrEmpty(target.CurrentPath))
		{
			Logger.Debug("Nothing picked to transfer.");
			return;
		}

		var sourcePaths = picked.Select(f => f.FullPath).ToList();
		var hasDuplicateBasenames = false;
		string? duplicateBasenameExample = null;
		string? relativeRootDirectory = null;

		if (IsInlineSearchMode)
		{
			var searchRoot = SearchContext.ActiveSpec?.RootPath ?? CurrentPath;
			var isWindowsSource = FileSystemPath.IsWindowsPath(searchRoot)
				|| sourcePaths.Any(FileSystemPath.IsWindowsPath);
			var basenameComparer = isWindowsSource ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
			var seenBasenames = new HashSet<string>(basenameComparer);
			foreach (var sourcePath in sourcePaths)
			{
				var basename = FileSystemPath.GetFileName(sourcePath);
				if (!string.IsNullOrEmpty(basename) && !seenBasenames.Add(basename))
				{
					hasDuplicateBasenames = true;
					duplicateBasenameExample = basename;
					break;
				}
			}

			if (!string.IsNullOrWhiteSpace(searchRoot) && !FileSystemPath.IsComputerRoot(searchRoot))
			{
				relativeRootDirectory = searchRoot;
			}
		}

		var options = new TransferOptions
		{
			SourcePaths = sourcePaths,
			DestinationDirectory = target.CurrentPath,
			Kind = kind,
			HasDuplicateBasenames = hasDuplicateBasenames,
			DuplicateBasenameExample = duplicateBasenameExample,
			RelativeRootDirectory = relativeRootDirectory,
		};

		var dialog = new TransferConfirmViewModel(options);
		bool? confirmed;
		try
		{
			confirmed = await _dialogService.ShowDialogAsync(_main, dialog);
		}
		catch (Exception ex)
		{
			Logger.Error($"Error showing dialog: {ex}");
			return;
		}

		if (!(confirmed ?? false))
		{
			return;
		}

		await Transfer(
			target,
			kind,
			dialog.TargetPath,
			dialog.Collision,
			options.SourcePaths,
			dialog.FollowSymlinks,
			dialog.EffectiveRelativeRootDirectory);
	}

	/// <summary>Runs one copy or move batch, leaving the outcome in <see cref="TransferStatus"/> and returning its result.</summary>
	public async Task<TransferResult?> Transfer(
		PaneViewModel target,
		TransferKind kind,
		string targetPath,
		TransferCollisionPolicy collision,
		IEnumerable<string> sourcePaths,
		bool followSymlinks = false,
		string? relativeRootDirectory = null)
	{
		if (IsComputerRoot || target.IsComputerRoot || FileSystemPath.IsComputerRoot(targetPath))
		{
			TransferStatus = IsComputerRoot
				? $"Cannot copy or move items from {FileSystemPath.ComputerRootDisplayName}."
				: $"Cannot copy or move items into {FileSystemPath.ComputerRootDisplayName}.";
			return null;
		}

		if (target.IsInlineSearchMode)
		{
			TransferStatus = "Cannot transfer or create files inside search results";
			return null;
		}

		if (IsTransferring)
		{
			return null;
		}

		var verb = kind == TransferKind.Move ? "Move" : "Copy";
		var past = kind == TransferKind.Move ? "Moved" : "Copied";
		var gerund = kind == TransferKind.Move ? "Moving" : "Copying";
		var sources = sourcePaths.ToList();
		var request = new TransferRequest
		{
			SourcePaths = sources,
			TargetDirectory = targetPath,
			Kind = kind,
			Collision = collision,
			FollowSymlinks = followSymlinks,
			RelativeRootDirectory = relativeRootDirectory,
		};

		_transferCancellation?.Dispose();
		_transferCancellation = new CancellationTokenSource();
		var token = _transferCancellation.Token;

		var opKind = kind == TransferKind.Move ? PaneOperationKind.Move : PaneOperationKind.Copy;
		var stopwatch = Stopwatch.StartNew();
		Percent = 0;
		TransferStatus = $"{gerund} {sources.Count} item(s) to {targetPath}...";
		SetOperationTelemetry(opKind, 0, sources.Count, 0, 0, null, 0);
		IsTransferring = true;

		var progressGate = new object();
		var transferCompleted = false;
		TransferResult? outcome = null;

		try
		{
			var progress = new Progress<TransferProgress>(p =>
			{
				void ApplyProgress()
				{
					// Progress<T> posts asynchronously to the ThreadPool or UI SynchronizationContext,
					// so a late report can arrive after TransferFiles finishes; gate completion with a lock.
					lock (progressGate)
					{
						if (transferCompleted || !IsTransferring || Volatile.Read(ref _disposed) != 0)
						{
							return;
						}

						var opPercent = p.BytesTotal > 0
							? Math.Clamp(100.0 * p.BytesDone / p.BytesTotal, 0.0, 100.0)
							: (p.FilesTotal > 0 ? Math.Clamp(100.0 * p.FilesDone / p.FilesTotal, 0.0, 100.0) : 0.0);
						Percent = opPercent;
						TransferStatus = p.FilesTotal > 0
							? $"{gerund} {p.FilesDone} of {p.FilesTotal}: {FileSystemPath.GetFileName(p.CurrentPath)}"
							: $"{gerund}: {FileSystemPath.GetFileName(p.CurrentPath)}";
						var elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
						double? bytesPerSecond = elapsedSeconds > 0.2 && p.BytesDone > 0
							? p.BytesDone / elapsedSeconds
							: null;
						SetOperationTelemetry(
							opKind,
							itemsDone: p.FilesDone,
							itemsTotal: p.FilesTotal > 0 ? p.FilesTotal : sources.Count,
							bytesDone: p.BytesDone,
							bytesTotal: p.BytesTotal,
							bytesPerSecond: bytesPerSecond,
							percent: opPercent);
					}
				}

				if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
				{
					Dispatcher.UIThread.Post(ApplyProgress);
				}
				else
				{
					ApplyProgress();
				}
			});

			TransferResult result;
			using (kind == TransferKind.Move
				? await _main.SuspendDirectoryWatchersForPathsAsync(sources)
				: null)
			{
				result = await _fileProvider.TransferFiles(request, progress, token);
			}
			outcome = result;
			lock (progressGate)
			{
				transferCompleted = true;
				TransferStatus = Describe(result, past, verb);
			}
			if (result.Failed && !_main.IsReconnecting)
			{
				var detail = string.Join(
					Environment.NewLine,
					result.Failures.Select(f => $"{f.Source} -> {f.Destination}: {f.Message}"));
				await _main.ShowFailureAsync(
					$"{verb} failed",
					TransferStatus,
					detail,
					ErrorClass.Filesystem,
					canRetry: false);
			}
		}
		catch (OperationCanceledException)
		{
			outcome = new TransferResult { Cancelled = true };
			lock (progressGate)
			{
				transferCompleted = true;
				TransferStatus = $"Cancelled the {verb.ToLowerInvariant()}.";
			}
		}
		catch (Exception ex)
		{
			Logger.Error($"Error transferring: {ex}");
			lock (progressGate)
			{
				transferCompleted = true;
				TransferStatus = $"Error: {ex.Message}";
			}
			if (!_main.IsReconnecting)
			{
				await _main.ShowFailureAsync(
					$"{verb} failed",
					$"Could not complete the {verb.ToLowerInvariant()}. {FailureText.Describe(ex)}",
					ex.ToString(),
					ErrorCatalog.Classify(ex),
					canRetry: false);
			}
		}
		finally
		{
			lock (progressGate)
			{
				transferCompleted = true;
			}

			IsTransferring = false;
			Percent = 0;
			ResetOperationTelemetry();
			_transferCancellation?.Dispose();
			_transferCancellation = null;

			// Refresh both panes: a move empties the source, and the destination gained items.
			if (kind == TransferKind.Move && outcome is not null && !outcome.Cancelled && !outcome.IsNoOp)
			{
				var failedOrSkipped = outcome.Failures
					.Select(f => f.Source)
					.Concat(outcome.SkippedPaths)
					.Where(p => !string.IsNullOrEmpty(p))
					.ToList();
				var movedSources = sources
					.Where(s => !failedOrSkipped.Any(f =>
						TransferPaths.IsSamePath(f, s) || TransferPaths.IsInside(f, s)))
					.ToList();
				if (movedSources.Count > 0)
				{
					if (IsInlineSearchMode)
					{
						PruneSearchResultsInPlace(movedSources);
					}

					PruneSearchSnapshotsAcrossTabs(movedSources);
					if (!ReferenceEquals(target, this))
					{
						target.PruneSearchSnapshotsAcrossTabs(movedSources);
					}
				}
			}

			if (!IsInlineSearchMode)
			{
				await TryNavigateTo(CurrentPath);
			}

			if (!ReferenceEquals(target, this) && !target.IsInlineSearchMode)
			{
				await target.TryNavigateTo(target.CurrentPath);
			}

			RefreshVolumeSpace(force: true);
			if (!ReferenceEquals(target, this))
			{
				target.RefreshVolumeSpace(force: true);
			}
		}

		return outcome;
	}

	private static string Describe(TransferResult result, string past, string verb)
	{
		if (result.Cancelled)
		{
			return $"Cancelled after {result.FilesTransferred} of {result.FilesTotal} file(s).";
		}

		// A batch that stopped on an item has to say which one: "the copy failed" after forty files
		// does not tell the user what to retry, and the count says how far it got.
		if (result.Failed)
		{
			var names = string.Join(", ", result.Failures.Select(f => FileSystemPath.GetFileName(f.Source)));
			return $"Stopped the {verb.ToLowerInvariant()} on {names}: {result.Failures[0].Message} "
				+ $"({result.FilesTransferred} of {result.FilesTotal} file(s) done).";
		}

		var text = $"{past} {result.FilesTransferred} file(s) and {result.DirectoriesTransferred} folder(s): {result.BytesTransferred:N0} bytes.";
		if (result.Skipped > 0)
		{
			text += $" Skipped {result.Skipped} existing item(s): {string.Join(", ", result.SkippedPaths.Select(FileSystemPath.GetFileName))}.";
		}

		return text;
	}

	private bool IsTextInputFocused() => _main.IsTextInputFocused?.Invoke() == true;

	private void RebuildCutPathsCache()
	{
		var payload = _main.ClipboardService.CurrentInAppPayload;
		if (payload is null
			|| payload.Kind != TransferKind.Move
			|| payload.Paths.Count == 0
			|| !string.Equals(payload.SourceServerKey, _main.ServerKey, StringComparison.Ordinal))
		{
			_cutPathsCache = null;
			return;
		}

		var cache = new HashSet<string>(TransferPaths.Comparer);
		foreach (var path in payload.Paths)
		{
			var normalized = TransferPaths.Normalize(path);
			if (normalized.Length > 0)
			{
				cache.Add(normalized);
			}
		}

		_cutPathsCache = cache.Count > 0 ? cache : null;
	}

	public bool IsPathCut(string? fullPath)
	{
		var cache = _cutPathsCache;
		if (cache is null || string.IsNullOrWhiteSpace(fullPath))
		{
			return false;
		}

		return cache.Contains(TransferPaths.Normalize(fullPath));
	}

	private IReadOnlyList<FileViewModel> GetPickedNonParentItems()
	{
		var picked = (PickedItems?.GetItems() ?? []).ToList();
		if (picked.Count == 0 && CursorItem is not null)
		{
			picked.Add(CursorItem);
		}

		return NormalizeActionableItems(picked);
	}

	private static IReadOnlyList<FileViewModel> NormalizeActionableItems(IEnumerable<FileViewModel> rawItems)
	{
		var result = new List<FileViewModel>();
		var seen = new HashSet<FileViewModel>(ReferenceEqualityComparer.Instance);
		foreach (var item in rawItems)
		{
			if (item is ParentDirectoryFileViewModel)
			{
				continue;
			}

			var resolved = item is SearchMatchLineFileViewModel matchLine
				? matchLine.ParentResult
				: item is SearchMoreMatchesRowViewModel moreMatches
					? moreMatches.ParentResult
					: item;
			if (seen.Add(resolved))
			{
				result.Add(resolved);
			}
		}

		return result;
	}

	public async Task CopyPickedToClipboardAsync(TransferKind kind)
	{
		if (IsComputerRoot)
		{
			TransferStatus = $"Cannot copy or cut items from {FileSystemPath.ComputerRootDisplayName}.";
			return;
		}

		var items = GetPickedNonParentItems();
		if (items.Count == 0)
		{
			return;
		}

		var paths = items.Select(i => i.FullPath).ToList();
		await _main.ClipboardService.SetFilesAsync(
			paths,
			kind,
			_main.ServerKey,
			writeToOsClipboard: _main.CanOpenFilesLocally);

		var verb = kind == TransferKind.Move ? "Cut" : "Copied";
		TransferStatus = _main.CanOpenFilesLocally
			? $"{verb} {paths.Count} item(s) to clipboard."
			: $"{verb} {paths.Count} item(s) (in-app clipboard).";
	}

	public async Task CopyPickedPathsAsync()
	{
		var items = GetPickedNonParentItems();
		if (items.Count == 0)
		{
			return;
		}

		var text = string.Join(Environment.NewLine, items.Select(i => i.FullPath));
		var copied = await _main.ClipboardService.SetTextAsync(text);
		if (!copied)
		{
			TransferStatus = "Error: Could not copy path to clipboard.";
			return;
		}

		TransferStatus = items.Count == 1
			? $"Copied path: {items[0].FullPath}"
			: $"Copied {items.Count} path(s).";
	}

	public async Task PasteFromClipboardAsync(bool forceMove = false, string? targetDirectoryOverride = null)
	{
		if (string.IsNullOrWhiteSpace(targetDirectoryOverride) && IsInlineSearchMode)
		{
			TransferStatus = "Cannot transfer or create files inside search results";
			return;
		}

		var destination = string.IsNullOrWhiteSpace(targetDirectoryOverride) ? CurrentPath : targetDirectoryOverride;
		if (IsComputerRoot || FileSystemPath.IsComputerRoot(destination))
		{
			TransferStatus = $"Cannot paste items into {FileSystemPath.ComputerRootDisplayName}.";
			return;
		}

		if (IsTransferring || string.IsNullOrWhiteSpace(destination))
		{
			return;
		}

		var payload = await _main.ClipboardService.GetFilesAsync(_main.ServerKey, _main.CanOpenFilesLocally);
		if (IsTransferring || payload is null || payload.Paths.Count == 0)
		{
			return;
		}

		if (!string.Equals(payload.SourceServerKey, _main.ServerKey, StringComparison.Ordinal))
		{
			await _main.ShowFailureAsync(
				"Cannot paste across servers",
				$"Clipboard contains items from '{payload.SourceServerKey}', which cannot be pasted directly into '{_main.ServerKey}'.",
				errorClass: ErrorClass.Unknown,
				canRetry: false);
			RequestFocus();
			return;
		}

		var effectiveKind = forceMove ? TransferKind.Move : payload.Kind;
		var allInDestination = payload.Paths.All(p =>
			FileSystemPath.GetParentDirectory(p) is { } parent && TransferPaths.IsSamePath(parent, destination));

		if (allInDestination)
		{
			if (effectiveKind == TransferKind.Move)
			{
				await _main.ClipboardService.ClearFilesAsync();
				TransferStatus = "Items are already in this folder.";
				return;
			}

			await ExecuteClipboardTransferAsync(
				effectiveKind,
				payload.Paths,
				TransferCollisionPolicy.Rename,
				clearClipboardOnMove: false,
				targetPathOverride: destination);
			return;
		}

		var comparer = FileSystemPath.IsWindowsPath(destination)
			? StringComparer.OrdinalIgnoreCase
			: StringComparer.Ordinal;
		HashSet<string> existingNames;
		if (TransferPaths.IsSamePath(destination, CurrentPath))
		{
			existingNames = new HashSet<string>(
				_allEntries.Where(f => f is not ParentDirectoryFileViewModel).Select(f => f.Name),
				comparer);
		}
		else
		{
			existingNames = new HashSet<string>(comparer);
			try
			{
				var destEntries = await _fileProvider.GetFiles(destination);
				foreach (var entry in destEntries)
				{
					if (!string.IsNullOrWhiteSpace(entry.Name))
					{
						existingNames.Add(entry.Name);
					}
				}
			}
			catch
			{
			}
		}

		var hasCollision = payload.Paths.Any(p => existingNames.Contains(FileSystemPath.GetFileName(p)));

		if (hasCollision)
		{
			var options = new TransferOptions
			{
				SourcePaths = payload.Paths.ToList(),
				DestinationDirectory = destination,
				Kind = effectiveKind,
			};
			var dialog = new TransferConfirmViewModel(options);
			bool? confirmed;
			try
			{
				confirmed = await _dialogService.ShowDialogAsync(_main, dialog);
			}
			catch (Exception ex)
			{
				Logger.Error($"Error showing paste confirmation dialog: {ex}");
				RequestFocus();
				return;
			}

			if (confirmed != true)
			{
				RequestFocus();
				return;
			}

			if (IsTransferring)
			{
				RequestFocus();
				return;
			}

			await ExecuteClipboardTransferAsync(
				effectiveKind,
				options.SourcePaths.ToList(),
				dialog.Collision,
				clearClipboardOnMove: effectiveKind == TransferKind.Move,
				targetPathOverride: dialog.TargetPath,
				followSymlinks: dialog.FollowSymlinks);
			RequestFocus();
			return;
		}

		await ExecuteClipboardTransferAsync(
			effectiveKind,
			payload.Paths,
			TransferCollisionPolicy.Skip,
			clearClipboardOnMove: effectiveKind == TransferKind.Move,
			targetPathOverride: destination);
	}

	private async Task ExecuteClipboardTransferAsync(
		TransferKind kind,
		IReadOnlyList<string> sourcePaths,
		TransferCollisionPolicy collision,
		bool clearClipboardOnMove,
		string? targetPathOverride = null,
		bool followSymlinks = false)
	{
		var destination = string.IsNullOrWhiteSpace(targetPathOverride) ? CurrentPath : targetPathOverride;
		var result = await Transfer(this, kind, destination, collision, sourcePaths, followSymlinks);

		if (clearClipboardOnMove
			&& result is not null
			&& !result.Cancelled
			&& !result.Failed
			&& !result.IsNoOp)
		{
			await _main.ClipboardService.ClearFilesAsync();
		}

		var opposite = _main.GetOppositePane(this);
		if (!opposite.IsInlineSearchMode && !string.IsNullOrWhiteSpace(opposite.CurrentPath))
		{
			var affectsOpposite = TransferPaths.IsSamePath(opposite.CurrentPath, destination)
				|| (kind == TransferKind.Move && sourcePaths.Any(p =>
					FileSystemPath.GetParentDirectory(p) is { } parent && TransferPaths.IsSamePath(parent, opposite.CurrentPath)));
			if (affectsOpposite)
			{
				await opposite.RefreshWithoutFocusAsync();
			}
		}
	}

	/// <summary>
	/// F4 Edit: opens the active non-directory local file in the configured external editor
	/// (or $VISUAL / $EDITOR / OS default handler).
	/// </summary>
	public async Task EditActiveFileAsync()
	{
		if (IsComputerRoot)
		{
			TransferStatus = $"Cannot edit items in {FileSystemPath.ComputerRootDisplayName}.";
			return;
		}

		if (!_main.CanOpenFilesLocally)
		{
			await _main.ShowFailureAsync(
				"Cannot edit file",
				"Editing files in an external editor is only supported when browsing local files.",
				errorClass: ErrorClass.Unknown,
				canRetry: false);
			RequestFocus();
			return;
		}

		var rawPicked = PickedItems?.GetItems().ToList() ?? [];
		if (rawPicked.Count == 0 && CursorItem is not null)
		{
			rawPicked.Add(CursorItem);
		}
		var picked = new List<FileViewModel>(rawPicked.Count);
		var seenEditPaths = new HashSet<string>(
			FileSystemPath.IsWindowsPath(CurrentPath) || rawPicked.Any(p => FileSystemPath.IsWindowsPath(p.FullPath))
				? StringComparer.OrdinalIgnoreCase
				: StringComparer.Ordinal);
		var hasParentItem = false;
		foreach (var rawItem in rawPicked)
		{
			var resolved = ResolveSearchMatchLineItem(rawItem);
			if (resolved is ParentDirectoryFileViewModel)
			{
				if (!hasParentItem)
				{
					hasParentItem = true;
					picked.Add(resolved);
				}

				continue;
			}

			if (seenEditPaths.Add(resolved.FullPath))
			{
				picked.Add(resolved);
			}
		}

		if (picked.Count == 0)
		{
			await _main.ShowFailureAsync(
				"No file selected",
				"No file is selected to edit.",
				errorClass: ErrorClass.Unknown,
				canRetry: false);
			RequestFocus();
			return;
		}

		if (picked.Count > 1)
		{
			await _main.ShowFailureAsync(
				"Select a single file to edit",
				$"F4 Edit operates on a single file ({picked.Count} items selected).",
				errorClass: ErrorClass.Unknown,
				canRetry: false);
			RequestFocus();
			return;
		}

		var target = picked[0];
		if (target is ParentDirectoryFileViewModel || target.IsDirectory)
		{
			await _main.ShowFailureAsync(
				"Select a file to edit",
				"F4 Edit operates on a single file (directories cannot be opened in an editor).",
				errorClass: ErrorClass.Unknown,
				canRetry: false);
			RequestFocus();
			return;
		}

		try
		{
			await _main.ExternalEditorLauncher.EditAsync(
				target.FullPath,
				_main.ConfiguredExternalEditor,
				_main.ConfiguredExternalEditorUseTerminal);
		}
		catch (Exception ex)
		{
			Logger.Error($"Could not edit \"{target.FullPath}\": {ex}");
			await _main.ShowFailureAsync(
				"Could not edit file",
				$"Could not open '{target.Name}' in external editor. {FailureText.Describe(ex)}",
				ex.ToString(),
				ErrorCatalog.Classify(ex),
				canRetry: false);
			RequestFocus();
		}
	}

	/// <summary>
	/// Shift+F4: prompts for a new filename, creates an empty file if it does not already exist
	/// (without truncating an existing file), refreshes the pane, and opens it in the external editor.
	/// </summary>
	public async Task PromptNewFileAndEditAsync()
	{
		if (IsInlineSearchMode)
		{
			TransferStatus = "Cannot transfer or create files inside search results";
			return;
		}

		if (IsComputerRoot)
		{
			TransferStatus = $"Cannot create files in {FileSystemPath.ComputerRootDisplayName}.";
			return;
		}

		if (!_main.CanOpenFilesLocally)
		{
			await _main.ShowFailureAsync(
				"Cannot create file",
				"Creating and editing files in an external editor is only supported when browsing local files.",
				errorClass: ErrorClass.Unknown,
				canRetry: false);
			RequestFocus();
			return;
		}

		if (IsTransferring || string.IsNullOrWhiteSpace(CurrentPath))
		{
			return;
		}

		var activeDirectory = CurrentPath;
		var isWindows = FileSystemPath.IsWindowsPath(activeDirectory);
		var dialog = new TextInputDialogViewModel(
			"New file",
			"File name:",
			"untitled.txt",
			confirmLabel: "Edit",
			validate: name => FileNameRules.ValidateEntryName(name, isWindows));

		bool? confirmed;
		try
		{
			confirmed = await _dialogService.ShowDialogAsync(_main, dialog);
		}
		catch (Exception ex)
		{
			Logger.Error($"Error showing new file dialog: {ex}");
			RequestFocus();
			return;
		}

		if (confirmed != true)
		{
			RequestFocus();
			return;
		}

		var name = dialog.Text;
		var validationError = FileNameRules.ValidateEntryName(name, isWindows);
		if (validationError is not null)
		{
			await _main.ShowFailureAsync(
				"Invalid file name",
				validationError,
				errorClass: ErrorClass.Filesystem,
				canRetry: false);
			RequestFocus();
			return;
		}

		var targetPath = TransferPaths.Combine(activeDirectory, name);
		if (System.IO.Directory.Exists(targetPath))
		{
			await _main.ShowFailureAsync(
				"Cannot create file",
				$"A folder named '{name}' already exists in '{activeDirectory}'.",
				errorClass: ErrorClass.Filesystem,
				canRetry: false);
			RequestFocus();
			return;
		}

		var createdFile = false;
		try
		{
			if (!File.Exists(targetPath))
			{
				using (File.Open(targetPath, FileMode.CreateNew))
				{
					createdFile = true;
				}
			}
		}
		catch (IOException) when (File.Exists(targetPath))
		{
			createdFile = false;
		}
		catch (Exception ex)
		{
			Logger.Error($"Could not create \"{targetPath}\": {ex}");
			await _main.ShowFailureAsync(
				"Could not create file",
				$"Could not create '{name}'. {FailureText.Describe(ex)}",
				ex.ToString(),
				ErrorCatalog.Classify(ex),
				canRetry: false);
			RequestFocus();
			return;
		}

		if (TransferPaths.IsSamePath(CurrentPath, activeDirectory))
		{
			await TryNavigateTo(activeDirectory, recordHistory: false, selectFullPath: targetPath, selectName: name);
			RequestFocus();
		}
		await _main.RefreshOppositePaneIfSameDirectoryAsync(this, activeDirectory);

		try
		{
			await _main.ExternalEditorLauncher.EditAsync(
				targetPath,
				_main.ConfiguredExternalEditor,
				_main.ConfiguredExternalEditorUseTerminal);
		}
		catch (Exception ex)
		{
			Logger.Error($"Could not edit \"{targetPath}\": {ex}");
			var message = createdFile
				? $"Created '{name}', but could not open it in external editor. {FailureText.Describe(ex)}"
				: $"Could not open '{name}' in external editor. {FailureText.Describe(ex)}";
			await _main.ShowFailureAsync(
				"Could not edit file",
				message,
				ex.ToString(),
				ErrorCatalog.Classify(ex),
				canRetry: false);
			RequestFocus();
		}
	}

	public async Task CopyCurrentPathAsync()
	{
		if (string.IsNullOrWhiteSpace(CurrentPath))
		{
			return;
		}

		var copied = await _main.ClipboardService.SetTextAsync(CurrentPath);
		TransferStatus = copied
			? $"Copied path: {CurrentPath}"
			: "Error: Could not copy path to clipboard.";
	}

	public async Task PasteAndGoAsync()
	{
		var text = await _main.ClipboardService.GetTextAsync();
		if (string.IsNullOrWhiteSpace(text))
		{
			return;
		}

		BeginEditPath();
		EditablePathText = text.Trim();
		await SubmitEditablePathAsync();
	}

	public async Task OpenWithActiveFileAsync()
	{
		if (IsComputerRoot)
		{
			TransferStatus = $"Cannot open items in {FileSystemPath.ComputerRootDisplayName} with an application.";
			return;
		}

		var actionable = GetPickedNonParentItems();
		if (actionable.Count != 1 || actionable[0].IsDirectory)
		{
			return;
		}

		var item = actionable[0];
		var isLocal = _main.CanOpenFilesLocally && _main.PlatformIntegration.IsLocalPathSupported(_fileProvider);
		try
		{
			var result = await _main.PlatformIntegration.OpenWithAsync(
				item.FullPath,
				isLocal,
				async apps =>
				{
					var dialog = new OpenWithDialogViewModel(item.FullPath, apps);
					var confirmed = await _dialogService.ShowDialogAsync(_main, dialog);
					return confirmed == true ? dialog.ChosenApplication : null;
				});

			if (result.Outcome == PlatformActionOutcome.Failed)
			{
				await _main.ShowFailureAsync(
					"Open With",
					result.Message ?? $"Could not open '{item.Name}'.",
					errorClass: ErrorClass.Unknown,
					canRetry: false);
			}
		}
		catch (Exception ex)
		{
			Logger.Error($"Error running Open With for '{item.FullPath}': {ex}");
		}

		RequestFocus();
	}

	public async Task ShowPropertiesAsync()
	{
		var items = GetPickedNonParentItems();
		if (items.Count == 0 && CursorItem is { } cursor && cursor is not ParentDirectoryFileViewModel)
		{
			items = [ResolveSearchMatchLineItem(cursor)];
		}

		if (items.Count == 0)
		{
			return;
		}

		var isLocal = _main.CanOpenFilesLocally && _main.PlatformIntegration.IsLocalPathSupported(_fileProvider);
		try
		{
			var result = await _main.PlatformIntegration.ShowPropertiesAsync(
				items,
				isLocal,
				async () =>
				{
					var dialog = new PropertiesDialogViewModel(items, CurrentPath);
					await _dialogService.ShowDialogAsync(_main, dialog);
				});

			if (result.Outcome == PlatformActionOutcome.Failed)
			{
				await _main.ShowFailureAsync(
					"Properties",
					result.Message ?? "Could not display properties.",
					errorClass: ErrorClass.Unknown,
					canRetry: false);
			}
		}
		catch (Exception ex)
		{
			Logger.Error($"Error showing properties: {ex}");
		}

		RequestFocus();
	}

	public async Task OpenTerminalHereAsync(string? directoryOverride = null)
	{
		var targetDirectory = !string.IsNullOrWhiteSpace(directoryOverride)
			? directoryOverride
			: CurrentPath;
		if (FileSystemPath.IsComputerRoot(targetDirectory)
			|| (string.IsNullOrWhiteSpace(directoryOverride) && IsComputerRoot))
		{
			TransferStatus = $"Cannot open a terminal in {FileSystemPath.ComputerRootDisplayName}.";
			return;
		}

		if (string.IsNullOrWhiteSpace(targetDirectory))
		{
			return;
		}

		var isLocal = _main.CanOpenFilesLocally && _main.PlatformIntegration.IsLocalPathSupported(_fileProvider);
		try
		{
			var result = await _main.PlatformIntegration.OpenTerminalHereAsync(targetDirectory, isLocal);
			if (result.Outcome == PlatformActionOutcome.Failed)
			{
				await _main.ShowFailureAsync(
					"Open Terminal Here",
					result.Message ?? $"Could not open terminal in '{targetDirectory}'.",
					errorClass: ErrorClass.Unknown,
					canRetry: false);
			}
		}
		catch (Exception ex)
		{
			Logger.Error($"Error opening terminal in '{targetDirectory}': {ex}");
		}

		RequestFocus();
	}

	public async Task<bool> HasClipboardFilesAsync()
	{
		var payload = await _main.ClipboardService.GetFilesAsync(_main.ServerKey, _main.CanOpenFilesLocally);
		return payload is { Paths.Count: > 0 } &&
			string.Equals(payload.SourceServerKey, _main.ServerKey, StringComparison.Ordinal);
	}

	public IReadOnlyList<MenuItemSpec> BuildItemContextMenuSpecs(bool hasClipboardItems)
	{
		var actionable = GetPickedNonParentItems();
		var hasAny = actionable.Count > 0;
		var singleItem = actionable.Count == 1 ? actionable[0] : null;
		var singleFile = singleItem is not null && !singleItem.IsDirectory ? singleItem : null;
		var singleFolder = singleItem is not null && singleItem.IsDirectory ? singleItem : null;
		var isLocal = _main.CanOpenFilesLocally;
		var isComputerRoot = IsComputerRoot;
		var isInlineSearch = IsInlineSearchMode;
		var terminalTarget = singleFolder?.FullPath ?? CurrentPath;

		var items = new List<MenuItemSpec>
		{
			new MenuItemSpec
			{
				Header = "Open",
				IconGlyph = UiIcons.FolderOpen,
				InputGestureText = "Enter",
				IsEnabled = HasActivatableItem,
				Command = new ActionCommand<object>(_ => HandleEnter()),
			},
		};

		if (isInlineSearch && singleItem is not null)
		{
			items.Add(new MenuItemSpec
			{
				Header = "Reveal in Folder",
				IconGlyph = UiIcons.FolderOpen,
				InputGestureText = CommandGestures.RevealInFolder,
				IsEnabled = true,
				Command = new ActionCommand<object>(_ => _ = RevealInFolder(singleItem)),
			});
			items.Add(new MenuItemSpec
			{
				Header = "Reveal in Opposite Pane",
				IconGlyph = UiIcons.ArrowUpRightFromSquare,
				InputGestureText = CommandGestures.RevealInOppositePane,
				IsEnabled = true,
				Command = new ActionCommand<object>(_ => _ = RevealInOppositePane(singleItem)),
			});
			items.Add(MenuItemSpec.Separator());
		}

		items.AddRange(
		[
			new MenuItemSpec
			{
				Header = "Open With...",
				IsEnabled = !isComputerRoot && isLocal && singleFile is not null,
				Command = new ActionCommand<object>(_ => _ = OpenWithActiveFileAsync()),
			},
			new MenuItemSpec
			{
				Header = "Edit",
				IconGlyph = UiIcons.Pen,
				InputGestureText = "F4",
				IsEnabled = !isComputerRoot && isLocal && singleFile is not null,
				Command = new ActionCommand<object>(_ => _ = EditActiveFileAsync()),
			},
			new MenuItemSpec
			{
				Header = "Preview",
				IconGlyph = UiIcons.Eye,
				InputGestureText = "F3",
				IsEnabled = singleFile is not null,
				Command = new ActionCommand<object>(_ => _main.Preview.ShowFloatingPreview()),
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Cut",
				IconGlyph = UiIcons.Scissors,
				InputGestureText = CommandGestures.ClipboardCut,
				IsEnabled = !isComputerRoot && hasAny,
				Command = new ActionCommand<object>(_ => _ = CopyPickedToClipboardAsync(TransferKind.Move)),
			},
			new MenuItemSpec
			{
				Header = "Copy",
				IconGlyph = UiIcons.Copy,
				InputGestureText = CommandGestures.ClipboardCopy,
				IsEnabled = !isComputerRoot && hasAny,
				Command = new ActionCommand<object>(_ => _ = CopyPickedToClipboardAsync(TransferKind.Copy)),
			},
			new MenuItemSpec
			{
				Header = "Paste",
				IconGlyph = UiIcons.Paste,
				InputGestureText = CommandGestures.ClipboardPaste,
				IsEnabled = !isComputerRoot && singleFolder is not null && hasClipboardItems && !IsTransferring,
				Command = new ActionCommand<object>(_ =>
				{
					if (singleFolder is not null)
					{
						_ = PasteFromClipboardAsync(forceMove: false, targetDirectoryOverride: singleFolder.FullPath);
					}
				}),
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Rename...",
				IconGlyph = UiIcons.PenToSquare,
				InputGestureText = CommandGestures.Rename,
				IsEnabled = !isComputerRoot && singleItem is not null && singleItem is not DriveFileViewModel,
				Command = new ActionCommand<object>(_ => _ = PromptRename()),
			},
			new MenuItemSpec
			{
				Header = "Delete",
				IconGlyph = UiIcons.TrashCan,
				IsDestructive = true,
				InputGestureText = CommandGestures.Delete,
				IsEnabled = !isComputerRoot && hasAny,
				Command = new ActionCommand<object>(_ => _ = PromptDelete(permanent: false)),
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Copy Path",
				InputGestureText = CommandGestures.CopyPaths,
				IsEnabled = hasAny,
				Command = new ActionCommand<object>(_ => _ = CopyPickedPathsAsync()),
			},
			new MenuItemSpec
			{
				Header = "Properties",
				IconGlyph = UiIcons.CircleInfo,
				IsEnabled = hasAny,
				Command = new ActionCommand<object>(_ => _ = ShowPropertiesAsync()),
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Open Terminal Here",
				IconGlyph = UiIcons.Terminal,
				IsEnabled = !isComputerRoot && isLocal && !string.IsNullOrWhiteSpace(terminalTarget) && !FileSystemPath.IsComputerRoot(terminalTarget),
				Command = new ActionCommand<object>(_ => _ = OpenTerminalHereAsync(terminalTarget)),
			},
		]);

		return items;
	}

	public IReadOnlyList<MenuItemSpec> BuildEmptySpaceContextMenuSpecs(
		bool hasClipboardItems,
		bool isCompactMenuBarSupported,
		bool showMenuBar)
	{
		var hasPath = !string.IsNullOrWhiteSpace(CurrentPath);
		var isLocal = _main.CanOpenFilesLocally;
		var isComputerRoot = IsComputerRoot;
		var isInlineSearch = IsInlineSearchMode;

		var viewOptions = new List<MenuItemSpec>
		{
			new()
			{
				Header = "Details",
				InputGestureText = CommandGestures.ViewDetails,
				IsCheckable = true,
				IsChecked = ViewMode == PaneViewMode.Details,
				Command = new ActionCommand<object>(_ => SetViewMode(PaneViewMode.Details)),
			},
			new()
			{
				Header = "Thumbnails",
				InputGestureText = CommandGestures.ViewThumbnails,
				IsCheckable = true,
				IsChecked = ViewMode == PaneViewMode.Thumbnails,
				IsEnabled = !isInlineSearch,
				Command = new ActionCommand<object>(_ => SetViewMode(PaneViewMode.Thumbnails)),
			},
			new()
			{
				Header = "Thumbnails (Overlay)",
				InputGestureText = CommandGestures.ViewThumbnailsOverlay,
				IsCheckable = true,
				IsChecked = ViewMode == PaneViewMode.ThumbnailsOverlay,
				IsEnabled = !isInlineSearch,
				Command = new ActionCommand<object>(_ => SetViewMode(PaneViewMode.ThumbnailsOverlay)),
			},
		};

		if (isCompactMenuBarSupported)
		{
			viewOptions.Add(MenuItemSpec.Separator());
			viewOptions.Add(new MenuItemSpec
			{
				Header = "Show Menu Bar",
				InputGestureText = CommandGestures.ToggleMenuBar,
				IsCheckable = true,
				IsChecked = showMenuBar,
				Command = new ActionCommand<object>(_ => _main.ToggleMenuBar()),
			});
		}

		return
		[
			new MenuItemSpec
			{
				Header = "New Folder...",
				IconGlyph = UiIcons.FolderPlus,
				InputGestureText = "F7",
				IsEnabled = hasPath && !isComputerRoot && !isInlineSearch && !IsTransferring,
				Command = new ActionCommand<object>(_ => _ = PromptNewFolder()),
			},
			new MenuItemSpec
			{
				Header = "New File...",
				IconGlyph = UiIcons.FileCirclePlus,
				InputGestureText = "Shift+F4",
				IsEnabled = isLocal && hasPath && !isComputerRoot && !isInlineSearch && !IsTransferring,
				Command = new ActionCommand<object>(_ => _ = PromptNewFileAndEditAsync()),
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Paste",
				IconGlyph = UiIcons.Paste,
				InputGestureText = CommandGestures.ClipboardPaste,
				IsEnabled = hasPath && !isComputerRoot && !isInlineSearch && hasClipboardItems && !IsTransferring,
				Command = new ActionCommand<object>(_ => _ = PasteFromClipboardAsync(forceMove: false)),
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Refresh",
				IconGlyph = UiIcons.RotateRight,
				InputGestureText = CommandGestures.Refresh,
				IsEnabled = hasPath,
				Command = new ActionCommand<object>(_ => Refresh()),
			},
			new MenuItemSpec
			{
				Header = "Sort By",
				IconGlyph = UiIcons.ArrowDownWideShort,
				Children = BuildSortByMenuSpecs(),
			},
			new MenuItemSpec
			{
				Header = "View Options",
				Children = viewOptions,
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Open Terminal Here",
				IconGlyph = UiIcons.Terminal,
				IsEnabled = isLocal && hasPath && !isComputerRoot && !FileSystemPath.IsComputerRoot(CurrentPath),
				Command = new ActionCommand<object>(_ => _ = OpenTerminalHereAsync(CurrentPath)),
			},
		];
	}

	public IReadOnlyList<MenuItemSpec> BuildSortByMenuSpecs()
	{
		if (IsInlineSearchMode)
		{
			var items = new List<MenuItemSpec>
			{
				new()
				{
					Header = "Name",
					IsCheckable = true,
					IsChecked = ActiveSort.ColumnId == FileColumnIds.Name,
					Command = SortByNameCommand,
				},
				new()
				{
					Header = "Location",
					IsCheckable = true,
					IsChecked = ActiveSort.ColumnId == FileColumnIds.Location,
					Command = SortByLocationCommand,
				},
			};

			if (ReferenceEquals(_columns, FileColumns.ContentSearchColumns))
			{
				items.Add(new MenuItemSpec
				{
					Header = "Hits",
					IsCheckable = true,
					IsChecked = ActiveSort.ColumnId == FileColumnIds.Hits,
					Command = SortByHitsCommand,
				});
			}

			items.Add(new MenuItemSpec
			{
				Header = "Size",
				IsCheckable = true,
				IsChecked = ActiveSort.ColumnId == FileColumnIds.Size,
				Command = SortBySizeCommand,
			});
			items.Add(new MenuItemSpec
			{
				Header = "Modified",
				IsCheckable = true,
				IsChecked = ActiveSort.ColumnId == FileColumnIds.Modified,
				Command = SortByModifiedCommand,
			});
			items.Add(MenuItemSpec.Separator());
			items.Add(new MenuItemSpec
			{
				Header = "Ascending",
				IsCheckable = true,
				IsChecked = ActiveSort.Direction == SortDirection.Ascending,
				IsEnabled = ActiveSort.IsSorted,
				Command = new ActionCommand<object>(_ =>
				{
					if (ActiveSort.IsSorted)
					{
						SetSort(new TabSortSpec(ActiveSort.ColumnId, SortDirection.Ascending));
					}
				}),
			});
			items.Add(new MenuItemSpec
			{
				Header = "Descending",
				IsCheckable = true,
				IsChecked = ActiveSort.Direction == SortDirection.Descending,
				IsEnabled = ActiveSort.IsSorted,
				Command = new ActionCommand<object>(_ =>
				{
					if (ActiveSort.IsSorted)
					{
						SetSort(new TabSortSpec(ActiveSort.ColumnId, SortDirection.Descending));
					}
				}),
			});
			return items;
		}

		if (IsComputerRoot)
		{
			return
			[
				new MenuItemSpec
				{
					Header = "Name",
					IsCheckable = true,
					IsChecked = ActiveSort.ColumnId == FileColumnIds.Name,
					Command = SortByNameCommand,
				},
				new MenuItemSpec
				{
					Header = "Type",
					IsCheckable = true,
					IsChecked = ActiveSort.ColumnId == FileColumnIds.Type,
					Command = SortByTypeCommand,
				},
				new MenuItemSpec
				{
					Header = "File system",
					IsCheckable = true,
					IsChecked = ActiveSort.ColumnId == FileColumnIds.FileSystem,
					Command = SortByFileSystemCommand,
				},
				new MenuItemSpec
				{
					Header = "Free space",
					IsCheckable = true,
					IsChecked = ActiveSort.ColumnId == FileColumnIds.FreeSpace,
					Command = SortByFreeSpaceCommand,
				},
				new MenuItemSpec
				{
					Header = "Total size",
					IsCheckable = true,
					IsChecked = ActiveSort.ColumnId == FileColumnIds.TotalSize,
					Command = SortByTotalSizeCommand,
				},
				MenuItemSpec.Separator(),
				new MenuItemSpec
				{
					Header = "Ascending",
					IsCheckable = true,
					IsChecked = ActiveSort.Direction == SortDirection.Ascending,
					IsEnabled = ActiveSort.IsSorted,
					Command = new ActionCommand<object>(_ =>
					{
						if (ActiveSort.IsSorted)
						{
							SetSort(new TabSortSpec(ActiveSort.ColumnId, SortDirection.Ascending));
						}
					}),
				},
				new MenuItemSpec
				{
					Header = "Descending",
					IsCheckable = true,
					IsChecked = ActiveSort.Direction == SortDirection.Descending,
					IsEnabled = ActiveSort.IsSorted,
					Command = new ActionCommand<object>(_ =>
					{
						if (ActiveSort.IsSorted)
						{
							SetSort(new TabSortSpec(ActiveSort.ColumnId, SortDirection.Descending));
						}
					}),
				},
			];
		}

		return
		[
			new MenuItemSpec
			{
				Header = "Name",
				IsCheckable = true,
				IsChecked = ActiveSort.ColumnId == FileColumnIds.Name,
				Command = SortByNameCommand,
			},
			new MenuItemSpec
			{
				Header = "Extension",
				IsCheckable = true,
				IsChecked = ActiveSort.ColumnId == FileColumnIds.Extension,
				Command = SortByExtensionCommand,
			},
			new MenuItemSpec
			{
				Header = "Size",
				IsCheckable = true,
				IsChecked = ActiveSort.ColumnId == FileColumnIds.Size,
				Command = SortBySizeCommand,
			},
			new MenuItemSpec
			{
				Header = "Modified",
				IsCheckable = true,
				IsChecked = ActiveSort.ColumnId == FileColumnIds.Modified,
				Command = SortByModifiedCommand,
			},
			new MenuItemSpec
			{
				Header = "Type",
				IsCheckable = true,
				IsChecked = ActiveSort.ColumnId == FileColumnIds.Type,
				Command = SortByTypeCommand,
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Ascending",
				IsCheckable = true,
				IsChecked = ActiveSort.Direction == SortDirection.Ascending,
				IsEnabled = ActiveSort.IsSorted,
				Command = new ActionCommand<object>(_ =>
				{
					if (ActiveSort.IsSorted)
					{
						SetSort(new TabSortSpec(ActiveSort.ColumnId, SortDirection.Ascending));
					}
				}),
			},
			new MenuItemSpec
			{
				Header = "Descending",
				IsCheckable = true,
				IsChecked = ActiveSort.Direction == SortDirection.Descending,
				IsEnabled = ActiveSort.IsSorted,
				Command = new ActionCommand<object>(_ =>
				{
					if (ActiveSort.IsSorted)
					{
						SetSort(new TabSortSpec(ActiveSort.ColumnId, SortDirection.Descending));
					}
				}),
			},
		];
	}

	public IReadOnlyList<MenuItemSpec> BuildTabContextMenuSpecs(PaneTabViewModel? tab = null)
	{
		var target = tab is not null && Tabs.Contains(tab) ? tab : _activeTab;
		var isTargetInlineSearch = ReferenceEquals(target, _activeTab)
			? IsInlineSearchMode
			: target.SavedListingMode == PaneListingMode.InlineSearch;
		var targetPath = isTargetInlineSearch
			? GetTabOriginPath(target)
			: (ReferenceEquals(target, _activeTab) && !string.IsNullOrWhiteSpace(CurrentPath)
				? CurrentPath
				: target.Path);

		return
		[
			new MenuItemSpec
			{
				Header = "New Tab",
				IconGlyph = UiIcons.Plus,
				InputGestureText = CommandGestures.NewTab,
				Command = new ActionCommand<object>(_ => OpenNewTab(targetPath)),
			},
			new MenuItemSpec
			{
				Header = "Duplicate Tab",
				Command = new ActionCommand<object>(_ => DuplicateTab(target)),
			},
			new MenuItemSpec
			{
				Header = "Reopen Closed Tab",
				InputGestureText = CommandGestures.ReopenClosedTab,
				IsEnabled = CanReopenClosedTab,
				Command = new ActionCommand<object>(_ => _ = ReopenClosedTab()),
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = target.IsPinned ? "Unpin Tab" : "Pin Tab",
				IconGlyph = UiIcons.Thumbtack,
				Command = new ActionCommand<object>(_ => TogglePinTab(target)),
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Close Tab",
				IconGlyph = UiIcons.Xmark,
				InputGestureText = CommandGestures.CloseTab,
				IsEnabled = CanCloseTab(target),
				Command = new ActionCommand<object>(_ => _ = CloseTab(target)),
			},
			new MenuItemSpec
			{
				Header = "Close Other Tabs",
				IsEnabled = CanCloseOtherTabs(target),
				Command = new ActionCommand<object>(_ => CloseOtherTabs(target)),
			},
			new MenuItemSpec
			{
				Header = "Close Tabs to Right",
				IsEnabled = CanCloseTabsToRight(target),
				Command = new ActionCommand<object>(_ => CloseTabsToRight(target)),
			},
		];
	}

	public IReadOnlyList<MenuItemSpec> BuildPathBarContextMenuSpecs(bool hasClipboardText)
	{
		var hasPath = !string.IsNullOrWhiteSpace(CurrentPath);
		var isLocal = _main.CanOpenFilesLocally;

		return
		[
			new MenuItemSpec
			{
				Header = "Edit Path",
				IconGlyph = UiIcons.Pen,
				InputGestureText = CommandGestures.EditPath,
				Command = new ActionCommand<object>(_ => BeginEditPath()),
			},
			new MenuItemSpec
			{
				Header = "Copy Path",
				IsEnabled = hasPath,
				Command = new ActionCommand<object>(_ => _ = CopyCurrentPathAsync()),
			},
			new MenuItemSpec
			{
				Header = "Paste & Go",
				IconGlyph = UiIcons.Paste,
				IsEnabled = hasClipboardText,
				Command = new ActionCommand<object>(_ => _ = PasteAndGoAsync()),
			},
			MenuItemSpec.Separator(),
			new MenuItemSpec
			{
				Header = "Open Terminal Here",
				IconGlyph = UiIcons.Terminal,
				IsEnabled = isLocal && hasPath && !FileSystemPath.IsComputerRoot(CurrentPath),
				Command = new ActionCommand<object>(_ => _ = OpenTerminalHereAsync(CurrentPath)),
			},
		];
	}
}
