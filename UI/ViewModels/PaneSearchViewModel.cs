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
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Input;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.UI.Models;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// Coordinates per-pane inline search state, cancellation, result flattening/grouping, and
/// snapshot construction/restoration for <see cref="PaneViewModel"/>.
/// </summary>
public sealed class PaneSearchViewModel : ViewModelBase, IDisposable
{
    public const string CachedSnapshotStatusText = "Cached · Ctrl+R to refresh";

    private readonly object _sync = new();
    private readonly ConditionalWeakTable<SearchResultFileViewModel, RankScoreBox> _rankScores = new();
    private CancellationTokenSource? _searchCts;
    private long _generation;
    private long _startedGeneration;
    private int _disposed;

    private sealed class RankScoreBox(int score)
    {
        public int Score { get; } = score;
    }

    public readonly record struct AnalyzedSearchSpec(
        ParsedSearchQuery Parsed,
        bool UseContentSearch,
        string EffectiveContentPattern,
        bool IsContentRegex);

    public PaneSearchContext Context { get; } = new();

    public (long Generation, CancellationToken Token) BeginSearch()
    {
        CancellationTokenSource? prior;
        CancellationTokenSource next;
        long generation;

        lock (_sync)
        {
            generation = Interlocked.Increment(ref _generation);
            Interlocked.Exchange(ref _startedGeneration, generation);
            prior = _searchCts;
            next = new CancellationTokenSource();
            _searchCts = next;
        }

        CancelAndDispose(prior);
        return (generation, next.Token);
    }

    public void CancelSearch()
    {
        CancellationTokenSource? prior;
        lock (_sync)
        {
            Interlocked.Increment(ref _generation);
            prior = _searchCts;
            _searchCts = null;
        }

        CancelAndDispose(prior);
        Context.IsSearching = false;
    }

    public void CancelAndInvalidateSearch()
    {
        CancellationTokenSource? prior;
        lock (_sync)
        {
            var nextGen = Interlocked.Increment(ref _generation);
            Interlocked.Exchange(ref _startedGeneration, nextGen);
            prior = _searchCts;
            _searchCts = null;
        }

        CancelAndDispose(prior);
        Context.IsSearching = false;
    }

    public bool IsActiveGeneration(long generation, CancellationToken ct) =>
        Volatile.Read(ref _disposed) == 0
        && !ct.IsCancellationRequested
        && generation == Volatile.Read(ref _generation);

    public bool IsLatestStartedGeneration(long generation) =>
        Volatile.Read(ref _disposed) == 0
        && generation == Volatile.Read(ref _startedGeneration);

    public void RecordRankScore(SearchResultFileViewModel item, int rankScore)
    {
        if (rankScore != 0)
        {
            _rankScores.AddOrUpdate(item, new RankScoreBox(rankScore));
        }
    }

    public int GetRankScore(SearchResultFileViewModel item) =>
        _rankScores.TryGetValue(item, out var box) ? box.Score : 0;

    public void RemoveRankScore(SearchResultFileViewModel item) =>
        _rankScores.Remove(item);

    public static AnalyzedSearchSpec AnalyzeSpec(PaneSearchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var parsed = SearchQueryParser.Parse(spec.RawQuery);

        if (parsed.HasContentQuery)
        {
            return new AnalyzedSearchSpec(parsed, true, parsed.ContentPattern, parsed.IsContentRegex);
        }

        if (parsed.HasContentFacet)
        {
            // Empty content:/regex: while typing: tolerated with zero errors, no content search yet.
            return new AnalyzedSearchSpec(parsed, true, string.Empty, parsed.IsContentRegex);
        }

        if (spec.IsContentMode && !string.IsNullOrWhiteSpace(spec.RawQuery))
        {
            var bareTerms = ExtractBareTerms(parsed);
            if (bareTerms.Count > 0)
            {
                var contentPattern = string.Join(" ", bareTerms);
                var adjusted = parsed with
                {
                    HasContentQuery = true,
                    ContentPattern = contentPattern,
                    NameTermGroups = RemoveBareTermsFromGroups(parsed.NameTermGroups, bareTerms),
                };
                return new AnalyzedSearchSpec(adjusted, true, contentPattern, parsed.IsContentRegex);
            }
        }

        return new AnalyzedSearchSpec(parsed, false, string.Empty, false);
    }

    public PaneSearchSnapshot BuildSnapshot(
        PaneSearchSpec spec,
        IEnumerable<FileViewModel> entries,
        Common.Search.SearchProgressStats? stats)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(entries);

        var items = new List<SearchResultSnapshotItem>();
        foreach (var entry in entries)
        {
            if (entry is SearchResultFileViewModel sr)
            {
                items.Add(new SearchResultSnapshotItem(
                    sr.Entry.Clone(),
                    sr.Location,
                    sr.HitCount,
                    sr.Matches,
                    sr.IsExpanded,
                    GetRankScore(sr),
                    sr.SearchMatchedIndices));
            }
        }

        return new PaneSearchSnapshot(spec, items, stats);
    }

    public List<FileViewModel> RestoreSnapshot(PaneSearchSnapshot snapshot, ICommand activateCommand)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(activateCommand);

        Context.ActiveSpec = snapshot.Spec;
        Context.IsGrouped = snapshot.Spec.IsGrouped;
        Context.IsSearching = false;
        Context.IsCachedSnapshot = true;
        Context.Stats = snapshot.Stats;
        Context.ElapsedMs = snapshot.Stats?.ElapsedMs ?? 0;
        Context.EngineUsed = snapshot.Stats?.EngineUsed ?? string.Empty;
        Context.FallbackReason = snapshot.Stats?.FallbackReason ?? string.Empty;
        Context.ValidationErrors = Array.Empty<SearchValidationError>();
        Context.StatusSummaryText = CachedSnapshotStatusText;

        var analyzed = AnalyzeSpec(snapshot.Spec);
        var isContentLayout = snapshot.Spec.IsContentMode || analyzed.UseContentSearch;
        var entries = new List<FileViewModel>(snapshot.Items.Count);
        foreach (var item in snapshot.Items)
        {
            var isGroupedRow = snapshot.Spec.IsGrouped && (isContentLayout || item.HitCount > 0 || item.Lines.Count > 0);
            var sr = new SearchResultFileViewModel(
                item.Entry.Clone(),
                item.Location,
                item.HitCount,
                isGroupedRow,
                item.IsExpanded,
                item.Lines,
                item.MatchedIndices,
                activateCommand);
            RecordRankScore(sr, item.RankScore);
            entries.Add(sr);

            if (isGroupedRow && sr.IsExpanded && sr.Matches.Count > 0)
            {
                foreach (var line in sr.Matches)
                {
                    entries.Add(new SearchMatchLineFileViewModel(sr, line, activateCommand));
                }

                var hidden = sr.HitCount - CountMatchLines(sr.Matches);
                if (hidden > 0)
                {
                    entries.Add(new SearchMoreMatchesRowViewModel(sr, hidden, activateCommand));
                }
            }
        }

        return entries;
    }

    public List<FileViewModel> RebuildForGroupMode(
        IReadOnlyList<FileViewModel> currentEntries,
        bool isContentMode,
        bool isGrouped,
        ICommand activateCommand)
    {
        ArgumentNullException.ThrowIfNull(currentEntries);
        ArgumentNullException.ThrowIfNull(activateCommand);

        var rebuilt = new List<FileViewModel>(currentEntries.Count);
        foreach (var entry in currentEntries)
        {
            if (entry is not SearchResultFileViewModel sr)
            {
                continue;
            }

            var isGroupedRow = isGrouped && (isContentMode || sr.HitCount > 0 || sr.Matches.Count > 0);
            var nextSr = new SearchResultFileViewModel(
                sr.Entry,
                sr.Location,
                sr.HitCount,
                isGroupedRow,
                sr.IsExpanded,
                sr.Matches,
                sr.SearchMatchedIndices,
                activateCommand);
            RecordRankScore(nextSr, GetRankScore(sr));
            rebuilt.Add(nextSr);

            if (isGroupedRow && nextSr.IsExpanded && nextSr.Matches.Count > 0)
            {
                foreach (var line in nextSr.Matches)
                {
                    rebuilt.Add(new SearchMatchLineFileViewModel(nextSr, line, activateCommand));
                }

                var hidden = nextSr.HitCount - CountMatchLines(nextSr.Matches);
                if (hidden > 0)
                {
                    rebuilt.Add(new SearchMoreMatchesRowViewModel(nextSr, hidden, activateCommand));
                }
            }
        }

        return rebuilt;
    }

    internal static int CountMatchLines(IReadOnlyList<CrabCommander.Common.Search.ContentLineMatch> lines)
    {
        var total = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].IsContext)
            {
                continue;
            }

            total += lines[i].Submatches.Count > 0 ? lines[i].Submatches.Count : 1;
        }

        return total;
    }

    public static string ComputeRelativeLocation(string? rootPath, string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return ".";
        }

        var parentDir = FileSystemPath.GetParentDirectory(fullPath);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            return ".";
        }

        if (string.IsNullOrWhiteSpace(rootPath) || FileSystemPath.IsComputerRoot(rootPath))
        {
            return parentDir;
        }

        var normRoot = TransferPaths.Normalize(rootPath);
        var normParent = TransferPaths.Normalize(parentDir);
        if (normRoot.Length == 0 || normParent.Length == 0)
        {
            return parentDir;
        }

        var comparison = FileSystemPath.IsWindowsPath(rootPath) || FileSystemPath.IsWindowsPath(fullPath)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(normParent, normRoot, comparison))
        {
            return ".";
        }

        var prefix = normRoot == "/" || normRoot.EndsWith('/')
            ? normRoot
            : normRoot + "/";

        if (normParent.StartsWith(prefix, comparison) && normParent.Length > prefix.Length)
        {
            return normParent[prefix.Length..] + "/";
        }

        return parentDir;
    }

    public static string FormatStatusSummary(Common.Search.SearchProgressStats? stats, int resultCount, bool isSearching, bool isContentSearch)
    {
        var noun = resultCount == 1 ? "result" : "results";
        if (isSearching)
        {
            if (stats is null)
            {
                return "Searching...";
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Searching... {resultCount:N0} {noun} ({stats.EntriesScanned:N0} scanned)");
        }

        if (stats is null)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{resultCount:N0} {noun}");
        }

        var truncatedSuffix = stats.Truncated ? " (truncated)" : string.Empty;
        if (isContentSearch && stats.MatchesFound > 0)
        {
            var matchNoun = stats.MatchesFound == 1 ? "match" : "matches";
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{resultCount:N0} {noun} · {stats.MatchesFound:N0} {matchNoun}{truncatedSuffix} · {stats.ElapsedMs} ms");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{resultCount:N0} {noun}{truncatedSuffix} · {stats.ElapsedMs} ms");
    }

    private static List<string> ExtractBareTerms(ParsedSearchQuery parsed)
    {
        var terms = new List<string>();
        var inExplicitFacet = false;
        var awaitingImmediateTagValue = false;
        var awaitingOperatorValue = false;
        var tagEnd = -1;

        foreach (var span in parsed.SyntaxSpans)
        {
            switch (span.Kind)
            {
                case SearchSyntaxTokenKind.Tag:
                case SearchSyntaxTokenKind.Exclusion:
                    inExplicitFacet = true;
                    awaitingImmediateTagValue = true;
                    awaitingOperatorValue = false;
                    tagEnd = span.Start + span.Length;
                    continue;

                case SearchSyntaxTokenKind.Operator:
                    awaitingImmediateTagValue = false;
                    awaitingOperatorValue = true;
                    continue;

                case SearchSyntaxTokenKind.AndKeyword:
                    inExplicitFacet = false;
                    awaitingImmediateTagValue = false;
                    awaitingOperatorValue = false;
                    continue;

                case SearchSyntaxTokenKind.Value:
                case SearchSyntaxTokenKind.Error:
                    awaitingImmediateTagValue = false;
                    awaitingOperatorValue = false;
                    continue;
            }

            var isFacetAttachedQuote = span.Kind == SearchSyntaxTokenKind.QuotedPhrase
                && inExplicitFacet
                && ((awaitingImmediateTagValue && span.Start == tagEnd) || awaitingOperatorValue);
            if (isFacetAttachedQuote)
            {
                awaitingImmediateTagValue = false;
                awaitingOperatorValue = false;
                continue;
            }

            if (span.Kind is not (SearchSyntaxTokenKind.BareTerm or SearchSyntaxTokenKind.QuotedPhrase))
            {
                inExplicitFacet = false;
                awaitingImmediateTagValue = false;
                awaitingOperatorValue = false;
                continue;
            }

            inExplicitFacet = false;
            awaitingImmediateTagValue = false;
            awaitingOperatorValue = false;

            if (span.Start < 0 || span.Length <= 0 || span.Start + span.Length > parsed.RawQuery.Length)
            {
                continue;
            }

            var slice = parsed.RawQuery.Substring(span.Start, span.Length);
            if (span.Kind == SearchSyntaxTokenKind.QuotedPhrase)
            {
                slice = slice.Replace("\"", string.Empty);
            }

            if (!string.IsNullOrEmpty(slice))
            {
                terms.Add(slice);
            }
        }

        return terms;
    }

    private static IReadOnlyList<IReadOnlyList<string>> RemoveBareTermsFromGroups(
        IReadOnlyList<IReadOnlyList<string>> groups,
        List<string> bareTerms)
    {
        if (groups.Count == 0 || bareTerms.Count == 0)
        {
            return groups;
        }

        var remainingBare = new List<string>(bareTerms);
        var kept = new List<IReadOnlyList<string>>(groups.Count);
        foreach (var group in groups)
        {
            if (group.Count == 1 && remainingBare.Count > 0)
            {
                var idx = remainingBare.IndexOf(group[0]);
                if (idx >= 0)
                {
                    remainingBare.RemoveAt(idx);
                    continue;
                }
            }

            kept.Add(group);
        }

        return kept;
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelAndInvalidateSearch();
    }
}
