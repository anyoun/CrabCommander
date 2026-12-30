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
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Utils;
using FuzzySharp;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public sealed class DriveItemViewModel
{
    public DriveItemViewModel(DriveVolume volume, bool isCurrentDrive)
    {
        Volume = volume;
        IsComputerRoot = FileSystemPath.IsComputerRoot(volume.RootPath);
        Name = IsComputerRoot ? FileSystemPath.ComputerRootDisplayName : volume.Name;
        RootPath = IsComputerRoot ? FileSystemPath.ComputerRootPath : volume.RootPath;
        DriveType = IsComputerRoot
            ? "Virtual"
            : (string.IsNullOrWhiteSpace(volume.DriveType) ? "Volume" : volume.DriveType);
        IsReady = IsComputerRoot || volume.IsReady;
        IsCurrentDrive = isCurrentDrive;
        DriveLetter = IsComputerRoot ? null : ExtractDriveLetter(volume.RootPath);

        if (IsComputerRoot)
        {
            Label = FileSystemPath.ComputerRootDisplayName;
            DisplayLabel = FileSystemPath.ComputerRootDisplayName;
            Subtitle = "All drives";
            HasCapacity = false;
            UsedPercent = 0;
            SpaceSummary = string.Empty;
            return;
        }

        var trimmedLabel = (volume.Label ?? string.Empty).Trim();
        var cleanLabel = string.Equals(trimmedLabel, volume.RootPath, StringComparison.Ordinal) ||
                         string.Equals(trimmedLabel, volume.Name, StringComparison.Ordinal) ||
                         (volume.RootPath != "/" && trimmedLabel == "/")
            ? string.Empty
            : trimmedLabel;
        Label = cleanLabel;

        DisplayLabel = !string.IsNullOrEmpty(cleanLabel) ? cleanLabel : volume.RootPath;
        Subtitle = HasLetterBadge
            ? DriveType
            : !string.IsNullOrEmpty(cleanLabel)
                ? $"{RootPath} · {DriveType}"
                : DriveType;

        HasCapacity = volume.TotalBytes is > 0 && volume.FreeBytes is >= 0;
        if (HasCapacity)
        {
            var total = volume.TotalBytes!.Value;
            var free = Math.Min(volume.FreeBytes!.Value, total);
            UsedPercent = Math.Clamp(100.0 * (total - free) / total, 0.0, 100.0);
            SpaceSummary = $"{DrivePickerViewModel.FormatBytes(free)} free / {DrivePickerViewModel.FormatBytes(total)}";
        }
        else
        {
            UsedPercent = 0;
            SpaceSummary = volume.IsReady ? string.Empty : "Not ready";
        }
    }

    public DriveVolume Volume { get; }

    public bool IsComputerRoot { get; }

    public string Name { get; }

    public string RootPath { get; }

    public string Label { get; }

    public string DisplayLabel { get; }

    public string Subtitle { get; }

    public string DriveType { get; }

    public bool IsReady { get; }

    public bool IsCurrentDrive { get; }

    public bool HasCapacity { get; }

    public string SpaceSummary { get; }

    public double UsedPercent { get; }

    public char? DriveLetter { get; }

    public bool HasLetterBadge => !IsComputerRoot && DriveLetter.HasValue;

    public bool ShowDriveIcon => IsComputerRoot || !HasLetterBadge;

    public string LetterBadge => HasLetterBadge && DriveLetter is { } letter ? $"{letter}:" : string.Empty;

    public bool IsRemovableIcon => !IsComputerRoot && ShowDriveIcon && string.Equals(DriveType, "Removable", StringComparison.OrdinalIgnoreCase);

    public bool IsNetworkIcon => !IsComputerRoot && ShowDriveIcon && string.Equals(DriveType, "Network", StringComparison.OrdinalIgnoreCase);

    public bool IsFixedIcon => IsComputerRoot || (ShowDriveIcon && !IsRemovableIcon && !IsNetworkIcon);

    private static char? ExtractDriveLetter(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || rootPath.Length < 2)
        {
            return null;
        }

        if (rootPath[1] == ':' && char.IsAsciiLetter(rootPath[0]))
        {
            return char.ToUpperInvariant(rootPath[0]);
        }

        return null;
    }
}

/// <summary>
/// Drive/volume selector overlay (<c>Alt+F1</c> left, <c>Alt+F2</c> right, or nav-bar button)
/// with Variation C fixed badge/icon chrome, fuzzy type-to-filter, per-server MRU ranking,
/// and single-click selection.
/// </summary>
public sealed class DrivePickerViewModel : ReactiveObject
{
    public const int MinimumScore = 50;
    private static readonly char[] WordSeparators = [' ', '/', '\\', '-', '_', ':', '.'];

    private readonly Func<IFileProvider> _getFileProvider;
    private readonly DriveHistoryStore _historyStore;
    private readonly string _serverKey;
    private readonly Action<IReadOnlyList<DriveVolume>>? _onDrivesLoaded;
    private readonly List<DriveItemViewModel> _allItems = [];
    private IReadOnlyDictionary<string, DriveUsage> _usage = new Dictionary<string, DriveUsage>(StringComparer.OrdinalIgnoreCase);
    private PaneViewModel? _targetPane;
    private int _loadGeneration;
    private CancellationTokenSource? _loadCts;

    public DrivePickerViewModel(
        Func<IFileProvider> getFileProvider,
        DriveHistoryStore? historyStore = null,
        string? serverKey = null,
        Action<IReadOnlyList<DriveVolume>>? onDrivesLoaded = null)
    {
        _getFileProvider = getFileProvider ?? throw new ArgumentNullException(nameof(getFileProvider));
        _historyStore = historyStore ?? new DriveHistoryStore(dbFactory: null);
        _serverKey = string.IsNullOrWhiteSpace(serverKey) ? ServerScopeKey.Local : serverKey;
        _onDrivesLoaded = onDrivesLoaded;
    }

    public event EventHandler? BeforeOpen;

    public ObservableCollection<DriveItemViewModel> Items { get; } = [];

    public bool IsOpen
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string Title
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "Select Drive";

    public string Query
    {
        get;
        set
        {
            if (string.Equals(field, value, StringComparison.Ordinal))
            {
                return;
            }

            this.RaiseAndSetIfChanged(ref field, value ?? string.Empty);
            ApplyFilterAndRanking();
        }
    } = string.Empty;

    public bool IsLoading
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }
            this.RaiseAndSetIfChanged(ref field, value);
            RaiseStateFlags();
        }
    }

    public string ErrorMessage
    {
        get;
        private set
        {
            if (string.Equals(field, value, StringComparison.Ordinal))
            {
                return;
            }
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasError));
            RaiseStateFlags();
        }
    } = string.Empty;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public DriveItemViewModel? SelectedItem
    {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool HasItems => Items.Count > 0;

    public bool ShowEmptyState => !IsLoading && !HasError && _allItems.Count == 0;

    public bool ShowNoMatches => !IsLoading && !HasError && _allItems.Count > 0 && Items.Count == 0;

    public string EmptyMessage => "No drives or volumes reported by the server.";

    public string NoMatchesMessage => $"No drives matching \"{Query.Trim()}\"";

    public Task OpenAsync(PaneViewModel targetPane, string paneLabel)
    {
        ArgumentNullException.ThrowIfNull(targetPane);
        BeforeOpen?.Invoke(this, EventArgs.Empty);

        var generation = ++_loadGeneration;
        var priorCts = _loadCts;
        _loadCts = new CancellationTokenSource();
        CancelAndDisposeCts(priorCts);
        var ct = _loadCts.Token;

        _targetPane = targetPane;
        Title = string.IsNullOrWhiteSpace(paneLabel)
            ? "Select Drive"
            : $"Select Drive — {paneLabel}";
        ErrorMessage = string.Empty;
        _allItems.Clear();
        Items.Clear();
        SelectedItem = null;
        if (!string.IsNullOrEmpty(Query))
        {
            Query = string.Empty;
        }
        IsLoading = true;
        RaiseStateFlags();
        IsOpen = true;

        return LoadDrivesAsync(generation, targetPane, ct);
    }

    private async Task LoadDrivesAsync(int generation, PaneViewModel targetPane, CancellationToken ct)
    {
        try
        {
            var drives = await _getFileProvider().GetDrives(ct).WaitAsync(ct);
            if (!IsOpen || generation != _loadGeneration || ct.IsCancellationRequested)
            {
                return;
            }

            _onDrivesLoaded?.Invoke(drives);
            _usage = _historyStore.Load(_serverKey);

            var displayDrives = BuildDisplayDrives(drives, targetPane.CurrentPath);
            var currentIndex = FindCurrentDriveIndex(targetPane.CurrentPath, displayDrives);
            _allItems.Clear();
            for (var i = 0; i < displayDrives.Count; i++)
            {
                _allItems.Add(new DriveItemViewModel(displayDrives[i], isCurrentDrive: i == currentIndex));
            }

            IsLoading = false;
            ApplyFilterAndRanking(selectInitialItem: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (generation == _loadGeneration)
            {
                IsLoading = false;
            }
        }
        catch (Exception ex)
        {
            if (!IsOpen || generation != _loadGeneration || ct.IsCancellationRequested)
            {
                return;
            }

            ErrorMessage = $"Could not query drives: {FailureText.Describe(ex)}";
            IsLoading = false;
        }
    }

    private void ApplyFilterAndRanking(bool selectInitialItem = false)
    {
        var phrase = Query.Trim();
        var scored = new List<(DriveItemViewModel Item, int Score, int OriginalIndex, DriveUsage Usage)>(_allItems.Count);

        for (var i = 0; i < _allItems.Count; i++)
        {
            var item = _allItems[i];
            var score = phrase.Length == 0 ? 0 : ScoreItem(phrase, item);
            if (phrase.Length > 0 && score < MinimumScore)
            {
                continue;
            }

            var usage = _usage.TryGetValue(item.RootPath, out var existing)
                ? existing
                : new DriveUsage(item.RootPath, 0, DateTimeOffset.MinValue, string.Empty);
            scored.Add((item, score, i, usage));
        }

        if (phrase.Length == 0)
        {
            scored.Sort((a, b) =>
            {
                var usedCompare = (b.Usage.UseCount > 0 ? 1 : 0).CompareTo(a.Usage.UseCount > 0 ? 1 : 0);
                if (usedCompare != 0)
                {
                    return usedCompare;
                }

                if (a.Usage.UseCount > 0)
                {
                    var recencyCompare = b.Usage.LastUsedUtc.CompareTo(a.Usage.LastUsedUtc);
                    if (recencyCompare != 0)
                    {
                        return recencyCompare;
                    }

                    var freqCompare = b.Usage.UseCount.CompareTo(a.Usage.UseCount);
                    if (freqCompare != 0)
                    {
                        return freqCompare;
                    }
                }

                return a.OriginalIndex.CompareTo(b.OriginalIndex);
            });
        }
        else
        {
            scored.Sort((a, b) =>
            {
                var scoreCompare = b.Score.CompareTo(a.Score);
                if (scoreCompare != 0)
                {
                    return scoreCompare;
                }

                var recencyCompare = b.Usage.LastUsedUtc.CompareTo(a.Usage.LastUsedUtc);
                if (recencyCompare != 0)
                {
                    return recencyCompare;
                }

                var freqCompare = b.Usage.UseCount.CompareTo(a.Usage.UseCount);
                if (freqCompare != 0)
                {
                    return freqCompare;
                }

                return a.OriginalIndex.CompareTo(b.OriginalIndex);
            });
        }

        Items.Clear();
        foreach (var entry in scored)
        {
            Items.Add(entry.Item);
        }

        if (Items.Count == 0)
        {
            SelectedItem = null;
        }
        else if (phrase.Length > 0)
        {
            SelectedItem = Items[0];
        }
        else if (selectInitialItem)
        {
            var hasHistory = scored.Any(s => s.Usage.UseCount > 0);
            SelectedItem = hasHistory
                ? Items[0]
                : Items.FirstOrDefault(i => i.IsCurrentDrive) ?? Items[0];
        }
        else if (SelectedItem is null || !Items.Contains(SelectedItem))
        {
            SelectedItem = Items.FirstOrDefault(i => i.IsCurrentDrive) ?? Items[0];
        }

        RaiseStateFlags();
    }

    private static int ScoreItem(string phrase, DriveItemViewModel item)
    {
        if (item.DriveLetter is { } letter)
        {
            if (phrase.Length == 1 && char.ToUpperInvariant(phrase[0]) == letter)
            {
                return 2500;
            }

            if (phrase.Length == 2 && phrase[1] == ':' && char.ToUpperInvariant(phrase[0]) == letter)
            {
                return 2500;
            }
        }

        var lowerPhrase = phrase.ToLowerInvariant();
        var best = 0;

        foreach (var field in new[] { item.RootPath, item.DisplayLabel, item.DriveType })
        {
            if (string.IsNullOrWhiteSpace(field))
            {
                continue;
            }

            var lowerField = field.ToLowerInvariant();
            if (lowerField.StartsWith(lowerPhrase, StringComparison.Ordinal))
            {
                best = Math.Max(best, 1000 + Fuzz.WeightedRatio(lowerPhrase, lowerField));
                continue;
            }

            var wordPrefix = lowerField
                .Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.StartsWith(lowerPhrase, StringComparison.Ordinal));
            if (wordPrefix)
            {
                best = Math.Max(best, 500 + Fuzz.WeightedRatio(lowerPhrase, lowerField));
                continue;
            }

            var fuzzy = Math.Max(
                Fuzz.WeightedRatio(lowerPhrase, lowerField),
                Fuzz.PartialRatio(lowerPhrase, lowerField));
            best = Math.Max(best, fuzzy);
        }

        return best;
    }

    private void RaiseStateFlags()
    {
        this.RaisePropertyChanged(nameof(HasItems));
        this.RaisePropertyChanged(nameof(ShowEmptyState));
        this.RaisePropertyChanged(nameof(ShowNoMatches));
        this.RaisePropertyChanged(nameof(NoMatchesMessage));
    }

    public void Close()
    {
        _loadGeneration++;
        var cts = _loadCts;
        _loadCts = null;
        CancelAndDisposeCts(cts);
        IsLoading = false;
        IsOpen = false;
        _targetPane = null;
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

    public void MoveSelection(int delta)
    {
        if (Items.Count == 0)
        {
            return;
        }

        var currentIndex = SelectedItem is null ? -1 : Items.IndexOf(SelectedItem);
        var nextIndex = currentIndex < 0
            ? 0
            : Math.Clamp(currentIndex + delta, 0, Items.Count - 1);
        SelectedItem = Items[nextIndex];
    }

    public Task RunSelectedAsync() => RunItemAsync(SelectedItem);

    public Task RunItemAsync(DriveItemViewModel? item)
    {
        var target = _targetPane;
        var phrase = Query.Trim();
        if (item is not null)
        {
            _historyStore.Record(_serverKey, item.RootPath, phrase);
            _usage = _historyStore.Load(_serverKey);
        }

        Close();
        if (item is not null && target is not null)
        {
            target.NavigateToPath(item.RootPath);
        }

        return Task.CompletedTask;
    }

    public async Task<bool> TryJumpToLetterAsync(char letter)
    {
        var normalized = char.ToUpperInvariant(letter);
        var match = _allItems.FirstOrDefault(item => item.DriveLetter == normalized)
                    ?? Items.FirstOrDefault(item => item.DriveLetter == normalized);
        if (match is null)
        {
            return false;
        }

        SelectedItem = match;
        await RunItemAsync(match);
        return true;
    }

    public static IReadOnlyList<DriveVolume> BuildDisplayDrives(IReadOnlyList<DriveVolume> drives, string? currentPath = null)
    {
        ArgumentNullException.ThrowIfNull(drives);

        var hasComputerRoot = false;
        var hasWindowsDriveRoot = false;
        for (var i = 0; i < drives.Count; i++)
        {
            var root = drives[i].RootPath;
            if (FileSystemPath.IsComputerRoot(root))
            {
                hasComputerRoot = true;
                break;
            }

            if (IsWindowsDriveLetterRoot(root))
            {
                hasWindowsDriveRoot = true;
            }
        }

        if (hasComputerRoot || (!hasWindowsDriveRoot && !FileSystemPath.IsComputerRoot(currentPath)))
        {
            return drives;
        }

        var result = new List<DriveVolume>(drives.Count + 1)
        {
            new(
                FileSystemPath.ComputerRootDisplayName,
                FileSystemPath.ComputerRootPath,
                FileSystemPath.ComputerRootDisplayName,
                "Virtual",
                null,
                null,
                true),
        };
        result.AddRange(drives);
        return result;
    }

    private static bool IsWindowsDriveLetterRoot(string? rootPath) =>
        !string.IsNullOrWhiteSpace(rootPath)
        && rootPath.Length >= 2
        && rootPath[1] == ':'
        && char.IsAsciiLetter(rootPath[0]);

    public static int FindCurrentDriveIndex(string? currentPath, IReadOnlyList<DriveVolume> drives)
    {
        if (FileSystemPath.IsComputerRoot(currentPath))
        {
            for (var i = 0; i < drives.Count; i++)
            {
                if (FileSystemPath.IsComputerRoot(drives[i].RootPath))
                {
                    return i;
                }
            }

            return -1;
        }

        return DriveVolumeMatcher.FindLongestPrefixIndex(currentPath, drives);
    }

    public static string FormatBytes(long bytes) => ByteSizeFormatter.Format(bytes);
}
