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
using System.Diagnostics.CodeAnalysis;
using System.Windows.Input;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using ReactiveUI;
using UI.Utils;
using SearchHistoryEntry = CrabCommander.UI.Models.SearchHistoryEntry;

namespace CrabCommander.UI.ViewModels;

public readonly record struct HistoryEntrySnapshot(int Index, string Path, string Title, bool IsCurrent);

/// <summary>
/// Per-directory UI view state captured for a tab so navigating back, switching tabs, or refreshing
/// can restore scroll offset, cursor item, and marked multi-selection when layout settings match.
/// </summary>
public sealed record DirectoryViewState(
    double ScrollOffsetY,
    string? CursorFullPath,
    string? CursorName,
    IReadOnlyList<string> MarkedFullPaths,
    PaneViewMode ViewMode,
    int ThumbnailSize,
    TabSortSpec Sort,
    bool HasScrollOffset = true);

/// <summary>
/// Snapshot of a recently closed unpinned tab so <c>Ctrl/Cmd+Shift+T</c> can restore its location and view settings.
/// </summary>
public sealed record ClosedTabSnapshot(
    string Path,
    TabSortSpec Sort,
    PaneViewMode ViewMode,
    int ThumbnailSize,
    string SavedFilter,
    int OriginalIndex);

/// <summary>
/// One tab inside a <see cref="PaneViewModel"/>: holds its directory location, display title,
/// active/closable state, per-tab sort specification, navigation history stack, and per-tab filter
/// and inline search state while inactive.
/// </summary>
public class PaneTabViewModel : ViewModelBase
{
    public const int MaxHistoryEntries = 100;

    private string _path = string.Empty;
    private bool _isActive;
    private bool _canClose;
    private bool _isPinned;
    private Action<PaneTabViewModel> _onSelect;
    private Action<PaneTabViewModel> _onClose;
    private TabSortSpec _sort;
    private PaneViewMode _viewMode;
    private int _thumbnailSize;
    private PaneListingMode _savedListingMode = PaneListingMode.Directory;
    private PaneSearchSpec? _savedSearchSpec;
    private readonly List<TabHistoryEntry> _history = [];
    private int _historyIndex = -1;
    private readonly LinkedList<ViewStateCacheEntry> _viewStateLru = [];
    private readonly Dictionary<string, LinkedListNode<ViewStateCacheEntry>> _viewStateIndex =
        new(ViewStateKeyComparer.Instance);

    private sealed record ViewStateCacheEntry(string Key, DirectoryViewState State);

    private static string NormalizeViewStateKey(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (FileSystemPath.IsComputerRoot(trimmed))
        {
            return FileSystemPath.ComputerRootPath;
        }

        return TransferPaths.Normalize(trimmed);
    }

    private static bool IsCaseInsensitiveViewStateKey(string key) =>
        FileSystemPath.IsComputerRoot(key)
        || key.StartsWith("//", StringComparison.Ordinal)
        || FileSystemPath.IsWindowsPath(key);

    /// <summary>
    /// Compares two paths using the same normalization and case-sensitivity rules as the tab's view-state cache
    /// (case-insensitive for Windows, forward-slash UNC, and <c>computer://</c> paths; ordinal otherwise).
    /// </summary>
    internal static bool AreSameViewStatePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        var normalizedLeft = NormalizeViewStateKey(left);
        var normalizedRight = NormalizeViewStateKey(right);
        return normalizedLeft.Length > 0
            && normalizedRight.Length > 0
            && ViewStateKeyComparer.Instance.Equals(normalizedLeft, normalizedRight);
    }

    internal sealed class ViewStateKeyComparer : IEqualityComparer<string>
    {
        public static readonly ViewStateKeyComparer Instance = new();

        public bool Equals(string? x, string? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }

            if (x is null || y is null)
            {
                return false;
            }

            var comparison = IsCaseInsensitiveViewStateKey(x) && IsCaseInsensitiveViewStateKey(y)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(x, y, comparison);
        }

        public int GetHashCode(string obj) =>
            IsCaseInsensitiveViewStateKey(obj)
                ? StringComparer.OrdinalIgnoreCase.GetHashCode(obj)
                : StringComparer.Ordinal.GetHashCode(obj);
    }

    public PaneTabViewModel(
        string initialPath,
        Action<PaneTabViewModel> onSelect,
        Action<PaneTabViewModel> onClose,
        TabSortSpec? initialSort = null,
        bool initialIsActive = false,
        PaneViewMode initialViewMode = PaneViewMode.Details,
        int initialThumbnailSize = PaneViewModeCodec.DefaultThumbnailSize,
        bool initialIsPinned = false)
    {
        ArgumentNullException.ThrowIfNull(onSelect);
        ArgumentNullException.ThrowIfNull(onClose);

        _onSelect = onSelect;
        _onClose = onClose;
        _path = initialPath ?? string.Empty;
        _sort = initialSort ?? TabSortSpec.None;
        _isActive = initialIsActive;
        _isPinned = initialIsPinned;
        _viewMode = initialViewMode;
        _thumbnailSize = PaneViewModeCodec.QuantizeThumbnailSize(initialThumbnailSize);
        if (!string.IsNullOrWhiteSpace(_path))
        {
            _history.Add(new DirectoryHistoryEntry(_path));
            _historyIndex = 0;
        }
        SelectCommand = new ActionCommand<object>(_ => _onSelect(this));
        CloseCommand = new ActionCommand<object>(_ => _onClose(this));
    }

    /// <summary>Rebinds tab click/close callbacks to the owning pane after swapping panes.</summary>
    internal void RebindHandlers(Action<PaneTabViewModel> onSelect, Action<PaneTabViewModel> onClose)
    {
        ArgumentNullException.ThrowIfNull(onSelect);
        ArgumentNullException.ThrowIfNull(onClose);
        _onSelect = onSelect;
        _onClose = onClose;
    }

    public string Path
    {
        get => _path;
        set
        {
            if (_path == value)
            {
                return;
            }

            this.RaiseAndSetIfChanged(ref _path, value);
            this.RaisePropertyChanged(nameof(Title));
        }
    }

    public string Title => CurrentHistoryEntry is SearchHistoryEntry searchEntry
        ? searchEntry.Title
        : _savedListingMode == PaneListingMode.InlineSearch && _savedSearchSpec is not null
            ? FormatSearchTitle(_savedSearchSpec)
            : FormatTitle(_path);

    public bool IsActive
    {
        get => _isActive;
        set => this.RaiseAndSetIfChanged(ref _isActive, value);
    }

    public bool CanClose
    {
        get => _canClose;
        set => this.RaiseAndSetIfChanged(ref _canClose, value);
    }

    /// <summary>True when this tab is pinned to the left group of its pane's tab strip.</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set => this.RaiseAndSetIfChanged(ref _isPinned, value);
    }

    /// <summary>The pane filter text remembered for this tab while another tab is active.</summary>
    public string SavedFilter { get; set; } = string.Empty;

    /// <summary>Listing mode remembered for this tab across tab switches.</summary>
    public PaneListingMode SavedListingMode
    {
        get => _savedListingMode;
        set
        {
            if (_savedListingMode == value)
            {
                return;
            }

            _savedListingMode = value;
            this.RaisePropertyChanged(nameof(Title));
        }
    }

    /// <summary>Inline search spec remembered for this tab across tab switches.</summary>
    public PaneSearchSpec? SavedSearchSpec
    {
        get => _savedSearchSpec;
        set
        {
            if (_savedSearchSpec == value)
            {
                return;
            }

            _savedSearchSpec = value;
            this.RaisePropertyChanged(nameof(Title));
        }
    }

    /// <summary>Cached inline search snapshot remembered for this tab across tab switches.</summary>
    public PaneSearchSnapshot? SavedSearchSnapshot { get; set; }

    /// <summary>Active column sort remembered for this tab across switches and restarts.</summary>
    public TabSortSpec Sort
    {
        get => _sort;
        set => this.RaiseAndSetIfChanged(ref _sort, value ?? TabSortSpec.None);
    }

    /// <summary>Display mode (Details, Thumbnails, or ThumbnailsOverlay) remembered per tab.</summary>
    public PaneViewMode ViewMode
    {
        get => _viewMode;
        set => this.RaiseAndSetIfChanged(ref _viewMode, value);
    }

    /// <summary>Thumbnail bucket size in DIPs (<c>64, 128, 256, 512</c>) remembered per tab.</summary>
    public int ThumbnailSize
    {
        get => _thumbnailSize;
        set => this.RaiseAndSetIfChanged(ref _thumbnailSize, PaneViewModeCodec.QuantizeThumbnailSize(value));
    }

    public ICommand SelectCommand { get; }

    public ICommand CloseCommand { get; }

    public bool CanGoBack => _historyIndex > 0;

    public bool CanGoForward => _historyIndex >= 0 && _historyIndex < _history.Count - 1;

    public int HistoryCount => _history.Count;

    public int HistoryIndex => _historyIndex;

    public TabHistoryEntry? CurrentHistoryEntry =>
        _historyIndex >= 0 && _historyIndex < _history.Count ? _history[_historyIndex] : null;

    public string? BackTargetPath => CanGoBack ? GetEntryPath(_history[_historyIndex - 1]) : null;

    public string? ForwardTargetPath => CanGoForward ? GetEntryPath(_history[_historyIndex + 1]) : null;

    /// <summary>
    /// Appends <paramref name="fullPath"/> to this tab's history, truncating any forward entries
    /// and skipping consecutive duplicate directory visits.
    /// </summary>
    public void RecordVisit(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        if (_historyIndex >= 0 && _historyIndex < _history.Count
            && _history[_historyIndex] is DirectoryHistoryEntry currentDir
            && string.Equals(currentDir.FullPath, fullPath, StringComparison.Ordinal))
        {
            return;
        }

        AppendHistoryEntry(new DirectoryHistoryEntry(fullPath));
    }

    /// <summary>
    /// Appends an inline search visit to this tab's history, truncating any forward entries
    /// and updating/deduplicating consecutive visits to the same <see cref="PaneSearchSpec"/>.
    /// </summary>
    public void RecordSearchVisit(PaneSearchSpec spec, PaneSearchSnapshot? snapshot = null)
    {
        ArgumentNullException.ThrowIfNull(spec);

        if (_historyIndex >= 0 && _historyIndex < _history.Count
            && _history[_historyIndex] is SearchHistoryEntry currentSearch
            && currentSearch.Spec == spec)
        {
            if (snapshot is not null)
            {
                _history[_historyIndex] = currentSearch with
                {
                    CachedSnapshot = snapshot,
                };
                this.RaisePropertyChanged(nameof(CurrentHistoryEntry));
            }

            return;
        }

        AppendHistoryEntry(new SearchHistoryEntry(spec, FormatSearchTitle(spec), snapshot));
    }

    /// <summary>Updates the cached snapshot on the current <see cref="SearchHistoryEntry"/> if active.</summary>
    public void UpdateCurrentSearchSnapshot(PaneSearchSnapshot snapshot)
        => UpdateSearchSnapshotAt(_historyIndex, snapshot);

    /// <summary>Updates the cached snapshot on the <see cref="SearchHistoryEntry"/> at <paramref name="index"/> if valid.</summary>
    public bool UpdateSearchSnapshotAt(int index, PaneSearchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (index < 0 || index >= _history.Count || _history[index] is not SearchHistoryEntry entry)
        {
            return false;
        }

        _history[index] = entry with
        {
            Spec = snapshot.Spec,
            Title = FormatSearchTitle(snapshot.Spec),
            CachedSnapshot = snapshot,
        };
        if (index == _historyIndex)
        {
            this.RaisePropertyChanged(nameof(Title));
            this.RaisePropertyChanged(nameof(CurrentHistoryEntry));
        }

        return true;
    }

    private void AppendHistoryEntry(TabHistoryEntry entry)
    {
        if (_historyIndex + 1 < _history.Count)
        {
            _history.RemoveRange(_historyIndex + 1, _history.Count - (_historyIndex + 1));
        }

        _history.Add(entry);
        if (_history.Count > MaxHistoryEntries)
        {
            var overflow = _history.Count - MaxHistoryEntries;
            _history.RemoveRange(0, overflow);
        }

        _historyIndex = _history.Count - 1;
        this.RaisePropertyChanged(nameof(Title));
        this.RaisePropertyChanged(nameof(CurrentHistoryEntry));
    }

    public bool TryStepBack(out int targetIndex, out string path)
    {
        if (TryStepBackEntry(out targetIndex, out var entry))
        {
            path = GetEntryPath(entry);
            return true;
        }

        path = string.Empty;
        return false;
    }

    public bool TryStepForward(out int targetIndex, out string path)
    {
        if (TryStepForwardEntry(out targetIndex, out var entry))
        {
            path = GetEntryPath(entry);
            return true;
        }

        path = string.Empty;
        return false;
    }

    public bool TryGetHistoryAt(int index, out string path)
    {
        if (TryGetHistoryEntryAt(index, out var entry))
        {
            path = GetEntryPath(entry);
            return true;
        }

        path = string.Empty;
        return false;
    }

    public bool TryStepBackEntry(out int targetIndex, [NotNullWhen(true)] out TabHistoryEntry? entry)
    {
        if (CanGoBack)
        {
            targetIndex = _historyIndex - 1;
            entry = _history[targetIndex];
            return true;
        }

        targetIndex = -1;
        entry = null;
        return false;
    }

    public bool TryStepForwardEntry(out int targetIndex, [NotNullWhen(true)] out TabHistoryEntry? entry)
    {
        if (CanGoForward)
        {
            targetIndex = _historyIndex + 1;
            entry = _history[targetIndex];
            return true;
        }

        targetIndex = -1;
        entry = null;
        return false;
    }

    public bool TryGetHistoryEntryAt(int index, [NotNullWhen(true)] out TabHistoryEntry? entry)
    {
        if (index >= 0 && index < _history.Count)
        {
            entry = _history[index];
            return true;
        }

        entry = null;
        return false;
    }

    public void CommitHistoryIndex(int targetIndex)
    {
        if (targetIndex >= 0 && targetIndex < _history.Count)
        {
            _historyIndex = targetIndex;
            this.RaisePropertyChanged(nameof(Title));
            this.RaisePropertyChanged(nameof(CurrentHistoryEntry));
        }
    }

    /// <summary>
    /// Stores a defensive copy of <paramref name="state"/> under the normalized key for <paramref name="path"/>,
    /// promoting it to the most-recently-used slot and evicting the oldest entry if the cache exceeds <see cref="MaxHistoryEntries"/>.
    /// </summary>
    public void SaveViewState(string path, DirectoryViewState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var key = NormalizeViewStateKey(path);
        if (key.Length == 0)
        {
            return;
        }

        var normalizedState = state.MarkedFullPaths is { Count: > 0 }
            ? state with { MarkedFullPaths = [.. state.MarkedFullPaths] }
            : state with { MarkedFullPaths = [] };

        if (_viewStateIndex.TryGetValue(key, out var existing))
        {
            existing.Value = new ViewStateCacheEntry(existing.Value.Key, normalizedState);
            _viewStateLru.Remove(existing);
            _viewStateLru.AddFirst(existing);
            return;
        }

        var node = _viewStateLru.AddFirst(new ViewStateCacheEntry(key, normalizedState));
        _viewStateIndex[key] = node;

        while (_viewStateLru.Count > MaxHistoryEntries && _viewStateLru.Last is { } oldest)
        {
            _viewStateLru.RemoveLast();
            _viewStateIndex.Remove(oldest.Value.Key);
        }
    }

    /// <summary>
    /// Looks up the cached <see cref="DirectoryViewState"/> for <paramref name="path"/> and promotes it
    /// to the most-recently-used slot when found.
    /// </summary>
    public bool TryGetViewState(string path, [NotNullWhen(true)] out DirectoryViewState? state)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            state = null;
            return false;
        }

        var key = NormalizeViewStateKey(path);
        if (key.Length == 0 || !_viewStateIndex.TryGetValue(key, out var node))
        {
            state = null;
            return false;
        }

        _viewStateLru.Remove(node);
        _viewStateLru.AddFirst(node);
        state = node.Value.State;
        return true;
    }

    /// <summary>
    /// Rewrites this tab's <see cref="Path"/> and matching history entries when a directory
    /// matching or containing them is renamed.
    /// </summary>
    public bool RewritePathPrefix(string oldPrefix, string newPrefix)
    {
        var changed = false;
        if (FileSystemPath.TryRewritePathPrefix(_path, oldPrefix, newPrefix, out var rewrittenPath)
            && !string.Equals(_path, rewrittenPath, StringComparison.Ordinal))
        {
            Path = rewrittenPath;
            changed = true;
        }

        if (_savedSearchSpec is not null
            && FileSystemPath.TryRewritePathPrefix(_savedSearchSpec.RootPath, oldPrefix, newPrefix, out var rewrittenSavedRoot)
            && !string.Equals(_savedSearchSpec.RootPath, rewrittenSavedRoot, StringComparison.Ordinal))
        {
            SavedSearchSpec = _savedSearchSpec with { RootPath = rewrittenSavedRoot };
            changed = true;
        }

        for (var i = 0; i < _history.Count; i++)
        {
            switch (_history[i])
            {
                case DirectoryHistoryEntry dirEntry:
                    if (FileSystemPath.TryRewritePathPrefix(dirEntry.FullPath, oldPrefix, newPrefix, out var rewrittenEntry)
                        && !string.Equals(dirEntry.FullPath, rewrittenEntry, StringComparison.Ordinal))
                    {
                        _history[i] = new DirectoryHistoryEntry(rewrittenEntry);
                        changed = true;
                    }
                    break;

                case SearchHistoryEntry searchEntry:
                    if (FileSystemPath.TryRewritePathPrefix(searchEntry.Spec.RootPath, oldPrefix, newPrefix, out var rewrittenRoot)
                        && !string.Equals(searchEntry.Spec.RootPath, rewrittenRoot, StringComparison.Ordinal))
                    {
                        var updatedSpec = searchEntry.Spec with { RootPath = rewrittenRoot };
                        var updatedSnapshot = searchEntry.CachedSnapshot is not null
                            ? searchEntry.CachedSnapshot with { Spec = updatedSpec }
                            : null;
                        _history[i] = searchEntry with
                        {
                            Spec = updatedSpec,
                            Title = FormatSearchTitle(updatedSpec),
                            CachedSnapshot = updatedSnapshot,
                        };
                        changed = true;
                    }
                    break;
            }
        }

        if (RewriteViewStatePaths(oldPrefix, newPrefix))
        {
            changed = true;
        }

        if (changed)
        {
            this.RaisePropertyChanged(nameof(Title));
            this.RaisePropertyChanged(nameof(CurrentHistoryEntry));
        }

        return changed;
    }

    private bool RewriteViewStatePaths(string oldPrefix, string newPrefix)
    {
        if (_viewStateLru.Count == 0)
        {
            return false;
        }

        var anyChanged = false;
        var anyKeyChanged = false;
        HashSet<LinkedListNode<ViewStateCacheEntry>>? rewrittenKeyNodes = null;
        var node = _viewStateLru.First;
        while (node is not null)
        {
            var entry = node.Value;
            var nextKey = entry.Key;
            var keyChanged = false;
            if (FileSystemPath.TryRewritePathPrefix(entry.Key, oldPrefix, newPrefix, out var rewrittenKey))
            {
                var normalizedKey = NormalizeViewStateKey(rewrittenKey);
                if (normalizedKey.Length > 0 && !string.Equals(entry.Key, normalizedKey, StringComparison.Ordinal))
                {
                    nextKey = normalizedKey;
                    keyChanged = true;
                    anyKeyChanged = true;
                    anyChanged = true;
                    (rewrittenKeyNodes ??= []).Add(node);
                }
            }

            var state = entry.State;
            var nextCursorPath = state.CursorFullPath;
            var nextCursorName = state.CursorName;
            var stateChanged = false;

            if (!string.IsNullOrEmpty(state.CursorFullPath)
                && FileSystemPath.TryRewritePathPrefix(state.CursorFullPath, oldPrefix, newPrefix, out var rewrittenCursor)
                && !string.Equals(state.CursorFullPath, rewrittenCursor, StringComparison.Ordinal))
            {
                nextCursorPath = rewrittenCursor;
                var rewrittenName = FileSystemPath.GetFileName(rewrittenCursor);
                if (!string.IsNullOrEmpty(rewrittenName))
                {
                    nextCursorName = rewrittenName;
                }
                stateChanged = true;
            }

            var nextMarked = state.MarkedFullPaths;
            if (state.MarkedFullPaths.Count > 0)
            {
                List<string>? updatedMarked = null;
                for (var i = 0; i < state.MarkedFullPaths.Count; i++)
                {
                    var markedPath = state.MarkedFullPaths[i];
                    if (FileSystemPath.TryRewritePathPrefix(markedPath, oldPrefix, newPrefix, out var rewrittenMarked)
                        && !string.Equals(markedPath, rewrittenMarked, StringComparison.Ordinal))
                    {
                        updatedMarked ??= new List<string>(state.MarkedFullPaths);
                        updatedMarked[i] = rewrittenMarked;
                    }
                }

                if (updatedMarked is not null)
                {
                    nextMarked = updatedMarked;
                    stateChanged = true;
                }
            }

            if (stateChanged)
            {
                state = state with
                {
                    CursorFullPath = nextCursorPath,
                    CursorName = nextCursorName,
                    MarkedFullPaths = nextMarked,
                };
                anyChanged = true;
            }

            if (keyChanged || stateChanged)
            {
                node.Value = new ViewStateCacheEntry(nextKey, state);
            }

            node = node.Next;
        }

        if (anyKeyChanged)
        {
            _viewStateIndex.Clear();
            var current = _viewStateLru.First;
            while (current is not null)
            {
                var next = current.Next;
                var key = current.Value.Key;
                if (!_viewStateIndex.TryGetValue(key, out var existing))
                {
                    _viewStateIndex[key] = current;
                }
                else
                {
                    var currentWasRewritten = rewrittenKeyNodes?.Contains(current) == true;
                    var existingWasRewritten = rewrittenKeyNodes?.Contains(existing) == true;
                    if (currentWasRewritten && !existingWasRewritten)
                    {
                        _viewStateLru.Remove(existing);
                        _viewStateIndex[key] = current;
                    }
                    else
                    {
                        _viewStateLru.Remove(current);
                    }
                }

                current = next;
            }
        }

        return anyChanged;
    }

    /// <summary>
    /// Updates an inactive tab's path to a surviving ancestor after its folder was deleted.
    /// </summary>
    public bool ReplacePathForDeletedDirectory(string survivingPath)
    {
        if (string.IsNullOrWhiteSpace(survivingPath))
        {
            return false;
        }

        var wasInlineSearch = SavedListingMode == PaneListingMode.InlineSearch;
        if (!wasInlineSearch && string.Equals(_path, survivingPath, StringComparison.Ordinal))
        {
            return false;
        }

        SavedListingMode = PaneListingMode.Directory;
        SavedSearchSpec = null;
        SavedSearchSnapshot = null;
        Path = survivingPath;
        RecordVisit(survivingPath);
        return true;
    }

    /// <summary>Returns this tab's history entries ordered newest-first for menu display.</summary>
    public IReadOnlyList<HistoryEntrySnapshot> GetHistorySnapshot()
    {
        if (_history.Count == 0)
        {
            return [];
        }

        var items = new List<HistoryEntrySnapshot>(_history.Count);
        for (var i = _history.Count - 1; i >= 0; i--)
        {
            var entry = _history[i];
            items.Add(new HistoryEntrySnapshot(i, GetEntryPath(entry), entry.Title, i == _historyIndex));
        }

        return items;
    }

    public static string FormatSearchTitle(PaneSearchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var query = spec.RawQuery?.Trim();
        return string.IsNullOrEmpty(query)
            ? $"Search: {FormatTitle(spec.RootPath)}"
            : $"Search: {query}";
    }

    private static string GetEntryPath(TabHistoryEntry entry) => entry switch
    {
        DirectoryHistoryEntry dir => dir.FullPath,
        SearchHistoryEntry search => search.Spec.RootPath,
        _ => string.Empty,
    };

    /// <summary>Extracts a concise folder name from a directory path for the tab strip.</summary>
    public static string FormatTitle(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "...";
        }

        if (FileSystemPath.IsComputerRoot(path))
        {
            return FileSystemPath.ComputerRootDisplayName;
        }

        if (path == "/")
        {
            return "/";
        }

        // Preserve Windows drive roots such as "C:\".
        if (path.Length == 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
        {
            return path;
        }

        var trimmed = path.TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(trimmed))
        {
            return "/";
        }

        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        return lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
    }
}
