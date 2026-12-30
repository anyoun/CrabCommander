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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Search.Internal;
using Everything3.Net;
using Everything3.Net.Transport;
using Google.Protobuf.WellKnownTypes;

namespace CrabCommander.Common.Search.Adapters;

/// <summary>
/// Windows indexed file search adapter backed by the standalone MIT-licensed
/// <see cref="Everything3Client"/> named-pipe IPC library (Everything 1.5+).
/// Falls back cleanly to <see cref="InternalFileWalker"/> when Everything 1.4 or no pipe is found.
/// </summary>
public sealed class EverythingSdk3Adapter : IIndexedSearchAdapter
{
    public const string MissingIpcDiagnosticMessage =
        "Everything 1.5 named-pipe IPC not found — upgrade from Everything 1.4 to 1.5 or ensure Everything 1.5 is running in your user session.";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(500);

    private readonly IEverything3TransportFactory _transportFactory;
    private readonly Func<bool> _isLegacy14Detected;
    private readonly Func<string, bool>? _directoryExists;
    private readonly ConcurrentDictionary<string, string?> _resolvedInstances = new(StringComparer.Ordinal);

    public EverythingSdk3Adapter(
        IEverything3TransportFactory? transportFactory = null,
        Func<bool>? isLegacy14Detected = null,
        Func<string, bool>? directoryExists = null)
    {
        _transportFactory = transportFactory ?? NamedPipeEverything3TransportFactory.Shared;
        _isLegacy14Detected = isLegacy14Detected ?? DetectLegacyEverything14;
        _directoryExists = directoryExists;
    }

    public string EngineName => "everything3";

    public async Task<SearchToolStatus> ProbeAsync(
        SearchProbeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var customKey = options.CustomEverythingInstance?.Trim() ?? string.Empty;
        var candidates = BuildInstanceCandidates(customKey);
        Everything3Exception? accessDeniedEx = null;

        foreach (var instance in candidates)
        {
            try
            {
                await using var client = await Everything3Client.ConnectAsync(
                    _transportFactory,
                    instance,
                    ConnectTimeout,
                    cancellationToken).ConfigureAwait(false);

                var pipeVersion = await client.GetIpcPipeVersionAsync(cancellationToken).ConfigureAwait(false);
                var version = await client.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                var dbLoaded = await client.IsDbLoadedAsync(cancellationToken).ConfigureAwait(false);

                if (!dbLoaded)
                {
                    _resolvedInstances.TryRemove(customKey, out _);
                    return new SearchToolStatus(
                        ToolName: EngineName,
                        ResolvedPath: client.EndpointDescription,
                        Version: $"{version} (pipe v{pipeVersion})",
                        IsAvailable: false,
                        StatusCode: "index_unavailable",
                        DiagnosticMessage: "Everything 1.5 is running, but its index database is still loading.");
                }

                _resolvedInstances[customKey] = instance;
                return new SearchToolStatus(
                    ToolName: EngineName,
                    ResolvedPath: client.EndpointDescription,
                    Version: $"{version} (pipe v{pipeVersion})",
                    IsAvailable: true,
                    StatusCode: "ready",
                    DiagnosticMessage: $"Everything 1.5 IPC ready ({client.EndpointDescription}).");
            }
            catch (Everything3Exception ex) when (ex.ErrorCode == Everything3ErrorCode.IpcPipeNotFound)
            {
                if (ex.InnerException is UnauthorizedAccessException)
                {
                    accessDeniedEx ??= ex;
                }
                continue;
            }
            catch (ArgumentException ex)
            {
                _resolvedInstances.TryRemove(customKey, out _);
                return new SearchToolStatus(
                    ToolName: EngineName,
                    ResolvedPath: customKey,
                    Version: string.Empty,
                    IsAvailable: false,
                    StatusCode: "invalid_instance",
                    DiagnosticMessage: ex.Message);
            }
            catch (Everything3Exception ex)
            {
                _resolvedInstances.TryRemove(customKey, out _);
                return new SearchToolStatus(
                    ToolName: EngineName,
                    ResolvedPath: NamedPipeEverything3Transport.ResolvePipeName(instance),
                    Version: string.Empty,
                    IsAvailable: false,
                    StatusCode: "ipc_unavailable",
                    DiagnosticMessage: ex.Message);
            }
        }

        _resolvedInstances.TryRemove(customKey, out _);
        if (accessDeniedEx is not null)
        {
            return new SearchToolStatus(
                ToolName: EngineName,
                ResolvedPath: string.Empty,
                Version: string.Empty,
                IsAvailable: false,
                StatusCode: "ipc_access_denied",
                DiagnosticMessage: accessDeniedEx.Message);
        }

        var isLegacy14 = string.IsNullOrEmpty(customKey) && _isLegacy14Detected();
        return new SearchToolStatus(
            ToolName: EngineName,
            ResolvedPath: string.Empty,
            Version: isLegacy14 ? "1.4 (unsupported)" : string.Empty,
            IsAvailable: false,
            StatusCode: isLegacy14 ? "legacy_1_4" : "ipc_unavailable",
            DiagnosticMessage: MissingIpcDiagnosticMessage);
    }

    public bool CanHandle(SearchFilesQuery query, out string? fallbackReason)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.RespectIgnoreFiles)
        {
            fallbackReason = "gitignore_requires_internal_walker";
            return false;
        }

        if (query.MatchMode == PatternMatchMode.Regex)
        {
            fallbackReason = "regex_requires_internal_walker";
            return false;
        }

        if (query.MatchMode == PatternMatchMode.Fuzzy)
        {
            fallbackReason = "fuzzy_requires_internal_walker";
            return false;
        }

        if (query.IncludePathPrefixes.Count > 0)
        {
            fallbackReason = "path_prefix_requires_internal_walker";
            return false;
        }

        if (query.NameTermGroups.Any(g => g.Count > 1))
        {
            fallbackReason = "or_group_requires_internal_walker";
            return false;
        }

        if (!query.Recursive || query.MaxDepth > 0)
        {
            fallbackReason = "non_recursive_requires_internal_walker";
            return false;
        }

        if (query.FollowSymlinks)
        {
            fallbackReason = "follow_symlinks_requires_internal_walker";
            return false;
        }

        if (query.MinSizeBytes.HasValue
            || query.MaxSizeBytes.HasValue
            || query.MinModifiedUtcTicks.HasValue
            || query.MaxModifiedUtcTicks.HasValue
            || !string.IsNullOrWhiteSpace(query.ExcludeTypeFilter)
            || (!string.IsNullOrWhiteSpace(query.TypeFilter)
                && !string.Equals(query.TypeFilter, "dirs", StringComparison.OrdinalIgnoreCase)))
        {
            fallbackReason = "metadata_filters_require_walker";
            return false;
        }

        foreach (var root in query.RootPaths)
        {
            if (string.IsNullOrWhiteSpace(root) || FileSystemPath.IsComputerRoot(root))
            {
                continue;
            }

            if (root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                fallbackReason = "unc_or_unindexed_volume";
                return false;
            }
        }

        var terms = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            terms.Add(query.Query.Trim());
        }
        else
        {
            foreach (var group in query.NameTermGroups)
            {
                foreach (var term in group)
                {
                    if (!string.IsNullOrWhiteSpace(term))
                    {
                        terms.Add(term.Trim());
                    }
                }
            }
        }

        if (terms.Count == 0)
        {
            fallbackReason = "empty_query_requires_internal_walker";
            return false;
        }

        if (query.MatchMode == PatternMatchMode.Substring && terms.Any(t => t.IndexOfAny(['*', '?']) >= 0))
        {
            fallbackReason = "substring_wildcard_requires_internal_walker";
            return false;
        }

        fallbackReason = null;
        return true;
    }

    public async IAsyncEnumerable<SearchFilesBatch> SearchAsync(
        SearchFilesQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var sw = Stopwatch.StartNew();

        var roots = query.RootPaths
            .Where(r => !string.IsNullOrWhiteSpace(r) && !FileSystemPath.IsComputerRoot(r))
            .ToArray();
        if (_directoryExists is not null)
        {
            AdapterPathFilter.EnsureRootsExist(roots, _directoryExists);
        }
        else if (OperatingSystem.IsWindows())
        {
            AdapterPathFilter.EnsureRootsExist(roots, System.IO.Directory.Exists);
        }

        var customKey = query.CustomEverythingInstance?.Trim() ?? string.Empty;
        var candidates = new List<string?>();
        if (!string.IsNullOrEmpty(customKey))
        {
            candidates.AddRange(BuildInstanceCandidates(customKey));
        }
        else if (_resolvedInstances.TryGetValue(string.Empty, out var cachedDefault) && cachedDefault is not null)
        {
            candidates.Add(cachedDefault);
            foreach (var fallback in BuildInstanceCandidates(null))
            {
                if (!string.Equals(fallback, cachedDefault, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(fallback);
                }
            }
        }
        else
        {
            candidates.AddRange(BuildInstanceCandidates(null));
        }

        using var timeoutCts = query.TimeoutMs > 0
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (timeoutCts is not null)
        {
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(query.TimeoutMs));
        }

        var searchToken = timeoutCts?.Token ?? cancellationToken;

        Everything3Client? client = null;
        Everything3Exception? accessDeniedEx = null;
        foreach (var instance in candidates)
        {
            try
            {
                client = await Everything3Client.ConnectAsync(
                    _transportFactory,
                    instance,
                    ConnectTimeout,
                    searchToken).ConfigureAwait(false);
                _resolvedInstances[customKey] = instance;
                break;
            }
            catch (Everything3Exception ex) when (ex.ErrorCode == Everything3ErrorCode.IpcPipeNotFound)
            {
                if (ex.InnerException is UnauthorizedAccessException)
                {
                    accessDeniedEx ??= ex;
                }
                if (_resolvedInstances.TryGetValue(customKey, out var cached)
                    && string.Equals(cached, instance, StringComparison.OrdinalIgnoreCase))
                {
                    _resolvedInstances.TryRemove(customKey, out _);
                }
            }
            catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
            {
                _resolvedInstances.TryRemove(customKey, out _);
                throw new IndexUnavailableException("everything_timeout", $"Everything connect timed out after {query.TimeoutMs} ms.");
            }
            catch (ArgumentException ex)
            {
                _resolvedInstances.TryRemove(customKey, out _);
                throw new IndexUnavailableException("everything_invalid_instance", ex.Message, ex);
            }
            catch (Everything3Exception ex)
            {
                _resolvedInstances.TryRemove(customKey, out _);
                throw new IndexUnavailableException("everything_connect_failed", ex.Message, ex);
            }
        }

        if (client is null)
        {
            _resolvedInstances.TryRemove(customKey, out _);
            if (accessDeniedEx is not null)
            {
                throw new IndexUnavailableException("everything_ipc_access_denied", accessDeniedEx.Message, accessDeniedEx);
            }
            throw new IndexUnavailableException("everything_ipc_unavailable", MissingIpcDiagnosticMessage);
        }

        Everything3ResultList resultList;
        var limit = Math.Clamp(
            query.MaxResults <= 0 ? SearchBenchmarkConstants.IndexedCandidateLimit : query.MaxResults,
            1,
            SearchBenchmarkConstants.IndexedCandidateLimit);
        var hasPostFilters = AdapterPathFilter.HasPostFilters(query);
        var rawLimit = hasPostFilters ? Math.Min(Math.Max(limit * 4, limit), 10_000) : limit;
        await using (client.ConfigureAwait(false))
        {
            var searchState = BuildSearchState(query, (uint)rawLimit);
            try
            {
                resultList = await client.SearchAsync(searchState, searchToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
            {
                throw new IndexUnavailableException("everything_timeout", $"Everything search timed out after {query.TimeoutMs} ms.");
            }
            catch (Everything3Exception ex)
            {
                throw new IndexUnavailableException("everything_search_failed", ex.Message, ex);
            }
        }

        var effectiveFoldersOnly = AdapterPathFilter.HasEffectiveFoldersOnly(query);
        var hits = new List<SearchFileHit>(Math.Min(SearchBenchmarkConstants.FileSearchBatchSize, resultList.Items.Count));
        long matchesFound = 0;
        var truncated = resultList.TotalItemCount > (ulong)resultList.Items.Count;

        foreach (var item in resultList.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = item.GetFullPathAndName();
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                continue;
            }

            if (effectiveFoldersOnly && !item.IsFolder)
            {
                continue;
            }

            var name = item.GetName();
            if (string.IsNullOrEmpty(name))
            {
                name = Path.GetFileName(fullPath);
            }

            if (!query.IncludeHidden && AdapterPathFilter.IsHiddenPathOrName(fullPath, name, item.GetAttributes(), roots))
            {
                continue;
            }

            if (AdapterPathFilter.IsExcludedByGlobs(fullPath, query.ExcludeGlobs, roots))
            {
                continue;
            }

            if (query.IncludeGlobs.Count > 0 && !AdapterPathFilter.MatchesAnyGlob(name, query.IncludeGlobs, query.CaseSensitivity))
            {
                continue;
            }

            if (query.ExcludeNameGlobs.Count > 0 && AdapterPathFilter.MatchesAnyGlob(name, query.ExcludeNameGlobs, query.CaseSensitivity))
            {
                continue;
            }

            var entry = new FileOrDirectory
            {
                Name = name,
                FullPath = fullPath,
            };

            var modified = item.GetDateModifiedUtc();
            if (modified.HasValue)
            {
                entry.LastWriteTime = LocalFileProvider.ToSafeTimestamp(DateTime.SpecifyKind(modified.Value, DateTimeKind.Utc));
            }

            if (item.IsFolder)
            {
                entry.Directory = new Directory();
            }
            else
            {
                entry.File = new PlainFile
                {
                    SizeBytes = item.GetSize() ?? 0,
                    IsExecutable = FileTypes.IsWindowsExecutableExtension(Path.GetExtension(name.AsSpan())),
                };
            }

            var (score, matched) = SearchRanker.Score(
                fullPath,
                name,
                item.IsFolder,
                query.Query,
                query.NameTermGroups,
                query.ActiveDirectoryHint);

            if (matchesFound >= limit)
            {
                truncated = true;
                break;
            }

            hits.Add(new SearchFileHit(entry, score, matched));
            matchesFound++;

            if (hits.Count >= SearchBenchmarkConstants.FileSearchBatchSize)
            {
                yield return new SearchFilesBatch(
                    hits.ToArray(),
                    new SearchProgressStats(
                        EntriesScanned: (long)Math.Min(resultList.TotalItemCount, long.MaxValue),
                        MatchesFound: matchesFound,
                        InaccessibleCount: 0,
                        SkippedBinaryCount: 0,
                        SkippedLargeFileCount: 0,
                        OversizedLinesSkipped: 0,
                        ElapsedMs: sw.ElapsedMilliseconds,
                        EngineUsed: EngineName,
                        FallbackReason: string.Empty,
                        Truncated: truncated,
                        TruncationReason: truncated ? "max_results" : string.Empty,
                        Warnings: Array.Empty<string>()),
                    IsFinal: false);
                hits.Clear();
            }
        }

        yield return new SearchFilesBatch(
            hits.Count > 0 ? hits.ToArray() : Array.Empty<SearchFileHit>(),
            new SearchProgressStats(
                EntriesScanned: (long)Math.Min(resultList.TotalItemCount, long.MaxValue),
                MatchesFound: matchesFound,
                InaccessibleCount: 0,
                SkippedBinaryCount: 0,
                SkippedLargeFileCount: 0,
                OversizedLinesSkipped: 0,
                ElapsedMs: sw.ElapsedMilliseconds,
                EngineUsed: EngineName,
                FallbackReason: string.Empty,
                Truncated: truncated,
                TruncationReason: truncated ? "max_results" : string.Empty,
                Warnings: Array.Empty<string>()),
            IsFinal: true);
    }

    internal static Everything3SearchState BuildSearchState(SearchFilesQuery query, uint limit)
    {
        var sb = new StringBuilder();

        var roots = query.RootPaths
            .Where(r => !string.IsNullOrWhiteSpace(r) && !FileSystemPath.IsComputerRoot(r))
            .Select(NormalizeWindowsRoot)
            .ToArray();
        if (roots.Length == 1)
        {
            sb.Append('"').Append(roots[0]).Append("\\\" ");
        }
        else if (roots.Length > 1)
        {
            sb.Append('<');
            for (var i = 0; i < roots.Length; i++)
            {
                if (i > 0) sb.Append(" | ");
                sb.Append('"').Append(roots[i]).Append("\\\"");
            }

            sb.Append("> ");
        }

        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            sb.Append(SanitizeLiteralTerm(query.Query.Trim()));
        }
        else if (query.NameTermGroups.Count > 0)
        {
            var terms = query.NameTermGroups
                .SelectMany(g => g)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => SanitizeLiteralTerm(t.Trim()));
            sb.Append(string.Join(' ', terms));
        }

        var termText = !string.IsNullOrWhiteSpace(query.Query)
            ? query.Query.Trim()
            : string.Join(' ', query.NameTermGroups.SelectMany(g => g).Where(t => !string.IsNullOrWhiteSpace(t)));
        var matchCase = query.CaseSensitivity switch
        {
            CaseSensitivityMode.Sensitive => true,
            CaseSensitivityMode.Insensitive => false,
            _ => termText.Any(char.IsUpper),
        };
        var rawText = sb.ToString().Trim();
        var state = new Everything3SearchState
        {
            SearchText = rawText,
            MatchCase = matchCase,
            Regex = false,
            FoldersOnly = AdapterPathFilter.HasEffectiveFoldersOnly(query),
            ViewportOffset = 0,
            ViewportCount = limit,
        };

        state.AddPropertyRequest(Everything3PropertyId.Name)
             .AddPropertyRequest(Everything3PropertyId.Path)
             .AddPropertyRequest(Everything3PropertyId.FullPathAndName)
             .AddPropertyRequest(Everything3PropertyId.Size)
             .AddPropertyRequest(Everything3PropertyId.DateModified)
             .AddPropertyRequest(Everything3PropertyId.Attributes);

        return state;
    }

    internal static string SanitizeLiteralTerm(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var cleaned = raw.Replace("\"", string.Empty, StringComparison.Ordinal);
        if (cleaned.IndexOfAny(['|', '<', '>', ':', ' ', '!', ';']) >= 0)
        {
            return $"\"{cleaned}\"";
        }

        return cleaned;
    }

    private static string NormalizeWindowsRoot(string root) =>
        root.Trim().Replace('/', '\\').TrimEnd('\\').Replace("\"", string.Empty, StringComparison.Ordinal);

    internal static IReadOnlyList<string?> BuildInstanceCandidates(string? customInstance)
    {
        if (!string.IsNullOrWhiteSpace(customInstance))
        {
            return [customInstance.Trim()];
        }

        // Everything 1.5 Beta uses the unnamed pipe first, falling back to 1.5 Alpha's "1.5a" instance.
        return [null, "1.5a"];
    }

    private static bool DetectLegacyEverything14()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        return FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION", null) != IntPtr.Zero;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);
}
