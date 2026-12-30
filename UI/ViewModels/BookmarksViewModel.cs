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
using System.Windows.Input;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using ReactiveUI;
using UI.Utils;

namespace CrabCommander.UI.ViewModels;

public sealed class BookmarkItemViewModel : ViewModelBase
{
    public BookmarkItemViewModel(
        string name,
        string path,
        bool canMoveUp,
        bool canMoveDown,
        Action<BookmarkItemViewModel> onOpen,
        Action<BookmarkItemViewModel> onRename,
        Action<BookmarkItemViewModel> onMoveUp,
        Action<BookmarkItemViewModel> onMoveDown,
        Action<BookmarkItemViewModel> onDelete,
        BookmarkKind kind = BookmarkKind.Directory,
        string? serializedSearchJson = null,
        SavedBookmark? model = null)
    {
        Name = name;
        Path = path;
        Kind = kind;
        SerializedSearchJson = serializedSearchJson;
        Model = model ?? new SavedBookmark(name, path, kind, kind == BookmarkKind.SavedSearch ? serializedSearchJson : null);
        Subtitle = BuildSubtitle(kind, path, serializedSearchJson);
        CanMoveUp = canMoveUp;
        CanMoveDown = canMoveDown;
        OpenCommand = new ActionCommand<object>(_ => onOpen(this));
        RenameCommand = new ActionCommand<object>(_ => onRename(this));
        MoveUpCommand = new ActionCommand<object>(_ => onMoveUp(this));
        MoveDownCommand = new ActionCommand<object>(_ => onMoveDown(this));
        DeleteCommand = new ActionCommand<object>(_ => onDelete(this));
    }

    public string Name { get; }

    public string Path { get; }

    public BookmarkKind Kind { get; }

    public string? SerializedSearchJson { get; }

    public bool IsSavedSearch => Kind == BookmarkKind.SavedSearch;

    public string Subtitle { get; }

    internal SavedBookmark Model { get; }

    public bool CanMoveUp { get; }

    public bool CanMoveDown { get; }

    public ICommand OpenCommand { get; }

    public ICommand RenameCommand { get; }

    public ICommand MoveUpCommand { get; }

    public ICommand MoveDownCommand { get; }

    public ICommand DeleteCommand { get; }

    private static string BuildSubtitle(BookmarkKind kind, string path, string? serializedSearchJson)
    {
        if (kind != BookmarkKind.SavedSearch
            || !BookmarkStore.TryDeserializeSearchPayload(serializedSearchJson, out var payload)
            || payload is null)
        {
            return FileSystemPath.IsComputerRoot(path) ? FileSystemPath.ComputerRootDisplayName : path;
        }

        var root = string.IsNullOrWhiteSpace(payload.RootPath) ? path : payload.RootPath;
        return BookmarksViewModel.FormatSearchSubtitle(root, payload.RawQuery, payload.IsContentMode);
    }
}

/// <summary>
/// Manages per-server directory bookmarks persisted via <see cref="BookmarkStore"/> and drives the
/// <c>Ctrl+D</c> hotlist overlay.
/// </summary>
public sealed class BookmarksViewModel : ViewModelBase
{
    private readonly BookmarkStore _store;
    private readonly string _serverKey;
    private readonly List<SavedBookmark> _all = [];
    private PaneViewModel? _targetPane;
    private string _query = string.Empty;
    private int _selectedIndex = -1;
    private bool _isOpen;
    private bool _isRenaming;
    private string _renameText = string.Empty;
    private SavedBookmark? _renamingBookmark;

    public BookmarksViewModel(BookmarkStore store, string serverKey)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _serverKey = string.IsNullOrWhiteSpace(serverKey) ? ServerScopeKey.Local : serverKey;

        CloseCommand = new ActionCommand<object>(_ => Close());
        AddOrRemoveCurrentCommand = new ActionCommand<object>(_ => AddOrRemoveCurrent());
        CommitRenameCommand = new ActionCommand<object>(_ => CommitRename());
        CancelRenameCommand = new ActionCommand<object>(_ => CancelRename());

        ReloadFromStore();
    }

    public event EventHandler? BookmarksChanged;

    public event EventHandler? BeforeOpen;

    public event EventHandler? CloseRequested;

    public ObservableCollection<BookmarkItemViewModel> FilteredItems { get; } = [];

    public ICommand CloseCommand { get; }

    public ICommand AddOrRemoveCurrentCommand { get; }

    public ICommand CommitRenameCommand { get; }

    public ICommand CancelRenameCommand { get; }

    public bool IsOpen
    {
        get => _isOpen;
        private set => this.RaiseAndSetIfChanged(ref _isOpen, value);
    }

    public string Query
    {
        get => _query;
        set
        {
            this.RaiseAndSetIfChanged(ref _query, value ?? string.Empty);
            RefreshFiltered();
        }
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set => this.RaiseAndSetIfChanged(ref _selectedIndex, value);
    }

    public BookmarkItemViewModel? SelectedItem =>
        SelectedIndex >= 0 && SelectedIndex < FilteredItems.Count ? FilteredItems[SelectedIndex] : null;

    internal static string FormatSearchSubtitle(string rootPath, string? rawQuery, bool isContentMode)
    {
        var displayRoot = FileSystemPath.IsComputerRoot(rootPath)
            ? FileSystemPath.ComputerRootDisplayName
            : rootPath;
        var prefix = isContentMode ? "Content search" : "Search";
        var query = rawQuery?.Trim();
        return string.IsNullOrEmpty(query)
            ? $"{prefix} in {displayRoot}"
            : $"{prefix} in {displayRoot}: {query}";
    }

    public string CurrentPanePath
    {
        get
        {
            if (_targetPane is { IsInlineSearchMode: true, SearchContext.ActiveSpec: { } spec })
            {
                return FormatSearchSubtitle(spec.RootPath, spec.RawQuery, spec.IsContentMode);
            }

            var path = _targetPane?.CurrentPath ?? string.Empty;
            return FileSystemPath.IsComputerRoot(path) ? FileSystemPath.ComputerRootDisplayName : path;
        }
    }

    public bool HasCurrentPanePath => _targetPane is { IsInlineSearchMode: true, SearchContext.ActiveSpec: { } spec }
        ? !string.IsNullOrWhiteSpace(spec.RootPath)
        : !string.IsNullOrWhiteSpace(_targetPane?.CurrentPath);

    public bool IsCurrentPathBookmarked => _targetPane is { IsInlineSearchMode: true, SearchContext.ActiveSpec: { } spec }
        ? IsSearchBookmarked(spec)
        : IsBookmarked(_targetPane?.CurrentPath);

    public string AddOrRemoveCurrentLabel => IsCurrentPathBookmarked
        ? "★ Remove current"
        : "☆ Bookmark current";

    public bool IsRenaming
    {
        get => _isRenaming;
        private set => this.RaiseAndSetIfChanged(ref _isRenaming, value);
    }

    public string RenameText
    {
        get => _renameText;
        set => this.RaiseAndSetIfChanged(ref _renameText, value ?? string.Empty);
    }

    public bool HasNoResults => FilteredItems.Count == 0;

    public string EmptyMessage => _all.Count == 0
        ? "No bookmarks yet for this server.\nClick 'Bookmark current' or press Ctrl+Shift+D to add this folder."
        : "No bookmarks match your filter.";

    public void Open(PaneViewModel targetPane)
    {
        ArgumentNullException.ThrowIfNull(targetPane);
        BeforeOpen?.Invoke(this, EventArgs.Empty);

        _targetPane = targetPane;
        _query = string.Empty;
        this.RaisePropertyChanged(nameof(Query));
        CancelRename();
        ReloadFromStore();

        IsOpen = true;
        RefreshCurrentPaneBindings();
        RefreshFiltered();
    }

    public void Close()
    {
        if (!IsOpen && !_isRenaming)
        {
            return;
        }

        CancelRename();
        IsOpen = false;
        SelectedIndex = -1;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    public bool IsBookmarked(string? path)
    {
        var key = NormalizePathKey(path);
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        return _all.Any(b => b.Kind == BookmarkKind.Directory
            && string.Equals(NormalizePathKey(b.Path), key, StringComparison.Ordinal));
    }

    public bool ToggleBookmark(string? path)
    {
        var key = NormalizePathKey(path);
        if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var existingIndex = _all.FindIndex(b => b.Kind == BookmarkKind.Directory
            && string.Equals(NormalizePathKey(b.Path), key, StringComparison.Ordinal));
        bool nowBookmarked;
        if (existingIndex >= 0)
        {
            _all.RemoveAt(existingIndex);
            nowBookmarked = false;
        }
        else
        {
            var isComputerRoot = FileSystemPath.IsComputerRoot(path);
            var defaultName = isComputerRoot
                ? FileSystemPath.ComputerRootDisplayName
                : FileSystemPath.GetFileName(path);
            if (string.IsNullOrEmpty(defaultName))
            {
                defaultName = path;
            }

            var storedPath = isComputerRoot ? FileSystemPath.ComputerRootPath : path;
            _all.Add(new SavedBookmark(defaultName, storedPath));
            nowBookmarked = true;
        }

        SaveAndNotify();
        return nowBookmarked;
    }

    public bool IsSearchBookmarked(PaneSearchSpec? spec)
    {
        if (spec is null || string.IsNullOrWhiteSpace(spec.RootPath))
        {
            return false;
        }

        return FindSavedSearchIndex(spec) >= 0;
    }

    public bool ToggleSavedSearchBookmark(PaneSearchSpec spec, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(spec.RootPath))
        {
            return false;
        }

        var existingIndex = FindSavedSearchIndex(spec);
        bool nowBookmarked;
        if (existingIndex >= 0)
        {
            _all.RemoveAt(existingIndex);
            nowBookmarked = false;
        }
        else
        {
            var isComputerRoot = FileSystemPath.IsComputerRoot(spec.RootPath);
            var storedRoot = isComputerRoot ? FileSystemPath.ComputerRootPath : spec.RootPath;
            var displayName = !string.IsNullOrWhiteSpace(name)
                ? name.Trim()
                : PaneTabViewModel.FormatSearchTitle(spec with { RootPath = storedRoot });
            var payload = new SavedSearchPayload(storedRoot, spec.RawQuery ?? string.Empty, spec.IsContentMode, spec.IsGrouped);
            var json = BookmarkStore.SerializeSearchPayload(payload);
            _all.Add(new SavedBookmark(displayName, storedRoot, BookmarkKind.SavedSearch, json));
            nowBookmarked = true;
        }

        SaveAndNotify();
        return nowBookmarked;
    }

    public void AddOrRemoveCurrent()
    {
        if (_targetPane is { IsInlineSearchMode: true, SearchContext.ActiveSpec: { } spec })
        {
            if (!string.IsNullOrWhiteSpace(spec.RootPath))
            {
                ToggleSavedSearchBookmark(spec);
            }
            return;
        }

        if (HasCurrentPanePath)
        {
            ToggleBookmark(CurrentPanePath);
        }
    }

    public void MoveSelection(int offset)
    {
        if (FilteredItems.Count == 0)
        {
            SelectedIndex = -1;
            return;
        }

        var count = FilteredItems.Count;
        var next = (SelectedIndex + offset) % count;
        if (next < 0)
        {
            next += count;
        }

        SelectedIndex = next;
    }

    public bool RunSelected(bool openInNewTab = false)
    {
        var selected = SelectedItem;
        if (selected is null)
        {
            return false;
        }

        return OpenItem(selected, openInNewTab);
    }

    public bool OpenItem(BookmarkItemViewModel item, bool openInNewTab = false)
    {
        if (_targetPane is null)
        {
            return false;
        }

        if (item.IsSavedSearch)
        {
            if (!BookmarkStore.TryDeserializeSearchPayload(item.SerializedSearchJson, out var payload) || payload is null)
            {
                return false;
            }

            var rootPath = string.IsNullOrWhiteSpace(payload.RootPath) ? item.Path : payload.RootPath;
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                return false;
            }

            var spec = new PaneSearchSpec(rootPath, payload.RawQuery, payload.IsContentMode, payload.IsGrouped);
            if (openInNewTab)
            {
                _targetPane.OpenNewTab(spec.RootPath);
            }

            _ = _targetPane.StartInlineSearchAsync(spec);
            Close();
            return true;
        }

        if (string.IsNullOrWhiteSpace(item.Path))
        {
            return false;
        }

        if (openInNewTab)
        {
            _targetPane.OpenNewTab(item.Path);
        }
        else
        {
            _targetPane.NavigateToPath(item.Path);
        }

        Close();
        return true;
    }

    public void BeginRename(BookmarkItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _renamingBookmark = item.Model;
        RenameText = item.Name;
        IsRenaming = true;
    }

    public void CommitRename()
    {
        if (!IsRenaming || _renamingBookmark is null)
        {
            CancelRename();
            return;
        }

        var trimmed = RenameText.Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
            var idx = FindBookmarkIndex(_renamingBookmark);
            if (idx >= 0)
            {
                _all[idx] = _all[idx] with { Name = trimmed };
                SaveAndNotify();
            }
        }

        CancelRename();
    }

    public void CancelRename()
    {
        _renamingBookmark = null;
        RenameText = string.Empty;
        IsRenaming = false;
    }

    public void MoveUp(BookmarkItemViewModel item) => MoveItem(item, -1);

    public void MoveDown(BookmarkItemViewModel item) => MoveItem(item, 1);

    public void Delete(BookmarkItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var idx = FindBookmarkIndex(item.Model);
        if (idx < 0)
        {
            return;
        }

        if (_renamingBookmark is not null
            && (ReferenceEquals(_all[idx], _renamingBookmark)
                || EqualityComparer<SavedBookmark>.Default.Equals(_all[idx], _renamingBookmark)))
        {
            CancelRename();
        }

        _all.RemoveAt(idx);
        SaveAndNotify();
    }

    private void MoveItem(BookmarkItemViewModel item, int delta)
    {
        var idx = FindBookmarkIndex(item.Model);
        var target = idx + delta;
        if (idx < 0 || target < 0 || target >= _all.Count)
        {
            return;
        }

        var moved = _all[idx];
        (_all[idx], _all[target]) = (_all[target], _all[idx]);
        SaveAndNotify();
        SelectedIndex = FilteredItems.ToList().FindIndex(b =>
            ReferenceEquals(b.Model, moved)
            || EqualityComparer<SavedBookmark>.Default.Equals(b.Model, moved));
    }

    private void ReloadFromStore()
    {
        _all.Clear();
        _all.AddRange(_store.Load(_serverKey));
    }

    private void SaveAndNotify()
    {
        _store.Save(_serverKey, _all);
        RefreshCurrentPaneBindings();
        RefreshFiltered();
        BookmarksChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshCurrentPaneBindings()
    {
        this.RaisePropertyChanged(nameof(CurrentPanePath));
        this.RaisePropertyChanged(nameof(HasCurrentPanePath));
        this.RaisePropertyChanged(nameof(IsCurrentPathBookmarked));
        this.RaisePropertyChanged(nameof(AddOrRemoveCurrentLabel));
    }

    private void RefreshFiltered()
    {
        var previouslySelectedModel = SelectedItem?.Model;
        var filter = _query.Trim();
        var matching = string.IsNullOrEmpty(filter)
            ? _all.Select((b, idx) => (Bookmark: b, FullIndex: idx)).ToList()
            : _all
                .Select((b, idx) => (Bookmark: b, FullIndex: idx))
                .Where(pair => MatchesFilter(pair.Bookmark, filter))
                .ToList();

        FilteredItems.Clear();
        var allowReorder = string.IsNullOrEmpty(filter);
        for (var i = 0; i < matching.Count; i++)
        {
            var entry = matching[i].Bookmark;
            var fullIndex = matching[i].FullIndex;
            FilteredItems.Add(new BookmarkItemViewModel(
                entry.Name,
                entry.Path,
                canMoveUp: allowReorder && fullIndex > 0,
                canMoveDown: allowReorder && fullIndex < _all.Count - 1,
                item => OpenItem(item),
                BeginRename,
                MoveUp,
                MoveDown,
                Delete,
                entry.Kind,
                entry.SerializedSearchJson,
                entry));
        }

        this.RaisePropertyChanged(nameof(HasNoResults));
        this.RaisePropertyChanged(nameof(EmptyMessage));

        if (FilteredItems.Count == 0)
        {
            SelectedIndex = -1;
            return;
        }

        var preservedIndex = previouslySelectedModel is not null
            ? FilteredItems.ToList().FindIndex(x =>
                ReferenceEquals(x.Model, previouslySelectedModel)
                || EqualityComparer<SavedBookmark>.Default.Equals(x.Model, previouslySelectedModel))
            : -1;
        SelectedIndex = preservedIndex >= 0 ? preservedIndex : 0;
    }

    private int FindBookmarkIndex(SavedBookmark target)
    {
        for (var i = 0; i < _all.Count; i++)
        {
            if (ReferenceEquals(_all[i], target))
            {
                return i;
            }
        }

        for (var i = 0; i < _all.Count; i++)
        {
            if (EqualityComparer<SavedBookmark>.Default.Equals(_all[i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private int FindSavedSearchIndex(PaneSearchSpec spec)
    {
        var key = NormalizePathKey(spec.RootPath);
        var rawQuery = spec.RawQuery ?? string.Empty;

        for (var i = 0; i < _all.Count; i++)
        {
            var b = _all[i];
            if (b.Kind != BookmarkKind.SavedSearch
                || !BookmarkStore.TryDeserializeSearchPayload(b.SerializedSearchJson, out var payload)
                || payload is null)
            {
                continue;
            }

            var root = string.IsNullOrWhiteSpace(payload.RootPath) ? b.Path : payload.RootPath;
            if (string.Equals(NormalizePathKey(root), key, StringComparison.Ordinal)
                && string.Equals(payload.RawQuery, rawQuery, StringComparison.Ordinal)
                && payload.IsContentMode == spec.IsContentMode)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool MatchesFilter(SavedBookmark bookmark, string filter)
    {
        if (bookmark.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || bookmark.Path.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (bookmark.Kind == BookmarkKind.SavedSearch
            && BookmarkStore.TryDeserializeSearchPayload(bookmark.SerializedSearchJson, out var payload)
            && payload is not null
            && payload.RawQuery.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string NormalizePathKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        if (FileSystemPath.IsComputerRoot(path))
        {
            return FileSystemPath.ComputerRootPath;
        }

        if (path == "/")
        {
            return "/";
        }

        if (path.Length == 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
        {
            return path;
        }

        return path.TrimEnd('/', '\\');
    }
}
