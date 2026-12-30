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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Search.Adapters;
using CrabCommander.Common.Search.Internal;

namespace CrabCommander.Common.Search;

/// <summary>
/// Routes file and content search requests between external OS indexers (<c>plocate</c>,
/// Everything 1.5, Spotlight <c>mdfind</c>) and the built-in .NET 10 search engine
/// (<see cref="InternalFileWalker"/> and <see cref="InternalContentSearcher"/>).
/// </summary>
public sealed class SearchRouter
{
    private readonly InternalFileWalker _fileWalker;
    private readonly InternalContentSearcher _contentSearcher;
    private readonly SearchCapabilityProbe _capabilityProbe;

    public SearchRouter(Func<CancellationToken, Task<IReadOnlyList<DriveVolume>>>? driveEnumerator = null)
        : this(
            new InternalFileWalker(driveEnumerator),
            new InternalContentSearcher(driveEnumerator),
            new SearchCapabilityProbe())
    {
    }

    internal SearchRouter(
        InternalFileWalker fileWalker,
        InternalContentSearcher contentSearcher,
        SearchCapabilityProbe? capabilityProbe = null)
    {
        _fileWalker = fileWalker ?? throw new ArgumentNullException(nameof(fileWalker));
        _contentSearcher = contentSearcher ?? throw new ArgumentNullException(nameof(contentSearcher));
        _capabilityProbe = capabilityProbe ?? new SearchCapabilityProbe();
    }

    public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default) =>
        _capabilityProbe.ProbeAsync(null, cancellationToken);

    public Task<SearchCapabilities> GetSearchCapabilities(
        SearchProbeOptions options,
        CancellationToken cancellationToken = default) =>
        _capabilityProbe.ProbeAsync(options, cancellationToken);

    public IAsyncEnumerable<SearchFilesBatch> SearchFiles(
        SearchFilesQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return RouteFileSearchAsync(query, cancellationToken);
    }

    public IAsyncEnumerable<SearchContentBatch> SearchContent(
        SearchContentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return _contentSearcher.SearchAsync(query, cancellationToken);
    }

    private async IAsyncEnumerable<SearchFilesBatch> RouteFileSearchAsync(
        SearchFilesQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (query.BackendMode == SearchBackendMode.InternalOnly)
        {
            await foreach (var batch in _fileWalker.SearchAsync(query, cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }

            yield break;
        }

        var adapter = _capabilityProbe.ActiveAdapter;
        var probeOptions = new SearchProbeOptions(
            ForceRefresh: false,
            CustomPlocatePath: query.CustomToolPath ?? string.Empty,
            CustomEverythingInstance: query.CustomEverythingInstance ?? string.Empty);

        var capabilities = await _capabilityProbe.ProbeAsync(probeOptions, cancellationToken).ConfigureAwait(false);
        string? fallbackReason = null;

        if (adapter is not null && capabilities.IndexedSearch.IsAvailable)
        {
            if (adapter.CanHandle(query, out fallbackReason))
            {
                var emittedAny = false;
                string? runtimeFailure = null;
                SearchProgressStats? lastProgress = null;
                await using (var enumerator = adapter.SearchAsync(query, cancellationToken).GetAsyncEnumerator(cancellationToken))
                {
                    while (true)
                    {
                        bool hasNext;
                        try
                        {
                            hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                        }
                        catch (IndexUnavailableException ex)
                        {
                            runtimeFailure = ex.ReasonCode;
                            break;
                        }

                        if (!hasNext)
                        {
                            break;
                        }

                        emittedAny = true;
                        lastProgress = enumerator.Current.Progress;
                        yield return enumerator.Current;
                    }
                }

                if (runtimeFailure is null)
                {
                    yield break;
                }

                fallbackReason = runtimeFailure;
                if (query.BackendMode == SearchBackendMode.ExternalOnly)
                {
                    yield return CreateEmptyFinalBatch("none", fallbackReason, $"External indexer failed ({runtimeFailure}).");
                    yield break;
                }

                if (emittedAny)
                {
                    // Already emitted partial external results; avoid duplicating them via internal walker.
                    yield return CreateEmptyFinalBatch(
                        adapter.EngineName,
                        fallbackReason,
                        $"External indexer stopped early ({runtimeFailure}).",
                        lastProgress);
                    yield break;
                }
            }
        }
        else
        {
            fallbackReason = string.IsNullOrWhiteSpace(capabilities.IndexedSearch.StatusCode)
                ? "indexer_unavailable"
                : capabilities.IndexedSearch.StatusCode;
        }

        if (query.BackendMode == SearchBackendMode.ExternalOnly)
        {
            var warning = capabilities.IndexedSearch.IsAvailable && adapter is not null
                ? $"External indexer '{adapter.EngineName}' cannot handle this query ({fallbackReason})."
                : capabilities.IndexedSearch.DiagnosticMessage;
            yield return CreateEmptyFinalBatch(
                "none",
                fallbackReason ?? "external_unavailable",
                warning);
            yield break;
        }

        await foreach (var batch in _fileWalker.SearchAsync(query, cancellationToken).ConfigureAwait(false))
        {
            if (batch.IsFinal && !string.IsNullOrEmpty(fallbackReason) && string.IsNullOrEmpty(batch.Progress.FallbackReason))
            {
                yield return batch with
                {
                    Progress = batch.Progress with { FallbackReason = fallbackReason },
                };
            }
            else
            {
                yield return batch;
            }
        }
    }

    private static SearchFilesBatch CreateEmptyFinalBatch(
        string engineUsed,
        string fallbackReason,
        string warning,
        SearchProgressStats? lastProgress = null) =>
        new(
            Array.Empty<SearchFileHit>(),
            new SearchProgressStats(
                EntriesScanned: lastProgress?.EntriesScanned ?? 0,
                MatchesFound: lastProgress?.MatchesFound ?? 0,
                InaccessibleCount: lastProgress?.InaccessibleCount ?? 0,
                SkippedBinaryCount: lastProgress?.SkippedBinaryCount ?? 0,
                SkippedLargeFileCount: lastProgress?.SkippedLargeFileCount ?? 0,
                OversizedLinesSkipped: lastProgress?.OversizedLinesSkipped ?? 0,
                ElapsedMs: lastProgress?.ElapsedMs ?? 0,
                EngineUsed: engineUsed,
                FallbackReason: fallbackReason,
                Truncated: false,
                TruncationReason: string.Empty,
                Warnings: string.IsNullOrWhiteSpace(warning) ? Array.Empty<string>() : [warning]),
            IsFinal: true);
}
