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
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.Preview;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views.Layouts;
using DynamicData.Binding;

namespace CrabCommander.UI.Views;

public class CustomFilesView : UserControl, IScrollable, IPaneSelectionController
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();

    public readonly static StyledProperty<ObservableCollectionExtended<FileViewModel>> ItemsSourceProperty =
        AvaloniaProperty.Register<CustomFilesView, ObservableCollectionExtended<FileViewModel>>(nameof(ItemsSource));

    public readonly static StyledProperty<PaneViewMode> ViewModeProperty =
        AvaloniaProperty.Register<CustomFilesView, PaneViewMode>(nameof(ViewMode), PaneViewMode.Details);

    public readonly static StyledProperty<int> ThumbnailSizeProperty =
        AvaloniaProperty.Register<CustomFilesView, int>(nameof(ThumbnailSize), PaneViewModeCodec.DefaultThumbnailSize);

    public readonly static DirectProperty<CustomFilesView, IQueryAdaptor<FileViewModel>> PickedItemsProperty =
        AvaloniaProperty.RegisterDirect<CustomFilesView, IQueryAdaptor<FileViewModel>>(
            nameof(PickedItems),
            o => o.PickedItems);

    public static readonly DirectProperty<CustomFilesView, IQueryAdaptor<FileViewModel>> MarkedItemsProperty =
        AvaloniaProperty.RegisterDirect<CustomFilesView, IQueryAdaptor<FileViewModel>>(
            nameof(MarkedItems),
            o => o.MarkedItems);

    public readonly static DirectProperty<CustomFilesView, FileViewModel?> CursorItemProperty =
        AvaloniaProperty.RegisterDirect<CustomFilesView, FileViewModel?>(
            nameof(CursorItem),
            o => o.CursorItem);

    public readonly static DirectProperty<CustomFilesView, bool> IsLoadingProperty =
        AvaloniaProperty.RegisterDirect<CustomFilesView, bool>(
            nameof(IsLoading),
            o => o.IsLoading,
            (o, v) => o.IsLoading = v);

    private readonly DetailsListLayout _detailsLayout = new();
    private readonly ThumbnailGridLayout _thumbnailsBelowLayout = new(overlayLabels: false);
    private readonly ThumbnailGridLayout _thumbnailsOverlayLayout = new(overlayLabels: true);

    private int _cursorIndex;
    private int _contextMenuRequestVersion;
    private FileViewModel? _cursorItem;
    private bool _scrollToCursorOnNextRender;
    private double? _pendingScrollOffsetY;
    private bool _hasPendingCollectionScrollUpdate;
    private int _collectionEpoch;

    private IScrollable? _scroller;
    private readonly HashSet<int> _selectedIndices = [];
    private char? _suppressedSelectionTextChar;
    private Dictionary<FileTypeCategory, IBrush> _iconBrushes = new();
    private IDisposable? _collectionSubscription;
    private KeyModifiers _keyModifiers;
    private FileViewTheme _currentTheme = FileViewTheme.Default;
    private bool _measuredWithFontManager;
    private IReadOnlyList<FileColumnDefinition> _columns = FileColumns.DefaultColumns;
    private IReadOnlyList<ResolvedFileColumn> _resolvedColumns = [];
    private double[]? _lastCellWidths;
    private ThumbnailGridLoader? _thumbnailLoader;
    private TopLevel? _attachedTopLevel;

    /// <summary>Effective row height in DIPs in Details mode, sized to fit the active font and icon without clipping.</summary>
    public int RowHeight => _rowHeight;

    /// <summary>Active view mode (<see cref="PaneViewMode.Details"/>, <see cref="PaneViewMode.Thumbnails"/>, or <see cref="PaneViewMode.ThumbnailsOverlay"/>).</summary>
    public PaneViewMode ViewMode
    {
        get => GetValue(ViewModeProperty);
        set => SetValue(ViewModeProperty, value);
    }

    /// <summary>Active thumbnail bucket size in DIPs (<c>64, 128, 256, 512</c>).</summary>
    public int ThumbnailSize
    {
        get => GetValue(ThumbnailSizeProperty);
        set => SetValue(ThumbnailSizeProperty, value);
    }

    /// <summary>Per-pane loader used by thumbnail grid layouts to fetch and cache decoded bitmaps.</summary>
    public ThumbnailGridLoader? ThumbnailLoader
    {
        get => _thumbnailLoader;
        set
        {
            if (ReferenceEquals(_thumbnailLoader, value))
            {
                return;
            }

            _thumbnailLoader = value;
            InvalidateVisual();
        }
    }

    /// <summary>Column definitions rendered by this file list in Details mode; defaults to Name, Size, Modified.</summary>
    public IReadOnlyList<FileColumnDefinition> Columns
    {
        get => _columns;
        set
        {
            _columns = value is { Count: > 0 } ? value : FileColumns.DefaultColumns;
            _lastCellWidths = null;
            UpdateResolvedColumns(Bounds.Width, cellWidths: null);
            InvalidateVisual();
        }
    }

    /// <summary>Resolved horizontal bounds for every active column, synchronized with the header bar.</summary>
    public IReadOnlyList<ResolvedFileColumn> ResolvedColumns => _resolvedColumns;

    /// <summary>Raised when resolved column widths or positions change.</summary>
    public event EventHandler? ColumnLayoutChanged;

    /// <summary>Raised when the user Ctrl/Cmd+scrolls in a thumbnail grid view (+1 zoom in, -1 zoom out).</summary>
    public event EventHandler<int>? ThumbnailZoomRequested;

    /// <summary>Raised whenever the set of explicitly marked row indices changes.</summary>
    public event EventHandler? MarkedSelectionChanged;

    public CustomFilesView()
    {
        Focusable = true;

        // Set default values directly to avoid triggering visual invalidation before attachment.
        SetValue(ItemsSourceProperty, new ObservableCollectionExtended<FileViewModel>());

        AddHandler(ScrollGestureEvent, OnScrollGesture);
        AddHandler(ScrollGestureEndedEvent, OnScrollGestureEnded);
        AddHandler(ContextRequestedEvent, OnContextRequested);
        AddHandler(ScrollGestureInertiaStartingEvent, OnScrollGestureInertiaStartingEnded);

        SetTheme(FileViewTheme.Default);

        PickedItems = new ItemsQueryAdaptor(GetPickedItems);
        MarkedItems = new ItemsQueryAdaptor(GetMarkedItems);
    }

    public ObservableCollectionExtended<FileViewModel> ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    private IFileListLayout ActiveLayout => ViewMode switch
    {
        PaneViewMode.Thumbnails => _thumbnailsBelowLayout,
        PaneViewMode.ThumbnailsOverlay => _thumbnailsOverlayLayout,
        _ => _detailsLayout,
    };

    private void AttachTopLevel(TopLevel? topLevel)
    {
        if (ReferenceEquals(_attachedTopLevel, topLevel))
        {
            return;
        }

        if (_attachedTopLevel is not null)
        {
            _attachedTopLevel.ScalingChanged -= OnTopLevelScalingChanged;
        }

        _attachedTopLevel = topLevel;
        if (_attachedTopLevel is not null)
        {
            _attachedTopLevel.ScalingChanged += OnTopLevelScalingChanged;
        }
    }

    private void OnTopLevelScalingChanged(object? sender, EventArgs e)
    {
        if (ViewMode.IsThumbnailMode())
        {
            InvalidateVisual();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ItemsSourceProperty)
        {
            _collectionSubscription?.Dispose();
            _collectionSubscription = null;

            if (change.NewValue is ObservableCollectionExtended<FileViewModel> newCollection)
            {
                // Subscribe so we detect in-place reloads (e.g. _files.Load()).
                newCollection.CollectionChanged += OnItemsSourceCollectionChanged;
                _collectionSubscription = System.Reactive.Disposables.Disposable.Create(() =>
                    newCollection.CollectionChanged -= OnItemsSourceCollectionChanged);
            }

            OnItemsCollectionReplaced();
        }
        else if (change.Property == ViewModeProperty || change.Property == ThumbnailSizeProperty)
        {
            OnLayoutModeOrSizeChanged();
        }
    }

    private void OnItemsSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnItemsCollectionReplaced();
    }

    private void OnLayoutModeOrSizeChanged()
    {
        var epoch = _collectionEpoch;
        InvalidateMeasure();
        InvalidateVisual();
        if (_hasPendingCollectionScrollUpdate || _pendingScrollOffsetY.HasValue)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (epoch != _collectionEpoch || _hasPendingCollectionScrollUpdate || _pendingScrollOffsetY.HasValue)
            {
                return;
            }

            var scrollViewer = this.FindAncestorOfType<ScrollViewer>();
            if (scrollViewer is not null)
            {
                scrollViewer.InvalidateMeasure();
                scrollViewer.InvalidateArrange();
                scrollViewer.UpdateLayout();
            }

            EnsureCursorVisible();
        }, DispatcherPriority.Render);
    }

    /// <summary>
    /// Called when the items collection is replaced or its contents change.
    /// Resets cursor, invalidates layout, and scrolls to top.
    /// </summary>
    private void OnItemsCollectionReplaced()
    {
        var epoch = ++_collectionEpoch;
        _cursorIndex = 0;
        ClearSelectedIndices();
        _scrollToCursorOnNextRender = false;
        _pendingScrollOffsetY = null;
        _hasPendingCollectionScrollUpdate = true;

        InvalidateMeasure();
        InvalidateVisual();
        UpdateCursorItem();

        // Defer the scroll-viewer update to after this layout pass so
        // the ScrollViewer has already picked up our new DesiredSize.
        Dispatcher.UIThread.Post(() =>
        {
            if (epoch != _collectionEpoch)
            {
                return;
            }

            _hasPendingCollectionScrollUpdate = false;
            var scrollViewer = this.FindAncestorOfType<ScrollViewer>();
            if (scrollViewer != null)
            {
                scrollViewer.InvalidateMeasure();
                scrollViewer.InvalidateArrange();
                if (_pendingScrollOffsetY is double targetY)
                {
                    ApplyPendingScrollOffset(scrollViewer, targetY);
                }
                else if (_scrollToCursorOnNextRender)
                {
                    _scrollToCursorOnNextRender = false;
                    scrollViewer.UpdateLayout();
                    EnsureCursorVisible();
                }
                else
                {
                    scrollViewer.Offset = new Vector(0, 0);
                }
            }
            else
            {
                _pendingScrollOffsetY = null;
                _scrollToCursorOnNextRender = false;
            }
        }, DispatcherPriority.Render);
    }

    private void ApplyPendingScrollOffset(ScrollViewer scrollViewer, double targetY)
    {
        var ensureVisible = _scrollToCursorOnNextRender;
        _pendingScrollOffsetY = null;
        _scrollToCursorOnNextRender = false;
        scrollViewer.UpdateLayout();
        var maxOffsetY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        var clampedY = Math.Clamp(targetY, 0, maxOffsetY);
        scrollViewer.Offset = new Vector(0, clampedY);
        if (ensureVisible)
        {
            EnsureCursorVisible();
        }
    }

    /// <summary>Moves the cursor to <paramref name="item"/>, clears multi-selection, and scrolls it into view.</summary>
    public bool TrySelectItem(FileViewModel item)
    {
        var index = ItemsSource?.IndexOf(item) ?? -1;
        if (index < 0)
        {
            return false;
        }

        _cursorIndex = index;
        ClearSelectedIndices();
        _scrollToCursorOnNextRender = true;
        UpdateCursorItem();
        InvalidateVisual();
        EnsureCursorVisible();
        return true;
    }

    public double GetScrollOffsetY()
    {
        var offsetY = this.FindAncestorOfType<ScrollViewer>()?.Offset.Y ?? 0;
        return double.IsFinite(offsetY) && offsetY >= 0 ? offsetY : 0;
    }

    public bool RestoreViewState(
        FileViewModel? cursorItem,
        IReadOnlyCollection<FileViewModel>? markedItems,
        double? scrollOffsetY,
        bool ensureCursorVisible = true)
    {
        var items = ItemsSource;
        var cursorFound = false;
        if (cursorItem is not null && items is not null)
        {
            var index = items.IndexOf(cursorItem);
            if (index >= 0)
            {
                _cursorIndex = index;
                cursorFound = true;
            }
        }

        var targetSelected = new HashSet<int>();
        if (markedItems is { Count: > 0 } && items is not null && items.Count > 0)
        {
            var markedSet = new HashSet<FileViewModel>(markedItems, ReferenceEqualityComparer.Instance);
            for (var i = 0; i < items.Count; i++)
            {
                if (IsMarkableIndex(i) && markedSet.Contains(items[i]))
                {
                    targetSelected.Add(i);
                }
            }
        }

        var markedChanged = !_selectedIndices.SetEquals(targetSelected);
        if (markedChanged)
        {
            _selectedIndices.Clear();
            foreach (var idx in targetSelected)
            {
                _selectedIndices.Add(idx);
            }

            NotifyMarkedSelectionChanged();
        }

        var requestedScrollOffsetY = scrollOffsetY is double raw && double.IsFinite(raw) && raw >= 0
            ? raw
            : (double?)null;
        var requestedEnsureVisible = cursorFound && (ensureCursorVisible || requestedScrollOffsetY is null);

        _pendingScrollOffsetY = requestedScrollOffsetY;
        _scrollToCursorOnNextRender = requestedEnsureVisible;

        UpdateCursorItem();
        InvalidateVisual();

        if (!_hasPendingCollectionScrollUpdate)
        {
            if (requestedScrollOffsetY is double targetY)
            {
                var scrollViewer = this.FindAncestorOfType<ScrollViewer>();
                if (scrollViewer is not null)
                {
                    scrollViewer.InvalidateMeasure();
                    scrollViewer.InvalidateArrange();
                    ApplyPendingScrollOffset(scrollViewer, targetY);
                }
                else
                {
                    _pendingScrollOffsetY = null;
                    _scrollToCursorOnNextRender = false;
                }
            }
            else
            {
                _pendingScrollOffsetY = null;
                _scrollToCursorOnNextRender = false;
                if (requestedEnsureVisible)
                {
                    EnsureCursorVisible();
                }
            }
        }

        return cursorFound || markedChanged || requestedScrollOffsetY.HasValue;
    }

    /// <summary>
    /// Moves the cursor to the first non-parent, non-match-line row matching <paramref name="fullPath"/>.
    /// </summary>
    public bool SelectItemByPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || ItemsSource is null || ItemsSource.Count == 0)
        {
            return false;
        }

        var comparison = FileSystemPath.IsWindowsPath(fullPath)
            ? StringComparison.OrdinalIgnoreCase
            : TransferPaths.Comparison;
        var normalizedTarget = TransferPaths.Normalize(fullPath);

        foreach (var item in ItemsSource)
        {
            if (item is ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
            {
                continue;
            }

            if (string.Equals(TransferPaths.Normalize(item.FullPath), normalizedTarget, comparison))
            {
                return TrySelectItem(item);
            }
        }

        return false;
    }

    private void ToggleSearchGroupPreservingSelection(
        PaneViewModel pane,
        SearchResultFileViewModel target,
        bool moveCursorToTarget)
    {
        var items = ItemsSource;
        var priorSelected = new HashSet<FileViewModel>(ReferenceEqualityComparer.Instance);
        if (items is not null)
        {
            foreach (var idx in _selectedIndices)
            {
                if (idx >= 0 && idx < items.Count)
                {
                    priorSelected.Add(items[idx]);
                }
            }
        }

        var priorCursor = moveCursorToTarget
            ? target
            : (items is not null && _cursorIndex >= 0 && _cursorIndex < items.Count ? items[_cursorIndex] : target);

        pane.ToggleSearchResultExpanded(target);

        var rebuilt = ItemsSource;
        _selectedIndices.Clear();
        var nextCursorIndex = -1;
        var targetIndex = -1;
        if (rebuilt is not null)
        {
            for (var i = 0; i < rebuilt.Count; i++)
            {
                var item = rebuilt[i];
                if (priorSelected.Contains(item))
                {
                    _selectedIndices.Add(i);
                }

                if (ReferenceEquals(item, priorCursor))
                {
                    nextCursorIndex = i;
                }

                if (ReferenceEquals(item, target))
                {
                    targetIndex = i;
                }
            }
        }

        if (nextCursorIndex >= 0)
        {
            _cursorIndex = nextCursorIndex;
        }
        else if (targetIndex >= 0)
        {
            _cursorIndex = targetIndex;
        }
        else if (rebuilt is { Count: > 0 })
        {
            _cursorIndex = Math.Clamp(_cursorIndex, 0, rebuilt.Count - 1);
        }
        else
        {
            _cursorIndex = 0;
        }

        _scrollToCursorOnNextRender = true;
        UpdateCursorItem();
        NotifyMarkedSelectionChanged();
        InvalidateVisual();
        EnsureCursorVisible();
    }

    private bool IsEditingPath => (DataContext as PaneViewModel)?.IsEditingPath == true;

    private bool IsMarkableIndex(int index) =>
        ItemsSource is not null
        && index >= 0
        && index < ItemsSource.Count
        && ItemsSource[index] is not (ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel);

    private IEnumerable<FileViewModel> GetPickedItems()
    {
        if (ItemsSource is null || _cursorIndex < 0 || _cursorIndex >= ItemsSource.Count)
        {
            // The list changed under the cursor; there is nothing to act on.
            return [];
        }

        if (_selectedIndices.Count == 0)
        {
            var cursor = ItemsSource[_cursorIndex];
            return cursor is SearchMatchLineFileViewModel matchLine
                ? [matchLine.ParentResult]
                : cursor is SearchMoreMatchesRowViewModel moreMatches
                    ? [moreMatches.ParentResult]
                    : [cursor];
        }

        return NormalizeActionableItems(GetOrderedSelectedItems());
    }

    private IEnumerable<FileViewModel> GetMarkedItems()
    {
        if (ItemsSource is null || _selectedIndices.Count == 0)
        {
            return [];
        }

        return NormalizeActionableItems(GetOrderedSelectedItems());
    }

    private static IEnumerable<FileViewModel> NormalizeActionableItems(IEnumerable<FileViewModel> rawItems)
    {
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
                yield return resolved;
            }
        }
    }

    private IEnumerable<FileViewModel> GetOrderedSelectedItems()
    {
        var items = ItemsSource;
        if (items is null || items.Count == 0 || _selectedIndices.Count == 0)
        {
            yield break;
        }

        if (_selectedIndices.Count > 256)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (_selectedIndices.Contains(i))
                {
                    yield return items[i];
                }
            }
            yield break;
        }

        var sorted = new List<int>(_selectedIndices.Count);
        foreach (var idx in _selectedIndices)
        {
            if (idx >= 0 && idx < items.Count)
            {
                sorted.Add(idx);
            }
        }
        sorted.Sort();

        foreach (var idx in sorted)
        {
            yield return items[idx];
        }
    }

    public void SelectAll()
    {
        if (ItemsSource is null || ItemsSource.Count == 0)
        {
            return;
        }

        _selectedIndices.EnsureCapacity(ItemsSource.Count);
        var changed = false;
        for (var i = 0; i < ItemsSource.Count; i++)
        {
            if (ItemsSource[i] is not (ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
                && _selectedIndices.Add(i))
            {
                changed = true;
            }
        }

        if (changed)
        {
            NotifyMarkedSelectionChanged();
            InvalidateVisual();
        }
    }

    public void DeselectAll()
    {
        if (_selectedIndices.Count == 0)
        {
            return;
        }

        _selectedIndices.Clear();
        NotifyMarkedSelectionChanged();
        InvalidateVisual();
    }

    public void InvertSelection()
    {
        if (ItemsSource is null || ItemsSource.Count == 0)
        {
            return;
        }

        _selectedIndices.EnsureCapacity(ItemsSource.Count);
        var changed = false;
        for (var i = 0; i < ItemsSource.Count; i++)
        {
            if (ItemsSource[i] is ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
            {
                if (_selectedIndices.Remove(i))
                {
                    changed = true;
                }
                continue;
            }

            if (!_selectedIndices.Remove(i))
            {
                _selectedIndices.Add(i);
            }
            changed = true;
        }

        if (changed)
        {
            NotifyMarkedSelectionChanged();
            InvalidateVisual();
        }
    }

    public void SelectByPattern(WildcardPatternOptions options)
    {
        if (ItemsSource is null || ItemsSource.Count == 0 || !WildcardMatcher.HasValidPattern(options.Pattern))
        {
            return;
        }

        var changed = false;
        for (var i = 0; i < ItemsSource.Count; i++)
        {
            var item = ItemsSource[i];
            if (item is ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
            {
                continue;
            }

            if (!options.IncludeFolders && item.IsDirectory)
            {
                continue;
            }

            if (WildcardMatcher.IsMatch(options.Pattern, item.Name, options.CaseSensitive)
                && _selectedIndices.Add(i))
            {
                changed = true;
            }
        }

        if (changed)
        {
            NotifyMarkedSelectionChanged();
            InvalidateVisual();
        }
    }

    public void DeselectByPattern(WildcardPatternOptions options)
    {
        if (ItemsSource is null || ItemsSource.Count == 0 || _selectedIndices.Count == 0
            || !WildcardMatcher.HasValidPattern(options.Pattern))
        {
            return;
        }

        var changed = false;
        for (var i = 0; i < ItemsSource.Count; i++)
        {
            if (!_selectedIndices.Contains(i))
            {
                continue;
            }

            var item = ItemsSource[i];
            if (item is ParentDirectoryFileViewModel or SearchMatchLineFileViewModel or SearchMoreMatchesRowViewModel)
            {
                if (item is ParentDirectoryFileViewModel && _selectedIndices.Remove(i))
                {
                    changed = true;
                }
                continue;
            }

            if (!options.IncludeFolders && item.IsDirectory)
            {
                continue;
            }

            if (WildcardMatcher.IsMatch(options.Pattern, item.Name, options.CaseSensitive)
                && _selectedIndices.Remove(i))
            {
                changed = true;
            }
        }

        if (changed)
        {
            NotifyMarkedSelectionChanged();
            InvalidateVisual();
        }
    }

    public void SelectSameExtension()
    {
        if (ItemsSource is null || ItemsSource.Count == 0)
        {
            return;
        }

        var cursor = CursorItem;
        if (cursor is SearchMatchLineFileViewModel cursorMatchLine)
        {
            cursor = cursorMatchLine.ParentResult;
        }
        else if (cursor is SearchMoreMatchesRowViewModel cursorMoreMatches)
        {
            cursor = cursorMoreMatches.ParentResult;
        }

        if (cursor is null || cursor is ParentDirectoryFileViewModel)
        {
            return;
        }

        var changed = false;
        if (cursor.IsDirectory)
        {
            for (var i = 0; i < ItemsSource.Count; i++)
            {
                var item = ItemsSource[i];
                if (item is not ParentDirectoryFileViewModel
                    and not SearchMatchLineFileViewModel
                    and not SearchMoreMatchesRowViewModel
                    && item.IsDirectory
                    && _selectedIndices.Add(i))
                {
                    changed = true;
                }
            }
        }
        else
        {
            var targetExt = cursor.Extension;
            for (var i = 0; i < ItemsSource.Count; i++)
            {
                var item = ItemsSource[i];
                if (item is not ParentDirectoryFileViewModel
                    and not SearchMatchLineFileViewModel
                    and not SearchMoreMatchesRowViewModel
                    && !item.IsDirectory
                    && string.Equals(item.Extension, targetExt, StringComparison.OrdinalIgnoreCase)
                    && _selectedIndices.Add(i))
                {
                    changed = true;
                }
            }
        }

        if (changed)
        {
            NotifyMarkedSelectionChanged();
            InvalidateVisual();
        }
    }

    public void ToggleSelectionAndAdvance()
    {
        if (IsEditingPath || ItemsSource is null || _cursorIndex < 0 || _cursorIndex >= ItemsSource.Count)
        {
            return;
        }

        var changed = false;
        if (IsMarkableIndex(_cursorIndex))
        {
            if (!_selectedIndices.Remove(_cursorIndex))
            {
                _selectedIndices.Add(_cursorIndex);
            }
            changed = true;
        }
        else if (_selectedIndices.Remove(_cursorIndex))
        {
            changed = true;
        }

        if (changed)
        {
            NotifyMarkedSelectionChanged();
        }

        if (_cursorIndex < ItemsSource.Count - 1)
        {
            _cursorIndex += 1;
            EnsureCursorVisible();
            UpdateCursorItem();
        }

        InvalidateVisual();
    }

    private void ClearSelectedIndices()
    {
        if (_selectedIndices.Count == 0)
        {
            return;
        }

        _selectedIndices.Clear();
        NotifyMarkedSelectionChanged();
    }

    private void NotifyMarkedSelectionChanged() =>
        MarkedSelectionChanged?.Invoke(this, EventArgs.Empty);

    // Set of items that should be acted on for commands.
    // If the user has selected multiple items, this is the union of all selected items.
    // If there's no selection, this is the item at the cursor.
    public IQueryAdaptor<FileViewModel> PickedItems { get; }

    /// <summary>
    /// Set of items explicitly marked in the list (empty when nothing is marked, without cursor fallback).
    /// </summary>
    public IQueryAdaptor<FileViewModel> MarkedItems { get; }

    /// <summary>The item currently under the keyboard/mouse cursor, or null if the list is empty.</summary>
    public FileViewModel? CursorItem
    {
        get => _cursorItem;
        private set => SetAndRaise(CursorItemProperty, ref _cursorItem, value);
    }

    private void UpdateCursorItem()
    {
        FileViewModel? next = ItemsSource is not null && _cursorIndex >= 0 && _cursorIndex < ItemsSource.Count
            ? ItemsSource[_cursorIndex]
            : null;
        CursorItem = next;
    }

    public Size Extent => ActiveLayout.ComputeExtent(
        ItemsSource?.Count ?? 0,
        Bounds.Width > 0 ? Bounds.Width : Width,
        BuildPalette(),
        ThumbnailSize);

    public Vector Offset { get; set; } = new(0, 0);

    public Size Viewport => Bounds.Size;

    public bool CanHorizontallyScroll { get => false; }

    public bool CanVerticallyScroll { get => true; }

    private void OnScrollGestureInertiaStartingEnded(object? sender, ScrollGestureInertiaStartingEventArgs e)
    {
        Logger.Debug("OnScrollGestureInertiaStartingEnded");
    }

    private void OnScrollGestureEnded(object? sender, ScrollGestureEndedEventArgs e)
    {
        Logger.Debug("OnScrollGestureEnded");
    }

    private void OnScrollGesture(object? sender, ScrollGestureEventArgs e)
    {
        Logger.Debug("OnScrollGesture");
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _suppressedSelectionTextChar = null;
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachTopLevel(TopLevel.GetTopLevel(this));

        if (e.AttachmentPoint is IScrollable attachmentPoint)
        {
            _scroller = attachmentPoint;
        }

        // If SetTheme ran before Avalonia's font manager existed, re-measure now that real font
        // metrics are available.
        if (!_measuredWithFontManager && HasFontManager())
        {
            SetTheme(_currentTheme);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _suppressedSelectionTextChar = null;
        AttachTopLevel(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (ItemsSource == null)
        {
            return new Size(0, 0);
        }

        return ActiveLayout.Measure(ItemsSource.Count, availableSize, BuildPalette(), ThumbnailSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        UpdateResolvedColumns(arranged.Width, _lastCellWidths);
        return arranged;
    }

    public override sealed void Render(DrawingContext context)
    {
        if (_scroller == null)
        {
            Logger.Debug("Didn't find scroller parent");
            return;
        }

        if (ItemsSource == null)
        {
            Logger.Debug("Null ItemsSource.");
            return;
        }

        var fullBounds = new Rect(new Point(0, 0), Bounds.Size);
        var visibleBounds = new Rect(_scroller.Offset.X, _scroller.Offset.Y, _scroller.Viewport.Width,
            _scroller.Viewport.Height);
        var palette = BuildPalette();
        var renderScaling = _attachedTopLevel?.RenderScaling ?? TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

        var renderContext = new FileListRenderContext(
            ItemsSource,
            fullBounds,
            visibleBounds,
            _cursorIndex,
            IsRowSelected,
            item => (DataContext as PaneViewModel)?.GetMatchedIndices(item),
            palette,
            _columns,
            UpdateResolvedColumns,
            () => _resolvedColumns,
            _thumbnailLoader,
            ThumbnailSize,
            IsLoading,
            renderScaling,
            item => (DataContext as PaneViewModel)?.IsPathCut(item.FullPath) == true);

        ActiveLayout.Render(context, renderContext);
    }

    private FileListPalette BuildPalette() => new()
    {
        ActiveBackgroundBrush = _activeBackgroundBrush,
        InactiveBackgroundBrush = _inActiveBackgroundBrush,
        ActiveTextBrush = _activeTextBrush,
        InactiveTextBrush = _inactiveTextBrush,
        SelectedForegroundBrush = _selectedItemForegroundBrush,
        CursorBackgroundBrush = _cursorItemBackgroundBrush,
        CursorOutlinePen = _cursorOutlinePen,
        LoadingOverlayBrush = _isLoadingOverlayBrush,
        MatchHighlightBrush = _matchHighlightBrush,
        AccentBrush = _accentBrush,
        ThumbnailHairlineBrush = _thumbnailHairlineBrush,
        ThumbnailHairlinePen = _thumbnailHairlinePen,
        ThumbnailLoadingBrush = _thumbnailLoadingBrush,
        OverlayScrimBrush = _overlayScrimBrush,
        OverlayTextBrush = _overlayTextBrush,
        BadgeBackgroundBrush = _badgeBackgroundBrush,
        BadgeTextBrush = _badgeTextBrush,
        IconBrushes = _iconBrushes,
        TextTypeface = _textTypeface,
        BoldTextTypeface = _boldTextTypeface,
        FaTypeface = _faTypeface,
        FontSize = _fontSize,
        RowHeight = _rowHeight,
        ColumnPadding = _columnPadding,
        IsFocused = IsFocused,
    };

    private double HorizontalCellPadding => Math.Max(4.0, _columnPadding * 2.0);

    private void UpdateResolvedColumns(double availableWidth, double[]? cellWidths, bool deferEvent = false)
    {
        if (cellWidths is not null)
        {
            _lastCellWidths = cellWidths;
        }

        if (availableWidth <= 0 || double.IsNaN(availableWidth) || double.IsInfinity(availableWidth))
        {
            return;
        }

        var next = ComputeResolvedColumns(availableWidth, cellWidths ?? _lastCellWidths);
        if (!ColumnLayoutChangedSignificantly(_resolvedColumns, next))
        {
            return;
        }

        _resolvedColumns = next;
        if (deferEvent)
        {
            Dispatcher.UIThread.Post(() => ColumnLayoutChanged?.Invoke(this, EventArgs.Empty), DispatcherPriority.Render);
        }
        else
        {
            ColumnLayoutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private IReadOnlyList<ResolvedFileColumn> ComputeResolvedColumns(double availableWidth, double[]? cellWidths)
    {
        var columns = _columns.Count > 0 ? _columns : FileColumns.DefaultColumns;
        var count = columns.Count;
        var widths = new double[count];
        var cellPad = HorizontalCellPadding;
        const double sortIndicatorReserve = 14.0;
        var hasFontManager = HasFontManager();

        double totalFixedWidth = 0;
        var starIndices = new List<int>(1);

        for (var i = 0; i < count; i++)
        {
            var col = columns[i];
            if (col.IsStarSized)
            {
                starIndices.Add(i);
                continue;
            }

            var headerWidth = hasFontManager
                ? new FormattedText(col.Title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    _textTypeface, _fontSize, Brushes.Black).Width
                : col.Title.Length * _fontSize * 0.6;
            var contentWidth = cellWidths is not null && i < cellWidths.Length ? cellWidths[i] : 0;
            var desired = Math.Max(
                col.MinWidth,
                Math.Max(headerWidth + sortIndicatorReserve, contentWidth) + cellPad * 2);
            widths[i] = desired;
            totalFixedWidth += desired;
        }

        if (starIndices.Count > 0)
        {
            var minStarTotal = starIndices.Sum(i => columns[i].MinWidth);
            var maxAllowedFixed = Math.Max(0, availableWidth - minStarTotal);
            if (totalFixedWidth > maxAllowedFixed && totalFixedWidth > 0)
            {
                var scale = maxAllowedFixed / totalFixedWidth;
                totalFixedWidth = 0;
                for (var i = 0; i < count; i++)
                {
                    if (!columns[i].IsStarSized)
                    {
                        widths[i] *= scale;
                        totalFixedWidth += widths[i];
                    }
                }
            }

            var remaining = Math.Max(0, availableWidth - totalFixedWidth);
            var perStar = remaining / starIndices.Count;
            foreach (var idx in starIndices)
            {
                widths[idx] = perStar;
            }
        }
        else if (totalFixedWidth > 0 && Math.Abs(totalFixedWidth - availableWidth) > 0.5)
        {
            var scale = availableWidth / totalFixedWidth;
            for (var i = 0; i < count; i++)
            {
                widths[i] *= scale;
            }
        }

        var resolved = new ResolvedFileColumn[count];
        double x = 0;
        for (var i = 0; i < count; i++)
        {
            resolved[i] = new ResolvedFileColumn(columns[i], x, widths[i]);
            x += widths[i];
        }

        return resolved;
    }

    private static bool ColumnLayoutChangedSignificantly(
        IReadOnlyList<ResolvedFileColumn> previous,
        IReadOnlyList<ResolvedFileColumn> next)
    {
        if (previous.Count != next.Count)
        {
            return true;
        }

        for (var i = 0; i < previous.Count; i++)
        {
            if (!string.Equals(previous[i].Column.Id, next[i].Column.Id, StringComparison.Ordinal)
                || Math.Abs(previous[i].X - next[i].X) > 0.5
                || Math.Abs(previous[i].Width - next[i].Width) > 0.5)
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<NameRunLayout> LayoutNameRuns(
        string name,
        IReadOnlyList<int>? matchedIndices,
        double startX,
        Typeface typeface,
        double fontSize,
        IBrush brush) =>
        FileListRenderPrimitives.LayoutNameRuns(name, matchedIndices, startX, typeface, fontSize, brush);

    private bool IsRowSelected(int rowCount) => _selectedIndices.Contains(rowCount);

    /// <summary>
    /// Filters the list with what was typed. Any printable character typed at a focused pane goes
    /// into its filter while the pane keeps keyboard focus. Whitespace is left alone so Space keeps
    /// picking items, and chords (Ctrl/Alt/Meta + key) are left to window shortcuts.
    /// </summary>
    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);

        if (_suppressedSelectionTextChar is { } suppressed)
        {
            _suppressedSelectionTextChar = null;
            if (e.Text is { Length: 1 } && e.Text[0] == suppressed)
            {
                e.Handled = true;
                return;
            }
        }

        if (e.Text is not { Length: > 0 } text || !PaneViewModel.IsPrintableFilterText(text))
        {
            return;
        }

        if (ShouldIgnoreTextInputModifiers(_keyModifiers))
        {
            return;
        }

        if (DataContext is PaneViewModel pane && pane.HandleText(text))
        {
            e.Handled = true;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Ignores Ctrl/Alt/Meta shortcut chords, except AltGr (Control+Alt without Meta) which
    /// keyboard layouts use to enter printable characters such as '@' or '€'.
    /// </summary>
    public static bool ShouldIgnoreTextInputModifiers(KeyModifiers modifiers)
    {
        if ((modifiers & KeyModifiers.Meta) != 0)
        {
            return true;
        }

        var hasControl = (modifiers & KeyModifiers.Control) != 0;
        var hasAlt = (modifiers & KeyModifiers.Alt) != 0;
        return hasControl != hasAlt;
    }

    private void TrackModifiers(KeyEventArgs e)
    {
        _keyModifiers = e.KeyModifiers;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        TrackModifiers(e);
        _suppressedSelectionTextChar = null;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        TrackModifiers(e);

        if (!IsEditingPath && e.KeyModifiers == KeyModifiers.None)
        {
            switch (e.Key)
            {
                case Key.Multiply:
                    _suppressedSelectionTextChar = '*';
                    break;
                case Key.Add:
                    _suppressedSelectionTextChar = '+';
                    break;
                case Key.Subtract:
                    _suppressedSelectionTextChar = '-';
                    break;
                default:
                    _suppressedSelectionTextChar = null;
                    break;
            }
        }
        else
        {
            _suppressedSelectionTextChar = null;
        }

        // Let Alt/Ctrl/Meta navigation chords (e.g., Alt+Left Back, Alt+Right Forward) bubble up.
        if ((e.KeyModifiers & (KeyModifiers.Alt | KeyModifiers.Control | KeyModifiers.Meta)) == KeyModifiers.None)
        {
            if (e.KeyModifiers == KeyModifiers.None
                && ViewMode == PaneViewMode.Details
                && e.Key is Key.Left or Key.Right
                && ItemsSource is not null
                && _cursorIndex >= 0
                && _cursorIndex < ItemsSource.Count
                && DataContext is PaneViewModel groupPane
                && groupPane.IsInlineSearchMode)
            {
                var current = ItemsSource[_cursorIndex];
                if (current is SearchResultFileViewModel { IsGroupedContentRow: true } groupedResult)
                {
                    if ((e.Key == Key.Right && !groupedResult.IsExpanded)
                        || (e.Key == Key.Left && groupedResult.IsExpanded))
                    {
                        ToggleSearchGroupPreservingSelection(groupPane, groupedResult, moveCursorToTarget: false);
                    }

                    e.Handled = true;
                    return;
                }

                if (e.Key == Key.Left
                    && current is SearchMatchLineFileViewModel matchLine
                    && matchLine.ParentResult.IsGroupedContentRow)
                {
                    TrySelectItem(matchLine.ParentResult);
                    e.Handled = true;
                    return;
                }

                if (e.Key == Key.Left
                    && current is SearchMoreMatchesRowViewModel moreRow
                    && moreRow.ParentResult.IsGroupedContentRow)
                {
                    TrySelectItem(moreRow.ParentResult);
                    e.Handled = true;
                    return;
                }
            }

            var viewportW = Bounds.Width > 0 ? Bounds.Width : (_scroller?.Viewport.Width ?? 400);
            var viewportH = _scroller?.Viewport.Height ?? Bounds.Height;
            var nextCursor = ActiveLayout.MoveCursor(
                _cursorIndex,
                e.Key,
                ItemsSource?.Count ?? 0,
                viewportW,
                viewportH,
                BuildPalette(),
                ThumbnailSize);

            if (nextCursor.HasValue)
            {
                if (nextCursor.Value != _cursorIndex)
                {
                    if (e.KeyModifiers == KeyModifiers.Shift)
                    {
                        var prevCount = _selectedIndices.Count;
                        var lo = Math.Min(_cursorIndex, nextCursor.Value);
                        var hi = Math.Max(_cursorIndex, nextCursor.Value);
                        for (var idx = lo; idx <= hi; idx++)
                        {
                            if (IsMarkableIndex(idx))
                            {
                                _selectedIndices.Add(idx);
                            }
                        }
                        if (_selectedIndices.Count != prevCount)
                        {
                            NotifyMarkedSelectionChanged();
                        }
                    }

                    _cursorIndex = nextCursor.Value;
                    EnsureCursorVisible();
                    InvalidateVisual();
                }

                e.Handled = true;
                UpdateCursorItem();
                return;
            }
        }

        switch (e.Key)
        {
            case Key.Escape:
                if (DataContext is not PaneViewModel escapePane || !escapePane.HandleEscape())
                {
                    return;
                }

                _cursorIndex = 0;
                ClearSelectedIndices();
                e.Handled = true;
                InvalidateVisual();
                break;

            case Key.Enter:
                if (ItemsSource == null || _cursorIndex < 0 || _cursorIndex >= ItemsSource.Count)
                {
                    return;
                }

                var fileViewModel = ItemsSource[_cursorIndex];
                if (DataContext is PaneViewModel enterPane)
                {
                    if (!enterPane.HandleEnter())
                    {
                        return;
                    }
                }
                else
                {
                    fileViewModel.Activated?.Execute(fileViewModel);
                    if (PaneViewModel.ShouldNavigateDirectory(fileViewModel, canOpenLocally: true, OperatingSystem.IsMacOS()))
                    {
                        _cursorIndex = 0;
                        ClearSelectedIndices();
                    }
                }
                e.Handled = true;
                InvalidateVisual();
                break;

            case Key.Back:
                (DataContext as PaneViewModel)?.HandleBackspace();
                e.Handled = true;
                break;

            case Key.Space:
                if (ItemsSource == null || _cursorIndex < 0 || _cursorIndex >= ItemsSource.Count)
                {
                    return;
                }

                if (IsMarkableIndex(_cursorIndex))
                {
                    if (!_selectedIndices.Remove(_cursorIndex))
                    {
                        _selectedIndices.Add(_cursorIndex);
                    }
                    NotifyMarkedSelectionChanged();
                    InvalidateVisual();
                }
                else if (_selectedIndices.Remove(_cursorIndex))
                {
                    NotifyMarkedSelectionChanged();
                    InvalidateVisual();
                }

                e.Handled = true;
                break;

            case Key.Insert:
                if (e.KeyModifiers == KeyModifiers.None && !IsEditingPath)
                {
                    ToggleSelectionAndAdvance();
                    e.Handled = true;
                }
                return;

            default:
                return;
        }

        UpdateCursorItem();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (ViewMode.IsThumbnailMode()
            && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))
            && Math.Abs(e.Delta.Y) > 0.01)
        {
            ThumbnailZoomRequested?.Invoke(this, e.Delta.Y > 0 ? 1 : -1);
            e.Handled = true;
            return;
        }

        base.OnPointerWheelChanged(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        _suppressedSelectionTextChar = null;
        Logger.Debug($"OnPointerPressed {e.ClickCount}");

        Focus();
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            e.Handled = true;
            var hitRow = GetItemIndexUnderCursor(e.GetPosition(this));
            if (DataContext is PaneViewModel pane)
            {
                if (hitRow.HasValue &&
                    ItemsSource is not null &&
                    hitRow.Value >= 0 &&
                    hitRow.Value < ItemsSource.Count &&
                    ItemsSource[hitRow.Value] is not ParentDirectoryFileViewModel)
                {
                    if (!_selectedIndices.Contains(hitRow.Value))
                    {
                        ClearSelectedIndices();
                        _cursorIndex = hitRow.Value;
                        UpdateCursorItem();
                        InvalidateVisual();
                    }

                    _ = OpenItemContextMenuAsync(pane);
                    return;
                }

                _ = OpenEmptySpaceContextMenuAsync(pane);
            }
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        var pos = e.GetPosition(this);
        var row = GetItemIndexUnderCursor(pos);
        if (!row.HasValue)
        {
            return;
        }

        if (ViewMode == PaneViewMode.Details
            && e.KeyModifiers == KeyModifiers.None
            && ItemsSource is not null
            && row.Value >= 0
            && row.Value < ItemsSource.Count
            && ItemsSource[row.Value] is SearchResultFileViewModel { IsGroupedContentRow: true } groupedSr
            && DataContext is PaneViewModel pointerPane
            && pointerPane.IsInlineSearchMode)
        {
            if (_resolvedColumns.Count == 0)
            {
                var fallbackWidth = Bounds.Width > 0 ? Bounds.Width : (_scroller?.Viewport.Width ?? 400);
                UpdateResolvedColumns(fallbackWidth, _lastCellWidths);
            }

            if (DetailsListLayout.TryGetChevronBounds(row.Value, _resolvedColumns, _columns, _rowHeight, out var chevronBounds)
                && chevronBounds.Contains(pos))
            {
                ToggleSearchGroupPreservingSelection(pointerPane, groupedSr, moveCursorToTarget: true);
                return;
            }
        }

        if (e.ClickCount == 1)
        {
            var hasToggleModifier = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
            var hasShift = (e.KeyModifiers & KeyModifiers.Shift) != 0;

            if (hasToggleModifier && !hasShift)
            {
                _cursorIndex = row.Value;
                var changed = false;
                if (IsMarkableIndex(_cursorIndex))
                {
                    if (!_selectedIndices.Remove(_cursorIndex))
                    {
                        _selectedIndices.Add(_cursorIndex);
                    }
                    changed = true;
                }
                else
                {
                    changed = _selectedIndices.Remove(_cursorIndex);
                }

                if (changed)
                {
                    NotifyMarkedSelectionChanged();
                }

                InvalidateVisual();
            }
            else if (hasShift && !hasToggleModifier)
            {
                var lo = Math.Min(_cursorIndex, row.Value);
                var hi = Math.Max(_cursorIndex, row.Value);
                var changed = false;
                for (var idx = lo; idx <= hi; idx++)
                {
                    if (IsMarkableIndex(idx) && _selectedIndices.Add(idx))
                    {
                        changed = true;
                    }
                }
                if (changed)
                {
                    NotifyMarkedSelectionChanged();
                }
                _cursorIndex = row.Value;
                InvalidateVisual();
            }
            else if (e.KeyModifiers == KeyModifiers.None)
            {
                _cursorIndex = row.Value;
                ClearSelectedIndices();
                InvalidateVisual();
            }
        }
        else if (e.ClickCount == 2)
        {
            if (ItemsSource == null || row.Value < 0 || row.Value >= ItemsSource.Count)
            {
                return;
            }

            _cursorIndex = row.Value;
            ClearSelectedIndices();
            UpdateCursorItem();

            var fileViewModel = ItemsSource[_cursorIndex];
            fileViewModel.Activated?.Execute(fileViewModel);

            Focus();
            InvalidateVisual();
        }

        UpdateCursorItem();
    }

    private int? GetItemIndexUnderCursor(Point p)
    {
        if (ItemsSource is null || ItemsSource.Count == 0)
        {
            return null;
        }

        var viewportW = Bounds.Width > 0 ? Bounds.Width : (_scroller?.Viewport.Width ?? 400);
        return ActiveLayout.HitTest(p, ItemsSource.Count, viewportW, BuildPalette(), ThumbnailSize);
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(this, out _))
        {
            e.Handled = true;
            return;
        }

        if (DataContext is not PaneViewModel pane)
        {
            return;
        }

        e.Handled = true;
        var hasActionableSelection = _selectedIndices.Count > 0 ||
            (ItemsSource is not null &&
             _cursorIndex >= 0 &&
             _cursorIndex < ItemsSource.Count &&
             ItemsSource[_cursorIndex] is not ParentDirectoryFileViewModel);

        if (hasActionableSelection)
        {
            _ = OpenItemContextMenuAsync(pane);
        }
        else
        {
            _ = OpenEmptySpaceContextMenuAsync(pane);
        }
    }

    private async System.Threading.Tasks.Task OpenItemContextMenuAsync(PaneViewModel pane)
    {
        var version = ++_contextMenuRequestVersion;
        try
        {
            var hasClipboard = await pane.HasClipboardFilesAsync();
            if (version != _contextMenuRequestVersion ||
                !this.IsAttachedToVisualTree() ||
                !IsEffectivelyVisible ||
                !ReferenceEquals(DataContext, pane))
            {
                return;
            }

            OpenContextMenu(pane.BuildItemContextMenuSpecs(hasClipboard));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to open item context menu: {ex.Message}");
        }
    }

    private async System.Threading.Tasks.Task OpenEmptySpaceContextMenuAsync(PaneViewModel pane)
    {
        var version = ++_contextMenuRequestVersion;
        try
        {
            var hasClipboard = await pane.HasClipboardFilesAsync();
            if (version != _contextMenuRequestVersion ||
                !this.IsAttachedToVisualTree() ||
                !IsEffectivelyVisible ||
                !ReferenceEquals(DataContext, pane))
            {
                return;
            }

            var main = this.FindAncestorOfType<MainView>()?.DataContext as MainViewModel;
            var isCompactSupported = main?.IsCompactMenuBarSupported ?? !OperatingSystem.IsMacOS();
            var showMenuBar = main?.ShowMenuBar ?? true;
            OpenContextMenu(pane.BuildEmptySpaceContextMenuSpecs(hasClipboard, isCompactSupported, showMenuBar));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to open empty pane context menu: {ex.Message}");
        }
    }

    private void OpenContextMenu(IReadOnlyList<MenuItemSpec> specs) =>
        MenuBarBuilder.OpenTransientContextMenu(this, specs);

    private bool IsLoading
    {
        get;
        set
        {
            SetAndRaise(IsLoadingProperty, ref field, value);
            InvalidateVisual();
        }
    }

    private static readonly FontFamily BundledNunito = new("avares://UI/Assets/Fonts#Nunito");
    private static readonly FontFamily BundledFiraCode = new("avares://UI/Assets/Fonts#Fira Code");
    private const double DefaultFontSize = 12;
    private const int RowVerticalPadding = 2;

    /// <summary>
    /// Resolves a theme's font family name. Bundled fonts (<c>Nunito</c>, <c>Fira Code</c>) map to
    /// their embedded <c>avares://</c> assets so all platforms render the same glyphs; legacy themes
    /// naming <c>Nunito Sans</c> fall back to bundled <c>Nunito</c> when <c>Nunito Sans</c> is not
    /// installed on the host.
    /// </summary>
    public static FontFamily ResolveFontFamily(string? fontFamily)
    {
        if (string.IsNullOrWhiteSpace(fontFamily))
        {
            return BundledNunito;
        }

        var trimmed = fontFamily.Trim();
        if (trimmed.Equals("Nunito", StringComparison.OrdinalIgnoreCase))
        {
            return BundledNunito;
        }

        if (trimmed.Equals("Fira Code", StringComparison.OrdinalIgnoreCase))
        {
            return BundledFiraCode;
        }

        if (trimmed.Equals("Nunito Sans", StringComparison.OrdinalIgnoreCase)
            && !IsSystemFontInstalled("Nunito Sans"))
        {
            return BundledNunito;
        }

        return FontFamily.Parse(trimmed);
    }

    private static bool HasFontManager()
    {
        if (Application.Current is null)
        {
            return false;
        }

        try
        {
            _ = FontManager.Current;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsSystemFontInstalled(string familyName)
    {
        if (!HasFontManager())
        {
            return false;
        }

        return FontManager.Current.SystemFonts.Any(
            f => f.Name.Equals(familyName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Measures the selected text and icon fonts at <paramref name="fontSize"/> and returns a row
    /// height tall enough to fit ascenders, descenders, and icons without clipping, while honoring
    /// <paramref name="minimumRowHeight"/> whenever a theme requests taller rows.
    /// </summary>
    public static int MeasureRowHeight(
        Typeface textTypeface,
        Typeface iconTypeface,
        double fontSize,
        int minimumRowHeight)
    {
        var effectiveSize = fontSize > 0 ? fontSize : DefaultFontSize;
        var floor = Math.Max(0, minimumRowHeight);

        if (!HasFontManager())
        {
            return Math.Max(floor, (int)Math.Ceiling(effectiveSize * 1.4) + RowVerticalPadding);
        }

        var sampleText = new FormattedText(
            "AgjpqyÉ|09",
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            textTypeface,
            effectiveSize,
            Brushes.Black);
        var sampleIcon = new FormattedText(
            FileIcons.Folder,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            iconTypeface,
            effectiveSize,
            Brushes.Black);

        var textHeight = sampleText.Height + Math.Max(0, sampleText.OverhangAfter);
        var iconHeight = sampleIcon.Height + Math.Max(0, sampleIcon.OverhangAfter);
        var measured = (int)Math.Ceiling(Math.Max(textHeight, iconHeight)) + RowVerticalPadding;

        return Math.Max(floor, measured);
    }

    public void SetTheme(FileViewTheme theme)
    {
        _currentTheme = theme;
        _activeBackgroundBrush = Brush.Parse(theme.ActiveBackground).ToImmutable();
        _inActiveBackgroundBrush = Brush.Parse(theme.InactiveBackground).ToImmutable();
        _activeTextBrush = Brush.Parse(theme.ActiveForeground).ToImmutable();
        _inactiveTextBrush = Brush.Parse(theme.InactiveForeground).ToImmutable();
        _selectedItemForegroundBrush = Brush.Parse(theme.SelectedForeground).ToImmutable();
        _cursorItemBackgroundBrush = Brush.Parse(theme.CursorBackground).ToImmutable();

        var isLoadingColor = Color.Parse(theme.IsLoadingOverlay);
        _isLoadingOverlayBrush = new SolidColorBrush(isLoadingColor).ToImmutable();

        _matchHighlightBrush = Brush.Parse(theme.MatchHighlight).ToImmutable();

        var outlineColor = Color.TryParse(theme.CursorOutline, out var parsedOutline) ? parsedOutline : Colors.DodgerBlue;
        _accentBrush = new SolidColorBrush(outlineColor).ToImmutable();

        var fgColor = Color.TryParse(theme.ActiveForeground, out var parsedFg) ? parsedFg : Colors.Black;
        var hairlineColor = Color.FromArgb(40, fgColor.R, fgColor.G, fgColor.B);
        _thumbnailHairlineBrush = new SolidColorBrush(hairlineColor).ToImmutable();
        _thumbnailHairlinePen = new Pen(_thumbnailHairlineBrush, 1).ToImmutable();

        var loadingTileColor = Color.FromArgb(20, fgColor.R, fgColor.G, fgColor.B);
        _thumbnailLoadingBrush = new SolidColorBrush(loadingTileColor).ToImmutable();

        // The per-category icon colours. A theme file without an Icons section keeps the shipped
        // defaults, and a category the palette does not name keeps the row's text colour.
        _iconBrushes = new Dictionary<FileTypeCategory, IBrush>();
        foreach (var (name, colour) in FileIcons.PaletteOf(theme))
        {
            if (Enum.TryParse<FileTypeCategory>(name, ignoreCase: true, out var category)
                && Color.TryParse(colour, out var parsed))
            {
                _iconBrushes[category] = new SolidColorBrush(parsed).ToImmutable();
            }
        }

        _cursorOutlinePen = new Pen(Brush.Parse(theme.CursorOutline).ToImmutable(), 1, DashStyle.Dash, PenLineCap.Flat, PenLineJoin.Round).ToImmutable();

        _fontSize = theme.FontSize > 0 ? theme.FontSize : DefaultFontSize;
        var resolvedFont = ResolveFontFamily(theme.FontFamily);
        _textTypeface = new Typeface(resolvedFont, FontStyle, FontWeight, FontStretch);
        _boldTextTypeface = new Typeface(resolvedFont, FontStyle, FontWeight.SemiBold, FontStretch);

        var fontAwesome = new FontFamily(new Uri("avares://UI/Assets/Fonts"),
            "avares://UI/Assets/Fonts/fa-solid-900.ttf#Font Awesome 6 Free Solid");
        _faTypeface = new Typeface(fontAwesome, FontStyle, FontWeight, FontStretch);

        _measuredWithFontManager = HasFontManager();
        _rowHeight = MeasureRowHeight(_textTypeface, _faTypeface, _fontSize, theme.RowHeight);
        _columnPadding = theme.ColumnPadding;
        _lastCellWidths = null;
        UpdateResolvedColumns(Bounds.Width, cellWidths: null);

        InvalidateMeasure();
        InvalidateVisual();
        UpdateCursorItem();
    }

    internal Rect GetItemBounds(int index)
    {
        if (ItemsSource is null || index < 0 || index >= ItemsSource.Count)
        {
            return default;
        }

        var viewportW = Bounds.Width > 0 ? Bounds.Width : (this.FindAncestorOfType<ScrollViewer>()?.Viewport.Width ?? 0);
        return ActiveLayout.GetItemBounds(index, ItemsSource.Count, viewportW, BuildPalette(), ThumbnailSize);
    }

    /// <summary>
    /// Adjusts the parent ScrollViewer so the cursor item is fully visible.
    /// </summary>
    private void EnsureCursorVisible()
    {
        var scrollViewer = this.FindAncestorOfType<ScrollViewer>();
        if (scrollViewer == null || ItemsSource is null || _cursorIndex < 0 || _cursorIndex >= ItemsSource.Count)
        {
            return;
        }

        var itemBounds = GetItemBounds(_cursorIndex);
        if (itemBounds.Height <= 0)
        {
            return;
        }

        if (itemBounds.Top < scrollViewer.Offset.Y)
        {
            scrollViewer.Offset = new Vector(scrollViewer.Offset.X, itemBounds.Top);
        }
        else if (itemBounds.Bottom > scrollViewer.Offset.Y + scrollViewer.Viewport.Height)
        {
            scrollViewer.Offset = new Vector(
                scrollViewer.Offset.X,
                Math.Max(0, itemBounds.Bottom - scrollViewer.Viewport.Height));
        }
    }

    #region Styling

    private int _rowHeight = 15;
    private double _fontSize = DefaultFontSize;
    private int _columnPadding = 2;

    private IBrush _activeTextBrush = Brushes.Black;
    private IBrush _inactiveTextBrush = Brushes.DimGray;
    private IBrush _activeBackgroundBrush = Brushes.White;
    private IBrush _inActiveBackgroundBrush = Brushes.LightGray;
    private IPen _cursorOutlinePen = new Pen(Brushes.Black, 1, DashStyle.Dash, PenLineCap.Flat, PenLineJoin.Round);
    private IBrush _cursorItemBackgroundBrush = Brushes.DeepSkyBlue;
    private IBrush _selectedItemForegroundBrush = Brushes.Red;
    private IBrush _isLoadingOverlayBrush = new SolidColorBrush(Colors.Pink, .3);
    private IBrush _matchHighlightBrush = new SolidColorBrush(Colors.Gold, .4);
    private IBrush _accentBrush = new SolidColorBrush(Color.Parse("#005A8D"));
    private IBrush _thumbnailHairlineBrush = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));
    private IPen _thumbnailHairlinePen = new Pen(new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)), 1);
    private IBrush _thumbnailLoadingBrush = new SolidColorBrush(Color.FromArgb(20, 128, 128, 128));
    private IBrush _overlayScrimBrush = new SolidColorBrush(Color.FromArgb(200, 16, 20, 28));
    private IBrush _overlayTextBrush = Brushes.White;
    private IBrush _badgeBackgroundBrush = new SolidColorBrush(Color.FromArgb(216, 15, 23, 42));
    private IBrush _badgeTextBrush = Brushes.White;

    private Typeface _textTypeface;
    private Typeface _boldTextTypeface;
    private Typeface _faTypeface;

    #endregion

    private class ItemsQueryAdaptor(Func<IEnumerable<FileViewModel>> getItems) : IQueryAdaptor<FileViewModel>
    {
        public IEnumerable<FileViewModel> GetItems() => getItems();
    }
}
