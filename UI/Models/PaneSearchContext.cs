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
using CrabCommander.Common.Search;
using ReactiveUI;

namespace CrabCommander.UI.Models;

/// <summary>Distinguishes normal directory browsing from inline pane search results.</summary>
public enum PaneListingMode
{
    Directory = 0,
    InlineSearch = 1,
}

/// <summary>Immutable definition of an inline pane search.</summary>
public sealed record PaneSearchSpec(
    string RootPath,
    string RawQuery,
    bool IsContentMode,
    bool IsGrouped = true);

/// <summary>One result item cached in a <see cref="PaneSearchSnapshot"/> for instant history restore.</summary>
public sealed record SearchResultSnapshotItem(
    FileOrDirectory Entry,
    string Location,
    int HitCount,
    IReadOnlyList<CrabCommander.Common.Search.ContentLineMatch> Lines,
    bool IsExpanded,
    int RankScore,
    IReadOnlyList<int> MatchedIndices);

/// <summary>Cached inline search results and progress stats stored on a <see cref="SearchHistoryEntry"/> or inactive tab.</summary>
public sealed record PaneSearchSnapshot(
    PaneSearchSpec Spec,
    IReadOnlyList<SearchResultSnapshotItem> Items,
    CrabCommander.Common.Search.SearchProgressStats? Stats);

/// <summary>Observable per-pane state describing an active or cached inline search.</summary>
public sealed class PaneSearchContext : ReactiveObject
{
    private PaneSearchSpec? _activeSpec;
    private bool _isSearching;
    private bool _isCachedSnapshot;
    private bool _isGrouped = true;
    private CrabCommander.Common.Search.SearchProgressStats? _stats;
    private string _statusSummaryText = string.Empty;
    private IReadOnlyList<SearchValidationError> _validationErrors = Array.Empty<SearchValidationError>();
    private long _elapsedMs;
    private string _engineUsed = string.Empty;
    private string _fallbackReason = string.Empty;

    public PaneSearchSpec? ActiveSpec
    {
        get => _activeSpec;
        set => this.RaiseAndSetIfChanged(ref _activeSpec, value);
    }

    public bool IsSearching
    {
        get => _isSearching;
        set => this.RaiseAndSetIfChanged(ref _isSearching, value);
    }

    public bool IsCachedSnapshot
    {
        get => _isCachedSnapshot;
        set => this.RaiseAndSetIfChanged(ref _isCachedSnapshot, value);
    }

    public bool IsGrouped
    {
        get => _isGrouped;
        set => this.RaiseAndSetIfChanged(ref _isGrouped, value);
    }

    public CrabCommander.Common.Search.SearchProgressStats? Stats
    {
        get => _stats;
        set => this.RaiseAndSetIfChanged(ref _stats, value);
    }

    public string StatusSummaryText
    {
        get => _statusSummaryText;
        set => this.RaiseAndSetIfChanged(ref _statusSummaryText, value ?? string.Empty);
    }

    public IReadOnlyList<SearchValidationError> ValidationErrors
    {
        get => _validationErrors;
        set
        {
            var next = value ?? Array.Empty<SearchValidationError>();
            if (ReferenceEquals(_validationErrors, next))
            {
                return;
            }

            _validationErrors = next;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HasValidationErrors));
        }
    }

    public bool HasValidationErrors => _validationErrors.Count > 0;

    public long ElapsedMs
    {
        get => _elapsedMs;
        set => this.RaiseAndSetIfChanged(ref _elapsedMs, value);
    }

    public string EngineUsed
    {
        get => _engineUsed;
        set => this.RaiseAndSetIfChanged(ref _engineUsed, value ?? string.Empty);
    }

    public string FallbackReason
    {
        get => _fallbackReason;
        set => this.RaiseAndSetIfChanged(ref _fallbackReason, value ?? string.Empty);
    }

    public void Reset()
    {
        ActiveSpec = null;
        IsSearching = false;
        IsCachedSnapshot = false;
        IsGrouped = true;
        Stats = null;
        StatusSummaryText = string.Empty;
        ValidationErrors = Array.Empty<SearchValidationError>();
        ElapsedMs = 0;
        EngineUsed = string.Empty;
        FallbackReason = string.Empty;
    }
}
