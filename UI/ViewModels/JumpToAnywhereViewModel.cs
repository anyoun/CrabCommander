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
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Internal;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.Themes;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public sealed record JumpHitViewModel(
    string Name,
    string ParentDisplayPath,
    string FullPath,
    bool IsDirectory,
    string Icon,
    string BadgeText,
    double FrecencyScore,
    int RankScore,
    IReadOnlyList<int> MatchedIndices);

/// <summary>
/// ViewModel for the resizable centered <c>Ctrl/Cmd+P</c> Jump to Anywhere overlay.
/// Combines scope-aware SQLite frecency (<see cref="JumpFrecencyStore"/>) with OS indexers
/// (setting <c>RespectIgnoreFiles = false</c> and applying <see cref="JumpNoiseFilter"/>).
/// </summary>
public sealed class JumpToAnywhereViewModel : ViewModelBase, IDisposable
{
    public const double DefaultWidth = 700;
    public const double DefaultHeight = 440;
    public const double MinWidth = 520;
    public const double MaxWidth = 1100;
    public const double MinHeight = 280;
    public const double MaxHeight = 720;

    private readonly Func<IFileProvider> _getFileProvider;
    private readonly JumpFrecencyStore _frecencyStore;
    private readonly SettingsService? _settingsService;
    private readonly string _serverKey;
    private readonly Func<PaneViewModel> _getActivePane;
    private readonly Func<PaneViewModel> _getOppositePane;
    private readonly Func<string, Task> _openFileDirectly;
    private readonly Func<string, Task<bool>>? _tryOpenFileDirectly;
    private readonly Func<string, Task<bool>>? _pathExistsAsync;
    private readonly Func<string, Task<bool>>? _customNavigateCheck;

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _openCts;
    private int _openGeneration;
    private bool _hasAppliedResults;
    private bool _userChangedScopeInCurrentOpen;
    private string _appliedQuery = string.Empty;
    private JumpScopeMode _appliedScope = JumpScopeMode.All;
    private PaneViewModel? _targetPane;
    private string _activeDirectory = string.Empty;
    private string _oppositeDirectory = string.Empty;
    private string _homeDirectory = string.Empty;
    private SearchCapabilities? _capabilities;
    private int _isActivating;
    private int _disposed;

    public JumpToAnywhereViewModel(
        Func<IFileProvider> getFileProvider,
        JumpFrecencyStore frecencyStore,
        SettingsService? settingsService,
        string serverKey,
        Func<PaneViewModel> getActivePane,
        Func<PaneViewModel> getOppositePane,
        Func<string, Task>? openFileDirectly = null,
        Func<string, Task<bool>>? pathExistsAsync = null,
        Func<string, Task<bool>>? customNavigateCheck = null,
        Func<string, Task<bool>>? tryOpenFileDirectly = null)
    {
        _getFileProvider = getFileProvider ?? throw new ArgumentNullException(nameof(getFileProvider));
        _frecencyStore = frecencyStore ?? throw new ArgumentNullException(nameof(frecencyStore));
        _settingsService = settingsService;
        _serverKey = string.IsNullOrWhiteSpace(serverKey) ? ServerScopeKey.Local : serverKey;
        _getActivePane = getActivePane ?? throw new ArgumentNullException(nameof(getActivePane));
        _getOppositePane = getOppositePane ?? throw new ArgumentNullException(nameof(getOppositePane));
        _openFileDirectly = openFileDirectly ?? (_ => Task.CompletedTask);
        _tryOpenFileDirectly = tryOpenFileDirectly;
        _pathExistsAsync = pathExistsAsync;
        _customNavigateCheck = customNavigateCheck;

        _overlayWidth = ClampWidth(settingsService?.Current.JumpOverlayWidth ?? DefaultWidth);
        _overlayHeight = ClampHeight(settingsService?.Current.JumpOverlayHeight ?? DefaultHeight);
    }

    public event EventHandler? BeforeOpen;

    public ObservableCollection<JumpHitViewModel> Items { get; } = [];

    public string ShortcutHintsText => OperatingSystem.IsMacOS()
        ? "↵ Jump   ·   Shift+↵ Open   ·   ⌘↵ Opposite pane   ·   ⌥↵ Search tab   ·   Tab Mode"
        : "↵ Jump   ·   Shift+↵ Open   ·   Ctrl+↵ Opposite pane   ·   Alt+↵ Search tab   ·   Tab Mode";

    private bool _isOpen;
    public bool IsOpen
    {
        get => _isOpen;
        private set => this.RaiseAndSetIfChanged(ref _isOpen, value);
    }

    private string _query = string.Empty;
    public string Query
    {
        get => _query;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_query, next, StringComparison.Ordinal))
            {
                return;
            }

            this.RaiseAndSetIfChanged(ref _query, next);
            if (IsOpen)
            {
                ScheduleSearch();
            }
        }
    }

    private JumpScopeMode _scopeMode = JumpScopeMode.All;
    public JumpScopeMode ScopeMode
    {
        get => _scopeMode;
        set
        {
            if (_scopeMode == value)
            {
                return;
            }

            _userChangedScopeInCurrentOpen = true;
            this.RaiseAndSetIfChanged(ref _scopeMode, value);
            RaiseModeProperties();
            if (IsOpen)
            {
                ScheduleSearch();
            }
        }
    }

    public bool IsAllMode => _scopeMode == JumpScopeMode.All;
    public bool IsFoldersMode => _scopeMode == JumpScopeMode.FoldersOnly;
    public bool IsThisFolderMode => _scopeMode == JumpScopeMode.ThisFolder;

    private int _selectedIndex = -1;
    public int SelectedIndex
    {
        get => _selectedIndex;
        set => this.RaiseAndSetIfChanged(ref _selectedIndex, value);
    }

    public JumpHitViewModel? SelectedItem =>
        _selectedIndex >= 0 && _selectedIndex < Items.Count ? Items[_selectedIndex] : null;

    private double _overlayWidth;
    public double OverlayWidth
    {
        get => _overlayWidth;
        private set => this.RaiseAndSetIfChanged(ref _overlayWidth, value);
    }

    private double _overlayHeight;
    public double OverlayHeight
    {
        get => _overlayHeight;
        private set => this.RaiseAndSetIfChanged(ref _overlayHeight, value);
    }

    private string _statusText = "Ready";
    public string StatusText
    {
        get => _statusText;
        private set => this.RaiseAndSetIfChanged(ref _statusText, value);
    }

    private bool _isSearching;
    public bool IsSearching
    {
        get => _isSearching;
        private set => this.RaiseAndSetIfChanged(ref _isSearching, value);
    }

    private string _toastText = string.Empty;
    public string ToastText
    {
        get => _toastText;
        private set
        {
            this.RaiseAndSetIfChanged(ref _toastText, value ?? string.Empty);
            this.RaisePropertyChanged(nameof(HasToast));
        }
    }

    public bool HasToast => !string.IsNullOrEmpty(_toastText);

    public void SetToast(string message) =>
        _ = RunOnUiThreadAsync(() => ToastText = message ?? string.Empty);

    public async Task OpenAsync(PaneViewModel? pane = null)
    {
        var generation = Interlocked.Increment(ref _openGeneration);
        CancelPendingSearch();
        var openCts = new CancellationTokenSource();
        var previousOpen = Interlocked.Exchange(ref _openCts, openCts);
        if (previousOpen is not null)
        {
            try { previousOpen.Cancel(); } catch (ObjectDisposedException) { } finally { previousOpen.Dispose(); }
        }

        var openToken = openCts.Token;

        await RunOnUiThreadAsync(() =>
        {
            if (generation != Volatile.Read(ref _openGeneration) || openToken.IsCancellationRequested)
            {
                return;
            }

            BeforeOpen?.Invoke(this, EventArgs.Empty);
            _targetPane = pane ?? _getActivePane();
            var opposite = _getOppositePane();
            _activeDirectory = _targetPane.CurrentPath ?? string.Empty;
            _oppositeDirectory = opposite.CurrentPath ?? string.Empty;
            ToastText = string.Empty;
            _query = string.Empty;
            this.RaisePropertyChanged(nameof(Query));
            Items.Clear();
            SelectedIndex = -1;
            _hasAppliedResults = false;
            _appliedQuery = string.Empty;
            _userChangedScopeInCurrentOpen = false;
            IsOpen = true;
            IsSearching = true;
            StatusText = "Loading...";
        }).ConfigureAwait(false);

        if (generation != Volatile.Read(ref _openGeneration) || openToken.IsCancellationRequested)
        {
            return;
        }

        var provider = _getFileProvider();
        try
        {
            _homeDirectory = await provider.GetHomePath(openToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (openToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            _homeDirectory = string.Empty;
        }

        if (generation != Volatile.Read(ref _openGeneration) || openToken.IsCancellationRequested)
        {
            return;
        }

        var backendMode = GetConfiguredBackendMode();
        try
        {
            _capabilities = await provider.GetSearchCapabilities(new SearchProbeOptions(
                CustomPlocatePath: _settingsService?.Current.CustomPlocatePath ?? string.Empty,
                CustomEverythingInstance: _settingsService?.Current.CustomEverythingInstance ?? string.Empty),
                openToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (openToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            _capabilities = SearchCapabilities.InternalOnlyDefault;
        }

        if (generation != Volatile.Read(ref _openGeneration) || openToken.IsCancellationRequested)
        {
            return;
        }

        // Auto-select This Folder when Auto backend mode has no OS index available.
        var initialMode = backendMode == SearchBackendMode.Auto && !(_capabilities?.IndexedSearch.IsAvailable ?? false)
            ? JumpScopeMode.ThisFolder
            : JumpScopeMode.All;

        CancellationToken initialSearchToken;
        await RunOnUiThreadAsync(() =>
        {
            if (generation != Volatile.Read(ref _openGeneration) || !IsOpen)
            {
                return;
            }

            if (!_userChangedScopeInCurrentOpen)
            {
                _scopeMode = initialMode;
                this.RaisePropertyChanged(nameof(ScopeMode));
                RaiseModeProperties();
            }
        }).ConfigureAwait(false);

        if (generation != Volatile.Read(ref _openGeneration) || openToken.IsCancellationRequested)
        {
            return;
        }

        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(openToken);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var prior = Interlocked.Exchange(ref _searchCts, linkedCts);
        if (prior is not null)
        {
            try { prior.Cancel(); } catch (ObjectDisposedException) { } finally { prior.Dispose(); }
        }

        initialSearchToken = linkedCts.Token;
        await RefreshResultsAsync(initialSearchToken).ConfigureAwait(false);
    }

    public void Close() => _ = CloseCoreAsync();

    private Task CloseCoreAsync()
    {
        var closeGeneration = Interlocked.Increment(ref _openGeneration);
        CancelOpenCts();
        CancelPendingSearch();
        return RunOnUiThreadAsync(() =>
        {
            if (closeGeneration != Volatile.Read(ref _openGeneration))
            {
                return;
            }

            IsOpen = false;
            IsSearching = false;
            ToastText = string.Empty;
        });
    }

    public void CycleMode()
    {
        ScopeMode = ScopeMode switch
        {
            JumpScopeMode.All => JumpScopeMode.FoldersOnly,
            JumpScopeMode.FoldersOnly => JumpScopeMode.ThisFolder,
            _ => JumpScopeMode.All,
        };
    }

    public void SetMode(JumpScopeMode mode) => ScopeMode = mode;

    public void MoveSelection(int delta)
    {
        if (Items.Count == 0)
        {
            SelectedIndex = -1;
            return;
        }

        var next = _selectedIndex < 0
            ? (delta >= 0 ? 0 : Items.Count - 1)
            : Math.Clamp(_selectedIndex + delta, 0, Items.Count - 1);
        SelectedIndex = next;
    }

    public void ApplyResize(double width, double height)
    {
        OverlayWidth = ClampWidth(width);
        OverlayHeight = ClampHeight(height);
    }

    public void CommitSize()
    {
        if (_settingsService is null)
        {
            return;
        }

        _settingsService.Current.JumpOverlayWidth = OverlayWidth;
        _settingsService.Current.JumpOverlayHeight = OverlayHeight;
        _settingsService.Save();
    }

    public async Task ActivateSelectedAsync(
        bool inOppositePane = false,
        bool openFileDirectly = false,
        bool openAsSearchTab = false)
    {
        if (Interlocked.CompareExchange(ref _isActivating, 1, 0) != 0)
        {
            return;
        }

        var openGen = Volatile.Read(ref _openGeneration);
        try
        {
            if (openAsSearchTab)
            {
                var pane = _targetPane ?? _getActivePane();
                var root = string.IsNullOrWhiteSpace(_activeDirectory) ? pane.CurrentPath : _activeDirectory;
                var spec = new PaneSearchSpec(root, Query.Trim(), IsContentMode: false);
                await CloseCoreAsync().ConfigureAwait(false);
                await pane.StartInlineSearchAsync(spec).ConfigureAwait(false);
                return;
            }

            // Flush pending debounced search before activating so Ctrl+P -> type -> Enter never picks stale rows.
            if (!_hasAppliedResults || !string.Equals(_appliedQuery, Query, StringComparison.Ordinal) || _appliedScope != ScopeMode)
            {
                CancelPendingSearch();
                await RefreshResultsAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (openGen != Volatile.Read(ref _openGeneration))
            {
                return;
            }

            var hit = SelectedItem;
            if (hit is null)
            {
                return;
            }

            bool exists;
            bool resolvedIsDir = hit.IsDirectory;
            if (_customNavigateCheck is not null)
            {
                exists = await _customNavigateCheck(hit.FullPath).ConfigureAwait(false);
            }
            else if (_pathExistsAsync is not null)
            {
                exists = await _pathExistsAsync(hit.FullPath).ConfigureAwait(false);
            }
            else
            {
                var resolved = await ResolveTargetViaProviderAsync(hit.FullPath, CancellationToken.None).ConfigureAwait(false);
                exists = resolved.Exists;
                resolvedIsDir = resolved.IsDirectory;
            }

            if (!IsOpen || openGen != Volatile.Read(ref _openGeneration))
            {
                return;
            }

            if (!exists)
            {
                await RunOnUiThreadAsync(() => PruneStaleHit(hit)).ConfigureAwait(false);
                return;
            }

            if (openFileDirectly && !resolvedIsDir)
            {
                bool opened;
                try
                {
                    if (_tryOpenFileDirectly is not null)
                    {
                        opened = await _tryOpenFileDirectly(hit.FullPath).ConfigureAwait(false);
                    }
                    else
                    {
                        await _openFileDirectly(hit.FullPath).ConfigureAwait(false);
                        opened = true;
                    }
                }
                catch (Exception ex)
                {
                    await RunOnUiThreadAsync(() => ToastText = $"Could not open file: {ex.Message}").ConfigureAwait(false);
                    return;
                }

                if (opened)
                {
                    _frecencyStore.RecordVisit(_serverKey, ScopeMode, _activeDirectory, hit.FullPath, isDirectory: resolvedIsDir);
                    await CloseCoreAsync().ConfigureAwait(false);
                }

                return;
            }

            _frecencyStore.RecordVisit(_serverKey, ScopeMode, _activeDirectory, hit.FullPath, isDirectory: resolvedIsDir);
            var destPane = inOppositePane ? _getOppositePane() : (_targetPane ?? _getActivePane());
            await CloseCoreAsync().ConfigureAwait(false);

            if (resolvedIsDir)
            {
                await destPane.NavigateAndSelectWithoutStealingFocusAsync(hit.FullPath, string.Empty, null).ConfigureAwait(false);
            }
            else
            {
                var parent = FileSystemPath.GetParentDirectory(hit.FullPath) ?? destPane.CurrentPath;
                await destPane.NavigateAndSelectWithoutStealingFocusAsync(parent, hit.FullPath, hit.Name).ConfigureAwait(false);
            }
        }
        finally
        {
            Volatile.Write(ref _isActivating, 0);
        }
    }

    internal async Task RefreshResultsAsync(CancellationToken cancellationToken)
    {
        await RunOnUiThreadAsync(() => IsSearching = true).ConfigureAwait(false);

        var noiseFilter = new JumpNoiseFilter(_settingsService?.Current.JumpHardIgnoreDirs);
        var trimmedQuery = Query.Trim();
        var rawQuery = Query;
        var scopeMode = ScopeMode;
        var backendMode = GetConfiguredBackendMode();
        var provider = _getFileProvider();
        var isLocalProvider = provider is LocalFileProvider;

        var isWindowsPaths = FileSystemPath.IsWindowsPath(_activeDirectory)
            || string.Equals(_capabilities?.HostOs, "windows", StringComparison.OrdinalIgnoreCase);
        var pathComparer = isWindowsPaths
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var frecencyRecords = _frecencyStore.GetEntries(_serverKey, scopeMode, _activeDirectory, limit: 200);
        var merged = new Dictionary<string, JumpHitViewModel>(pathComparer);

        var queryTokens = trimmedQuery.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var rec in frecencyRecords)
        {
            if (noiseFilter.IsIgnored(rec.TargetPath))
            {
                continue;
            }

            var name = FileSystemPath.GetFileName(rec.TargetPath);
            if (string.IsNullOrEmpty(name))
            {
                name = rec.TargetPath;
            }

            IReadOnlyList<int> matched = Array.Empty<int>();
            var score = (int)Math.Round(rec.Score * 100.0);
            if (queryTokens.Length > 0)
            {
                if (!TryMatchQueryTokens(queryTokens, name, rec.TargetPath, out var tokenScoreDelta, out var tokenMatched))
                {
                    continue;
                }

                matched = tokenMatched;
                score += tokenScoreDelta;
            }

            score += ComputeProximityBoost(rec.TargetPath);
            var isDir = rec.IsDirectory
                || scopeMode == JumpScopeMode.FoldersOnly
                || rec.TargetPath.EndsWith('/')
                || rec.TargetPath.EndsWith('\\')
                || (isLocalProvider && System.IO.Directory.Exists(rec.TargetPath));
            var parent = FileSystemPath.GetParentDirectory(rec.TargetPath) ?? string.Empty;
            merged[rec.TargetPath] = new JumpHitViewModel(
                name,
                parent,
                rec.TargetPath,
                isDir,
                ResolveHitIcon(name, isDir),
                $"★ {rec.VisitCount}",
                rec.Score,
                score,
                matched);
        }

        string engineLabel = "frecency";
        string? searchError = null;
        if (trimmedQuery.Length > 0)
        {
            var roots = scopeMode == JumpScopeMode.ThisFolder && !string.IsNullOrWhiteSpace(_activeDirectory)
                ? new[] { _activeDirectory }
                : Array.Empty<string>();

            var customToolPath = string.Equals(_capabilities?.HostOs, "linux", StringComparison.OrdinalIgnoreCase)
                ? (_settingsService?.Current.CustomPlocatePath ?? string.Empty)
                : string.Empty;

            var searchQuery = BuildSearchFilesQuery(
                trimmedQuery,
                roots,
                _activeDirectory,
                scopeMode,
                backendMode,
                _capabilities?.IndexedSearch.IsAvailable ?? false,
                noiseFilter,
                customToolPath,
                _settingsService?.Current.CustomEverythingInstance ?? string.Empty);

            try
            {
                await foreach (var batch in provider.SearchFiles(searchQuery, cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(batch.Progress.EngineUsed))
                    {
                        engineLabel = batch.Progress.EngineUsed;
                    }

                    foreach (var hit in batch.Hits)
                    {
                        var fullPath = hit.Entry.FullPath;
                        if (string.IsNullOrWhiteSpace(fullPath) || noiseFilter.IsIgnored(fullPath))
                        {
                            continue;
                        }

                        var isDir = hit.Entry.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory;
                        if (scopeMode == JumpScopeMode.FoldersOnly && !isDir)
                        {
                            continue;
                        }

                        var name = string.IsNullOrEmpty(hit.Entry.Name) ? FileSystemPath.GetFileName(fullPath) : hit.Entry.Name;
                        var rankScore = hit.RankScore;
                        var matchedIndices = hit.MatchedIndices;
                        if (matchedIndices.Count == 0 && trimmedQuery.Length > 0)
                        {
                            var (reScored, reMatched) = SearchRanker.Score(
                                fullPath,
                                name,
                                isDir,
                                searchQuery.Query,
                                searchQuery.NameTermGroups,
                                _activeDirectory);
                            if (reScored > rankScore)
                            {
                                rankScore = reScored;
                            }

                            matchedIndices = reMatched;
                        }

                        if (queryTokens.Length > 1)
                        {
                            var multiIndices = ComputeMultiTokenNameIndices(queryTokens, name);
                            if (multiIndices.Length > matchedIndices.Count)
                            {
                                matchedIndices = multiIndices;
                            }
                        }

                        var boost = ComputeProximityBoost(fullPath);
                        if (merged.TryGetValue(fullPath, out var existing))
                        {
                            merged[fullPath] = existing with
                            {
                                RankScore = Math.Max(existing.RankScore, rankScore + boost + (int)Math.Round(existing.FrecencyScore * 100.0)),
                                IsDirectory = isDir,
                                Icon = ResolveHitIcon(name, isDir),
                                MatchedIndices = existing.MatchedIndices.Count == 0 && matchedIndices.Count > 0
                                    ? matchedIndices
                                    : existing.MatchedIndices,
                            };
                        }
                        else
                        {
                            var parent = FileSystemPath.GetParentDirectory(fullPath) ?? string.Empty;
                            merged[fullPath] = new JumpHitViewModel(
                                name,
                                parent,
                                fullPath,
                                isDir,
                                ResolveHitIcon(name, isDir),
                                "index",
                                0,
                                rankScore + boost,
                                matchedIndices);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                await RunOnUiThreadAsync(() => IsSearching = false).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                searchError = ex.Message;
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            await RunOnUiThreadAsync(() => IsSearching = false).ConfigureAwait(false);
            return;
        }

        var ordered = merged.Values
            .OrderByDescending(h => h.RankScore)
            .ThenByDescending(h => h.FrecencyScore)
            .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();

        var modeLabel = scopeMode switch
        {
            JumpScopeMode.FoldersOnly => "Folders",
            JumpScopeMode.ThisFolder => "This Folder",
            _ => "All",
        };

        await RunOnUiThreadAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                IsSearching = false;
                return;
            }

            Items.Clear();
            foreach (var item in ordered)
            {
                Items.Add(item);
            }

            SelectedIndex = Items.Count > 0 ? 0 : -1;
            _hasAppliedResults = true;
            _appliedQuery = rawQuery;
            _appliedScope = scopeMode;
            IsSearching = false;

            StatusText = !string.IsNullOrWhiteSpace(searchError)
                ? $"{modeLabel} · Search error: {searchError}"
                : $"{modeLabel} ({engineLabel}) · {Items.Count} hit{(Items.Count == 1 ? "" : "s")} · Tab: Mode";
        }).ConfigureAwait(false);
    }

    private async Task<(bool Exists, bool IsDirectory)> ResolveTargetViaProviderAsync(
        string fullPath,
        CancellationToken cancellationToken)
    {
        var provider = _getFileProvider();
        try
        {
            var parent = FileSystemPath.GetParentDirectory(fullPath);
            if (!string.IsNullOrWhiteSpace(parent) && !string.Equals(parent, fullPath, StringComparison.Ordinal))
            {
                var listing = await provider.GetDirectoryListing(parent, cancellationToken).ConfigureAwait(false);
                var comparer = FileSystemPath.IsWindowsPath(fullPath) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var match = listing.Entries.FirstOrDefault(e => string.Equals(e.FullPath, fullPath, comparer));
                if (match is not null)
                {
                    return (true, match.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory);
                }

                return (false, false);
            }

            await provider.GetDirectoryListing(fullPath, cancellationToken).ConfigureAwait(false);
            return (true, true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (false, false);
        }
        catch
        {
            // Fallback for synthetic test providers without full GetDirectoryListing support: allow navigation attempt.
            return (true, false);
        }
    }

    private void PruneStaleHit(JumpHitViewModel hit)
    {
        _frecencyStore.RemoveTarget(_serverKey, hit.FullPath);
        var idx = Items.IndexOf(hit);
        if (idx >= 0)
        {
            Items.RemoveAt(idx);
            SelectedIndex = Items.Count == 0 ? -1 : Math.Min(idx, Items.Count - 1);
        }

        ToastText = $"Removed stale hit: {hit.Name}";
    }

    private int ComputeProximityBoost(string fullPath)
    {
        var boost = 0;
        if (!string.IsNullOrWhiteSpace(_activeDirectory) && FileSystemPath.IsSameOrDescendantPath(fullPath, _activeDirectory))
        {
            boost += 180;
        }
        else if (!string.IsNullOrWhiteSpace(_oppositeDirectory) && FileSystemPath.IsSameOrDescendantPath(fullPath, _oppositeDirectory))
        {
            boost += 90;
        }
        else if (!string.IsNullOrWhiteSpace(_homeDirectory) && FileSystemPath.IsSameOrDescendantPath(fullPath, _homeDirectory))
        {
            boost += 30;
        }

        return boost;
    }

    private SearchBackendMode GetConfiguredBackendMode() =>
        _settingsService is null ? SearchBackendMode.Auto : (SearchBackendMode)Math.Clamp(_settingsService.Current.IndexedSearchBackendMode, 0, 2);

    private void ScheduleSearch()
    {
        CancelPendingSearch();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var isLocalIndexed = _capabilities?.IndexedSearch.IsAvailable == true && _serverKey == ServerScopeKey.Local;
        var delayMs = isLocalIndexed
            ? SearchBenchmarkConstants.LocalIndexedDebounceMs
            : SearchBenchmarkConstants.RemoteOrInternalDebounceMs;

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    await RefreshResultsAsync(token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
            }
        });
    }

    private void CancelPendingSearch()
    {
        var prior = Interlocked.Exchange(ref _searchCts, null);
        if (prior is not null)
        {
            try
            {
                prior.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                prior.Dispose();
            }
        }
    }

    private void CancelOpenCts()
    {
        var prior = Interlocked.Exchange(ref _openCts, null);
        if (prior is not null)
        {
            try
            {
                prior.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                prior.Dispose();
            }
        }
    }

    private static string ResolveHitIcon(string name, bool isDir)
    {
        if (isDir)
        {
            return UiIcons.FolderOpen;
        }

        var category = FileTypes.FromExtension(Path.GetExtension(name));
        return FileIcons.Glyph(category);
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

    private void RaiseModeProperties()
    {
        this.RaisePropertyChanged(nameof(IsAllMode));
        this.RaisePropertyChanged(nameof(IsFoldersMode));
        this.RaisePropertyChanged(nameof(IsThisFolderMode));
    }

    internal static SearchFilesQuery BuildSearchFilesQuery(
        string trimmedQuery,
        IReadOnlyList<string> roots,
        string activeDirectoryHint,
        JumpScopeMode scopeMode,
        SearchBackendMode backendMode,
        bool indexedSearchAvailable,
        JumpNoiseFilter noiseFilter,
        string customToolPath = "",
        string customEverythingInstance = "")
    {
        var useExternalCompatibleMode = backendMode == SearchBackendMode.ExternalOnly
            || (backendMode != SearchBackendMode.InternalOnly && indexedSearchAvailable);

        var tokens = trimmedQuery.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hasWildcard = tokens.Any(t => t.Contains('*') || t.Contains('?'));
        var hasBracket = tokens.Any(t => t.Contains('['));

        PatternMatchMode matchMode;
        if (!useExternalCompatibleMode || (hasBracket && backendMode != SearchBackendMode.ExternalOnly))
        {
            matchMode = PatternMatchMode.Fuzzy;
        }
        else
        {
            matchMode = hasWildcard ? PatternMatchMode.Glob : PatternMatchMode.Substring;
        }

        string primaryQuery;
        IReadOnlyList<IReadOnlyList<string>> nameTermGroups;
        if (tokens.Length <= 1)
        {
            primaryQuery = tokens.Length == 1 ? tokens[0] : trimmedQuery;
            nameTermGroups = Array.Empty<IReadOnlyList<string>>();
        }
        else
        {
            primaryQuery = string.Empty;
            nameTermGroups = tokens.Select(t => (IReadOnlyList<string>)[t]).ToArray();
        }

        return new SearchFilesQuery
        {
            RootPaths = roots,
            ActiveDirectoryHint = activeDirectoryHint,
            Query = primaryQuery,
            NameTermGroups = nameTermGroups,
            MatchMode = matchMode,
            BackendMode = backendMode,
            Recursive = true,
            FoldersOnly = scopeMode == JumpScopeMode.FoldersOnly,
            RespectIgnoreFiles = false, // Jump uses JumpNoiseFilter instead of .gitignore.
            ExcludeGlobs = noiseFilter.ToExcludeGlobs(),
            MaxResults = SearchBenchmarkConstants.IndexedCandidateLimit,
            CustomToolPath = customToolPath,
            CustomEverythingInstance = customEverythingInstance,
        };
    }

    internal static bool TryMatchQueryTokens(
        IReadOnlyList<string> tokens,
        string name,
        string fullPath,
        out int scoreDelta,
        out int[] matchedIndices)
    {
        if (tokens.Count == 0)
        {
            scoreDelta = 0;
            matchedIndices = [];
            return true;
        }

        var delta = 0;
        SortedSet<int>? indicesSet = null;
        foreach (var token in tokens)
        {
            if (token.IndexOfAny(['*', '?']) >= 0)
            {
                if (FileSystemName.MatchesSimpleExpression(token, name, ignoreCase: true))
                {
                    delta += 200;
                    continue;
                }

                scoreDelta = 0;
                matchedIndices = [];
                return false;
            }

            if (FuzzyMatcher.TryMatch(token, name, out var nameIdx))
            {
                delta += 200;
                if (nameIdx.Count > 0)
                {
                    indicesSet ??= [];
                    foreach (var i in nameIdx)
                    {
                        indicesSet.Add(i);
                    }
                }
            }
            else if (FuzzyMatcher.TryMatch(token, fullPath, out _))
            {
                delta -= 40;
            }
            else
            {
                scoreDelta = 0;
                matchedIndices = [];
                return false;
            }
        }

        scoreDelta = delta;
        matchedIndices = indicesSet is { Count: > 0 } ? indicesSet.ToArray() : [];
        return true;
    }

    private static int[] ComputeMultiTokenNameIndices(IReadOnlyList<string> tokens, string name)
    {
        SortedSet<int>? indicesSet = null;
        foreach (var token in tokens)
        {
            if (token.IndexOfAny(['*', '?']) >= 0)
            {
                continue;
            }

            if (FuzzyMatcher.TryMatch(token, name, out var nameIdx) && nameIdx.Count > 0)
            {
                indicesSet ??= [];
                foreach (var i in nameIdx)
                {
                    indicesSet.Add(i);
                }
            }
        }

        return indicesSet is { Count: > 0 } ? indicesSet.ToArray() : [];
    }

    public static double ClampWidth(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, MinWidth, MaxWidth) : DefaultWidth;

    public static double ClampHeight(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, MinHeight, MaxHeight) : DefaultHeight;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _openGeneration);
        CancelOpenCts();
        CancelPendingSearch();
    }
}
