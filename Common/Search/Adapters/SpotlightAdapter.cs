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
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Search.Internal;

namespace CrabCommander.Common.Search.Adapters;

/// <summary>
/// macOS indexed file search adapter wrapping Spotlight (<c>mdfind -0</c>) with safe MDQuery
/// escaping, hard candidate-cap termination, and blind-spot bypasses.
/// </summary>
public sealed class SpotlightAdapter : IIndexedSearchAdapter
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan VolumePositiveCacheTtl = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan VolumeNegativeCacheTtl = TimeSpan.FromSeconds(10);
    internal Func<long> GetTimestampTicks { get; set; } = Stopwatch.GetTimestamp;

    private static readonly string[] BlindSpotRoots =
    [
        "/tmp",
        "/private/tmp",
        "/var",
        "/private/var",
        "/etc",
        "/private/etc",
        "/usr",
        "/bin",
        "/sbin",
        "/opt",
        "/dev",
        "/System",
        "/Library",
    ];

    private readonly IExternalProcessRunner _processRunner;
    private readonly Func<string, bool, FileOrDirectory?> _statEntry;
    private readonly Func<string, bool> _directoryExists;
    private readonly Func<string, string?> _resolveCanonicalPath;
    private readonly Func<string, bool> _isBlindSpotPath;
    private readonly ConcurrentDictionary<string, (bool Enabled, long ExpiresAtTicks)> _volumeIndexingCache = new(StringComparer.OrdinalIgnoreCase);

    public SpotlightAdapter(
        IExternalProcessRunner? processRunner = null,
        Func<string, FileOrDirectory?>? statEntry = null,
        Func<string, bool>? directoryExists = null,
        Func<string, string?>? resolveCanonicalPath = null,
        Func<string, bool>? isBlindSpotPath = null)
    {
        _processRunner = processRunner ?? ExternalProcessRunner.Shared;
        _statEntry = statEntry is not null
            ? (path, _) => statEntry(path)
            : AdapterEntryStat.TryStat;
        _directoryExists = directoryExists ?? System.IO.Directory.Exists;
        _resolveCanonicalPath = resolveCanonicalPath ?? TryResolveCanonicalPath;
        _isBlindSpotPath = isBlindSpotPath ?? IsBlindSpotPath;
    }

    public string EngineName => "mdfind";

    public async Task<SearchToolStatus> ProbeAsync(
        SearchProbeOptions options,
        CancellationToken cancellationToken = default)
    {
        var mdutil = await _processRunner.RunCaptureAsync(
            "mdutil",
            ["-s", "/"],
            ProbeTimeout,
            cancellationToken).ConfigureAwait(false);

        if (mdutil.StartFailed || mdutil.TimedOut)
        {
            return new SearchToolStatus(
                ToolName: EngineName,
                ResolvedPath: string.Empty,
                Version: string.Empty,
                IsAvailable: false,
                StatusCode: "not_installed",
                DiagnosticMessage: string.IsNullOrWhiteSpace(mdutil.StartErrorMessage)
                    ? "Spotlight (mdutil/mdfind) is not available on this host."
                    : mdutil.StartErrorMessage);
        }

        var output = (mdutil.StdOut + "\n" + mdutil.StdErr).Trim();
        var enabled = mdutil.ExitCode == 0
            && output.Contains("Indexing enabled", StringComparison.OrdinalIgnoreCase);

        if (!enabled)
        {
            return new SearchToolStatus(
                ToolName: EngineName,
                ResolvedPath: "mdfind",
                Version: string.Empty,
                IsAvailable: false,
                StatusCode: "index_unavailable",
                DiagnosticMessage: string.IsNullOrWhiteSpace(output)
                    ? "Spotlight indexing is disabled on '/'."
                    : output);
        }

        return new SearchToolStatus(
            ToolName: EngineName,
            ResolvedPath: "mdfind",
            Version: "Spotlight",
            IsAvailable: true,
            StatusCode: "ready",
            DiagnosticMessage: "Spotlight indexing is enabled.");
    }

    public bool CanHandle(SearchFilesQuery query, out string? fallbackReason)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.RespectIgnoreFiles)
        {
            fallbackReason = "gitignore_requires_internal_walker";
            return false;
        }

        if (query.IncludeHidden)
        {
            fallbackReason = "spotlight_blind_spot";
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

        if (query.MatchMode == PatternMatchMode.Regex
            || !query.Recursive
            || query.MaxDepth > 0
            || query.FollowSymlinks
            || query.MinSizeBytes.HasValue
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

        if (!OperatingSystem.IsWindows() && query.RootPaths.Any(FileSystemPath.IsComputerRoot))
        {
            fallbackReason = "computer_root_unsupported";
            return false;
        }

        var nonComputerRoots = query.RootPaths
            .Where(r => !string.IsNullOrWhiteSpace(r) && !FileSystemPath.IsComputerRoot(r))
            .Select(AdapterPathFilter.NormalizeRootPath)
            .ToArray();
        if (nonComputerRoots.Length > 1)
        {
            fallbackReason = "multi_root_requires_internal_walker";
            return false;
        }

        foreach (var root in nonComputerRoots)
        {
            if (_isBlindSpotPath(root))
            {
                fallbackReason = "spotlight_blind_spot";
                return false;
            }

            var canonical = _resolveCanonicalPath(root);
            if (!string.IsNullOrWhiteSpace(canonical) && _isBlindSpotPath(canonical))
            {
                fallbackReason = "spotlight_blind_spot";
                return false;
            }
        }

        var terms = BuildQueryTerms(query);
        if (terms.Count == 0)
        {
            fallbackReason = "empty_query_requires_walker";
            return false;
        }

        if (query.MatchMode == PatternMatchMode.Glob
            && terms.Any(t => t.Trim('*', '?').Length == 0))
        {
            fallbackReason = "wildcard_only_requires_walker";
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

        if (!OperatingSystem.IsWindows() && query.RootPaths.Any(FileSystemPath.IsComputerRoot))
        {
            throw new DirectoryNotFoundException($"Search root directory not found: '{FileSystemPath.ComputerRootPath}'.");
        }

        var roots = query.RootPaths
            .Where(r => !string.IsNullOrWhiteSpace(r) && !FileSystemPath.IsComputerRoot(r))
            .Select(AdapterPathFilter.NormalizeRootPath)
            .ToArray();
        AdapterPathFilter.EnsureRootsExist(roots, _directoryExists);

        var scopeRootList = new List<string>(roots.Length * 2);
        string? singleCanonicalRoot = null;
        foreach (var root in roots)
        {
            if (!scopeRootList.Contains(root, StringComparer.Ordinal))
            {
                scopeRootList.Add(root);
            }

            var canonical = _resolveCanonicalPath(root);
            if (!string.IsNullOrWhiteSpace(canonical))
            {
                if (roots.Length == 1)
                {
                    singleCanonicalRoot = canonical;
                }

                if (!scopeRootList.Contains(canonical, StringComparer.Ordinal))
                {
                    scopeRootList.Add(canonical);
                }
            }
        }

        var scopeRoots = scopeRootList.ToArray();
        var effectiveOnlyInRoot = roots.Length == 1 ? (singleCanonicalRoot ?? roots[0]) : null;
        if (effectiveOnlyInRoot is not null && TryGetExternalVolumeRoot(effectiveOnlyInRoot) is { } volumeRoot)
        {
            await EnsureVolumeIndexedAsync(volumeRoot, cancellationToken).ConfigureAwait(false);
        }

        var limit = Math.Clamp(
            query.MaxResults <= 0 ? SearchBenchmarkConstants.IndexedCandidateLimit : query.MaxResults,
            1,
            SearchBenchmarkConstants.IndexedCandidateLimit);
        var effectiveFoldersOnly = AdapterPathFilter.HasEffectiveFoldersOnly(query);
        var terms = BuildQueryTerms(query);
        var basenameGlobs = query.MatchMode == PatternMatchMode.Glob
            ? terms.Where(t => t.Contains('*') || t.Contains('?')).ToArray()
            : Array.Empty<string>();
        var mdQuery = BuildMdQueryForTerms(terms, query.CaseSensitivity, effectiveFoldersOnly, query.MatchMode);
        var executable = !string.IsNullOrWhiteSpace(query.CustomToolPath)
            ? query.CustomToolPath.Trim()
            : "mdfind";

        var args = new List<string>(4) { "-0" };
        if (effectiveOnlyInRoot is not null)
        {
            args.Add("-onlyin");
            args.Add(effectiveOnlyInRoot);
        }

        args.Add(mdQuery);

        var timeout = query.TimeoutMs > 0 ? TimeSpan.FromMilliseconds(query.TimeoutMs) : SearchTimeout;
        var hasPostFilters = AdapterPathFilter.HasPostFilters(query) || basenameGlobs.Length > 0;
        var rawLimit = hasPostFilters ? Math.Min(limit * 4, 10_000) : limit;
        var hits = new List<SearchFileHit>(SearchBenchmarkConstants.FileSearchBatchSize);
        long entriesScanned = 0;
        long totalMatches = 0;
        var truncated = false;
        var truncationReason = string.Empty;
        var hitMatchLimit = false;
        NullDelimitedStreamOutcome? outcome = null;

        await foreach (var item in _processRunner.StreamNullDelimitedAsync(
            executable,
            args,
            rawLimit,
            timeout,
            cancellationToken).ConfigureAwait(false))
        {
            if (item.FinalOutcome is not null)
            {
                outcome = item.FinalOutcome;
                break;
            }

            if (string.IsNullOrEmpty(item.Value))
            {
                continue;
            }

            entriesScanned++;
            var path = item.Value;
            if (scopeRoots.Length > 0 && !scopeRoots.Any(r => FileSystemPath.IsSameOrDescendantPath(path, r)))
            {
                continue;
            }

            if (roots.Length == 1
                && singleCanonicalRoot is not null
                && !string.Equals(singleCanonicalRoot, roots[0], StringComparison.Ordinal)
                && !FileSystemPath.IsSameOrDescendantPath(path, roots[0])
                && FileSystemPath.TryRewritePathPrefix(path, singleCanonicalRoot, roots[0], out var logicalPath))
            {
                path = logicalPath;
            }

            if (AdapterPathFilter.IsExcludedByGlobs(path, query.ExcludeGlobs, scopeRoots))
            {
                continue;
            }

            var entry = _statEntry(path, query.FollowSymlinks);
            if (entry is null)
            {
                continue;
            }

            var isDir = entry.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory;
            if (effectiveFoldersOnly && !isDir)
            {
                continue;
            }

            if (!query.IncludeHidden && AdapterPathFilter.IsHiddenPathOrName(entry.FullPath, entry.Name, roots: scopeRoots))
            {
                continue;
            }

            if (basenameGlobs.Length > 0 && !MatchesAllBasenameGlobs(entry.Name, basenameGlobs, query.CaseSensitivity))
            {
                continue;
            }

            if (query.IncludeGlobs.Count > 0 && !AdapterPathFilter.MatchesAnyGlob(entry.Name, query.IncludeGlobs, query.CaseSensitivity))
            {
                continue;
            }

            if (query.ExcludeNameGlobs.Count > 0 && AdapterPathFilter.MatchesAnyGlob(entry.Name, query.ExcludeNameGlobs, query.CaseSensitivity))
            {
                continue;
            }

            var (score, matched) = SearchRanker.Score(
                entry.FullPath,
                entry.Name,
                isDir,
                query.Query,
                query.NameTermGroups,
                query.ActiveDirectoryHint);

            hits.Add(new SearchFileHit(entry, score, matched));
            totalMatches++;

            if (totalMatches >= limit)
            {
                hitMatchLimit = true;
                truncated = true;
                truncationReason = "max_results";
                break;
            }

            if (hits.Count >= SearchBenchmarkConstants.FileSearchBatchSize)
            {
                yield return new SearchFilesBatch(
                    hits.ToArray(),
                    new SearchProgressStats(
                        EntriesScanned: entriesScanned,
                        MatchesFound: totalMatches,
                        InaccessibleCount: 0,
                        SkippedBinaryCount: 0,
                        SkippedLargeFileCount: 0,
                        OversizedLinesSkipped: 0,
                        ElapsedMs: sw.ElapsedMilliseconds,
                        EngineUsed: EngineName,
                        FallbackReason: string.Empty,
                        Truncated: false,
                        TruncationReason: string.Empty,
                        Warnings: Array.Empty<string>()),
                    IsFinal: false);
                hits.Clear();
            }
        }

        if (!hitMatchLimit && outcome is not null)
        {
            if (outcome.TimedOut)
            {
                truncated = true;
                truncationReason = "timeout";
            }
            else if (outcome.LimitReached)
            {
                truncated = true;
                truncationReason = "max_results";
            }
            else if (outcome.ExitCode != 0)
            {
                throw new IndexUnavailableException(
                    "mdfind_failed",
                    string.IsNullOrWhiteSpace(outcome.StdErr)
                        ? $"mdfind exited with code {outcome.ExitCode}."
                        : outcome.StdErr.Trim());
            }
        }

        yield return new SearchFilesBatch(
            hits.Count > 0 ? hits.ToArray() : Array.Empty<SearchFileHit>(),
            new SearchProgressStats(
                EntriesScanned: entriesScanned,
                MatchesFound: totalMatches,
                InaccessibleCount: 0,
                SkippedBinaryCount: 0,
                SkippedLargeFileCount: 0,
                OversizedLinesSkipped: 0,
                ElapsedMs: sw.ElapsedMilliseconds,
                EngineUsed: EngineName,
                FallbackReason: string.Empty,
                Truncated: truncated,
                TruncationReason: truncationReason,
                Warnings: Array.Empty<string>()),
            IsFinal: true);
    }

    public static string BuildMdQuery(
        string query,
        CaseSensitivityMode caseSensitivity,
        bool foldersOnly,
        PatternMatchMode matchMode = PatternMatchMode.Substring)
    {
        var safeQuery = query ?? string.Empty;
        var caseFlag = caseSensitivity switch
        {
            CaseSensitivityMode.Sensitive => "d",
            CaseSensitivityMode.Insensitive => "cd",
            _ => safeQuery.Any(char.IsUpper) ? "d" : "cd",
        };

        var hasWildcards = safeQuery.Contains('*') || safeQuery.Contains('?');
        string clause;
        if (matchMode == PatternMatchMode.Glob && hasWildcards)
        {
            clause = BuildGlobMdQueryClause(safeQuery, caseFlag);
        }
        else
        {
            clause = $"kMDItemFSName == \"*{EscapeMdQueryLiteral(safeQuery)}*\"{caseFlag}";
        }

        if (foldersOnly)
        {
            clause += " && kMDItemContentTypeTree == \"public.directory\"";
        }

        return clause;
    }

    private static string BuildGlobMdQueryClause(string pattern, string caseFlag)
    {
        var startsWithStar = pattern.StartsWith('*');
        var endsWithStar = pattern.EndsWith('*');
        var core = pattern.Trim('*');
        if (core.Length == 0)
        {
            return $"kMDItemFSName == \"*\"{caseFlag}";
        }

        if (!core.Contains('*') && !core.Contains('?') && !startsWithStar && !endsWithStar)
        {
            return $"kMDItemFSName == \"{EscapeMdQueryLiteral(core)}\"{caseFlag}";
        }

        if (!pattern.Contains('?') && !core.Contains('*'))
        {
            var prefix = startsWithStar ? "*" : string.Empty;
            var suffix = endsWithStar ? "*" : string.Empty;
            return $"kMDItemFSName == \"{prefix}{EscapeMdQueryLiteral(core)}{suffix}\"{caseFlag}";
        }

        // macOS mdfind silently drops or returns 0 hits for '?' and interior '*' wildcards.
        // Decompose into reliable prefix / suffix / substring clauses ANDed together; SearchAsync
        // post-filters entry.Name with FileSystemName.MatchesSimpleExpression.
        var clauses = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var idx = 0;
        while (idx < pattern.Length)
        {
            while (idx < pattern.Length && pattern[idx] is '*' or '?')
            {
                idx++;
            }

            if (idx >= pattern.Length)
            {
                break;
            }

            var segStart = idx;
            while (idx < pattern.Length && pattern[idx] is not ('*' or '?'))
            {
                idx++;
            }

            var segLen = idx - segStart;
            if (segLen <= 0)
            {
                continue;
            }

            var seg = EscapeMdQueryLiteral(pattern.Substring(segStart, segLen));
            string part;
            if (segStart == 0)
            {
                part = $"kMDItemFSName == \"{seg}*\"{caseFlag}";
            }
            else if (segStart + segLen == pattern.Length)
            {
                part = $"kMDItemFSName == \"*{seg}\"{caseFlag}";
            }
            else
            {
                part = $"kMDItemFSName == \"*{seg}*\"{caseFlag}";
            }

            if (seen.Add(part))
            {
                clauses.Add(part);
            }
        }

        return clauses.Count > 0
            ? string.Join(" && ", clauses)
            : $"kMDItemFSName == \"*\"{caseFlag}";
    }

    private static string BuildMdQueryForTerms(
        IReadOnlyList<string> terms,
        CaseSensitivityMode caseSensitivity,
        bool foldersOnly,
        PatternMatchMode matchMode)
    {
        if (terms.Count == 1)
        {
            return BuildMdQuery(terms[0], caseSensitivity, foldersOnly, matchMode);
        }

        var parts = terms.Select(t => BuildMdQuery(t, caseSensitivity, foldersOnly: false, matchMode));
        var combined = string.Join(" && ", parts);
        if (foldersOnly)
        {
            combined += " && kMDItemContentTypeTree == \"public.directory\"";
        }

        return combined;
    }

    private static List<string> BuildQueryTerms(SearchFilesQuery query)
    {
        var terms = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            terms.Add(query.Query.Trim());
        }
        else
        {
            foreach (var group in query.NameTermGroups)
            {
                if (group.Count == 1 && !string.IsNullOrWhiteSpace(group[0]))
                {
                    terms.Add(group[0].Trim());
                }
            }
        }

        return terms;
    }

    public static string EscapeMdQueryLiteral(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("*", "\\*", StringComparison.Ordinal)
            .Replace("?", "\\?", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal);
    }

    public static string EscapeMdQueryGlob(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal);
    }

    private static bool MatchesAllBasenameGlobs(
        string name,
        IReadOnlyList<string> globs,
        CaseSensitivityMode caseSensitivity)
    {
        foreach (var glob in globs)
        {
            var ignoreCase = caseSensitivity switch
            {
                CaseSensitivityMode.Sensitive => false,
                CaseSensitivityMode.Insensitive => true,
                _ => !glob.Any(char.IsUpper),
            };
            if (!FileSystemName.MatchesSimpleExpression(glob, name, ignoreCase: ignoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private async Task EnsureVolumeIndexedAsync(string volumeRoot, CancellationToken cancellationToken)
    {
        var nowTicks = GetTimestampTicks();
        if (_volumeIndexingCache.TryGetValue(volumeRoot, out var cached)
            && nowTicks < cached.ExpiresAtTicks)
        {
            if (!cached.Enabled)
            {
                throw new IndexUnavailableException(
                    "spotlight_volume_unindexed",
                    $"Spotlight indexing is disabled on '{volumeRoot}'.");
            }

            return;
        }

        var mdutil = await _processRunner.RunCaptureAsync(
            "mdutil",
            ["-s", volumeRoot],
            ProbeTimeout,
            cancellationToken).ConfigureAwait(false);

        var output = (mdutil.StdOut + "\n" + mdutil.StdErr).Trim();
        var enabled = !mdutil.StartFailed
            && !mdutil.TimedOut
            && mdutil.ExitCode == 0
            && output.Contains("Indexing enabled", StringComparison.OrdinalIgnoreCase);

        if (enabled)
        {
            var positiveExpiresAt = GetTimestampTicks() + (long)(VolumePositiveCacheTtl.TotalSeconds * Stopwatch.Frequency);
            _volumeIndexingCache[volumeRoot] = (true, positiveExpiresAt);
            return;
        }

        var expiresAt = GetTimestampTicks() + (long)(VolumeNegativeCacheTtl.TotalSeconds * Stopwatch.Frequency);
        _volumeIndexingCache[volumeRoot] = (false, expiresAt);
        var reason = string.IsNullOrWhiteSpace(output)
            ? $"Spotlight indexing is disabled on '{volumeRoot}'."
            : output;
        throw new IndexUnavailableException("spotlight_volume_unindexed", reason);
    }

    internal static string? TryGetExternalVolumeRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Replace('\\', '/').TrimEnd('/');
        const string volumesPrefix = "/Volumes/";
        if (!normalized.StartsWith(volumesPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var remainder = normalized[volumesPrefix.Length..];
        if (remainder.Length == 0)
        {
            return null;
        }

        var slashIdx = remainder.IndexOf('/');
        var volumeName = slashIdx >= 0 ? remainder[..slashIdx] : remainder;
        return volumeName.Length > 0 ? volumesPrefix + volumeName : null;
    }

    internal static string? TryResolveCanonicalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] != '/')
        {
            return null;
        }

        var current = path.TrimEnd('/');
        if (current.Length == 0)
        {
            return null;
        }

        if (!SymlinkUtility.TryGetRealPath(current, out var resolved))
        {
            return null;
        }

        return string.Equals(resolved, current, StringComparison.Ordinal) ? null : resolved;
    }

    internal static bool IsBlindSpotPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0)
        {
            return false;
        }

        foreach (var root in BlindSpotRoots)
        {
            if (string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // ~/Library/Preferences is not indexed by Spotlight, whereas ~/Library/CloudStorage and
        // ~/Library/Mobile Documents are indexed.
        if (segments.Length >= 4
            && string.Equals(segments[0], "Users", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "Library", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "Preferences", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var segment in segments)
        {
            if (segment.StartsWith('.') && segment is not ("." or ".."))
            {
                return true;
            }
        }

        return false;
    }
}
