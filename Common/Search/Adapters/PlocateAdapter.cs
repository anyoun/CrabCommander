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

public sealed record UpdatedbConfig(
    IReadOnlyList<string> PrunePaths,
    IReadOnlyList<string> PruneFilesystems,
    IReadOnlyList<string> PruneNames)
{
    public static UpdatedbConfig Empty { get; } = new(
        Array.Empty<string>(),
        Array.Empty<string>(),
        Array.Empty<string>());

    public bool IsPathPruned(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0)
        {
            normalized = "/";
        }

        foreach (var rawPruned in PrunePaths)
        {
            var pruned = rawPruned.Replace('\\', '/').TrimEnd('/');
            if (pruned.Length == 0)
            {
                continue;
            }

            if (string.Equals(normalized, pruned, StringComparison.Ordinal)
                || normalized.StartsWith(pruned + "/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsNamePruned(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || PruneNames.Count == 0)
        {
            return false;
        }

        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            foreach (var pruneName in PruneNames)
            {
                if (string.Equals(segment, pruneName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool IsFilesystemPruned(string? fsType)
    {
        if (string.IsNullOrWhiteSpace(fsType) || PruneFilesystems.Count == 0)
        {
            return false;
        }

        foreach (var pruneFs in PruneFilesystems)
        {
            if (string.Equals(fsType, pruneFs, StringComparison.OrdinalIgnoreCase)
                || fsType.StartsWith(pruneFs + ".", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

public static class UpdatedbConfParser
{
    public static UpdatedbConfig Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return UpdatedbConfig.Empty;
        }

        var prunePaths = new List<string>();
        var pruneFs = new List<string>();
        var pruneNames = new List<string>();

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line.Substring(0, eq).Trim();
            var rawValue = line.Substring(eq + 1).Trim();
            if (rawValue.Length >= 2 &&
                ((rawValue[0] == '"' && rawValue[^1] == '"') || (rawValue[0] == '\'' && rawValue[^1] == '\'')))
            {
                rawValue = rawValue.Substring(1, rawValue.Length - 2);
            }

            var tokens = rawValue.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            switch (key)
            {
                case "PRUNEPATHS":
                    prunePaths.AddRange(tokens);
                    break;
                case "PRUNEFS":
                    pruneFs.AddRange(tokens);
                    break;
                case "PRUNENAMES":
                    pruneNames.AddRange(tokens);
                    break;
            }
        }

        return new UpdatedbConfig(prunePaths, pruneFs, pruneNames);
    }
}

/// <summary>
/// Linux indexed file search adapter wrapping <c>plocate</c> (or compatible <c>mlocate</c>,
/// explicitly rejecting GNU findutils <c>locate</c>) as a safe setgid CLI subprocess.
/// </summary>
public sealed class PlocateAdapter : IIndexedSearchAdapter
{
    private const string DefaultUpdatedbConfPath = "/etc/updatedb.conf";
    private const string MountInfoPath = "/proc/self/mountinfo";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(15);

    private readonly IExternalProcessRunner _processRunner;
    private readonly Func<string?> _readUpdatedbConf;
    private readonly Func<string, bool, FileOrDirectory?> _statEntry;
    private readonly Func<string, string?> _getFilesystemType;
    private readonly Func<string, bool> _directoryExists;
    private readonly ConcurrentDictionary<string, string> _resolvedExecutables = new(StringComparer.Ordinal);
    private volatile UpdatedbConfig? _cachedConfig;

    public PlocateAdapter(
        IExternalProcessRunner? processRunner = null,
        Func<string?>? readUpdatedbConf = null,
        Func<string, FileOrDirectory?>? statEntry = null,
        Func<string, string?>? getFilesystemType = null,
        Func<string, bool>? directoryExists = null)
    {
        _processRunner = processRunner ?? ExternalProcessRunner.Shared;
        _readUpdatedbConf = readUpdatedbConf ?? ReadSystemUpdatedbConf;
        _statEntry = statEntry is not null
            ? (path, _) => statEntry(path)
            : AdapterEntryStat.TryStat;
        _getFilesystemType = getFilesystemType ?? ResolveLinuxFilesystemType;
        _directoryExists = directoryExists ?? System.IO.Directory.Exists;
    }

    public string EngineName => "plocate";

    public async Task<SearchToolStatus> ProbeAsync(
        SearchProbeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        _cachedConfig = UpdatedbConfParser.Parse(_readUpdatedbConf());

        var customKey = options.CustomPlocatePath?.Trim() ?? string.Empty;
        var candidates = !string.IsNullOrEmpty(customKey)
            ? new[] { customKey }
            : new[] { "plocate", "locate" };

        string? lastDiagnostic = null;
        string lastStatus = "not_installed";

        foreach (var candidate in candidates)
        {
            var versionResult = await _processRunner.RunCaptureAsync(
                candidate,
                ["--version"],
                ProbeTimeout,
                cancellationToken).ConfigureAwait(false);

            if (versionResult.StartFailed || versionResult.TimedOut)
            {
                lastStatus = "not_installed";
                lastDiagnostic = string.IsNullOrWhiteSpace(versionResult.StartErrorMessage)
                    ? $"'{candidate}' is not installed or could not be launched."
                    : versionResult.StartErrorMessage;
                continue;
            }

            var combinedVersion = (versionResult.StdOut + "\n" + versionResult.StdErr).Trim();
            var toolFlavor = IdentifyFlavor(combinedVersion);
            if (toolFlavor is null)
            {
                lastStatus = "unsupported_tool";
                lastDiagnostic = $"'{candidate}' is not plocate or mlocate (GNU findutils locate is not supported).";
                continue;
            }

            var firstLine = combinedVersion.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? toolFlavor;

            // Verify database readability via a 1-hit sanity query.
            var sanity = await _processRunner.RunCaptureAsync(
                candidate,
                ["-l", "1", "--", "/"],
                ProbeTimeout,
                cancellationToken).ConfigureAwait(false);

            if (sanity.StartFailed || sanity.TimedOut || sanity.ExitCode > 1 || (sanity.ExitCode == 1 && !string.IsNullOrWhiteSpace(sanity.StdErr)))
            {
                lastStatus = "index_unavailable";
                lastDiagnostic = !string.IsNullOrWhiteSpace(sanity.StdErr)
                    ? sanity.StdErr.Trim()
                    : $"'{candidate}' database is unavailable (exit code {sanity.ExitCode}).";
                continue;
            }

            _resolvedExecutables[customKey] = candidate;
            return new SearchToolStatus(
                ToolName: toolFlavor,
                ResolvedPath: candidate,
                Version: firstLine,
                IsAvailable: true,
                StatusCode: "ready",
                DiagnosticMessage: $"{toolFlavor} index is ready.");
        }

        _resolvedExecutables.TryRemove(customKey, out _);
        return new SearchToolStatus(
            ToolName: "plocate",
            ResolvedPath: customKey,
            Version: string.Empty,
            IsAvailable: false,
            StatusCode: lastStatus,
            DiagnosticMessage: lastDiagnostic ?? "plocate is not installed.");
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
            || query.MaxModifiedUtcTicks.HasValue)
        {
            fallbackReason = "metadata_filters_require_walker";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.ExcludeTypeFilter))
        {
            fallbackReason = "type_filter_requires_walker";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.TypeFilter)
            && !string.Equals(query.TypeFilter, "dirs", StringComparison.OrdinalIgnoreCase))
        {
            fallbackReason = "type_filter_requires_walker";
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

        var config = _cachedConfig ??= UpdatedbConfParser.Parse(_readUpdatedbConf());
        foreach (var root in nonComputerRoots)
        {
            if (root.Contains('*') || root.Contains('?') || root.Contains('['))
            {
                fallbackReason = "glob_root_requires_internal_walker";
                return false;
            }

            if (config.IsPathPruned(root))
            {
                fallbackReason = "updatedb_pruned_path";
                return false;
            }

            if (config.IsNamePruned(root))
            {
                fallbackReason = "updatedb_pruned_name";
                return false;
            }

            if (config.PruneFilesystems.Count > 0 && config.IsFilesystemPruned(_getFilesystemType(root)))
            {
                fallbackReason = "updatedb_pruned_fs";
                return false;
            }
        }

        var tokens = BuildSearchTokens(query, out _, out _, out var hasSlashGlob);
        if (tokens.Count == 0)
        {
            fallbackReason = "empty_query_requires_walker";
            return false;
        }

        if (query.MatchMode == PatternMatchMode.Substring && tokens.Any(t => t.IndexOfAny(['*', '?', '[']) >= 0))
        {
            fallbackReason = "substring_wildcard_requires_internal_walker";
            return false;
        }

        if (query.MatchMode == PatternMatchMode.Glob && tokens.Any(t => t.Contains('[')))
        {
            fallbackReason = "bracket_pattern_requires_internal_walker";
            return false;
        }

        if (query.MatchMode == PatternMatchMode.Glob && hasSlashGlob)
        {
            fallbackReason = "path_glob_requires_internal_walker";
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

        var customKey = query.CustomToolPath?.Trim() ?? string.Empty;
        string executable;
        if (!string.IsNullOrEmpty(customKey))
        {
            if (_resolvedExecutables.TryGetValue(customKey, out var cachedCustom))
            {
                executable = cachedCustom;
            }
            else
            {
                var versionResult = await _processRunner.RunCaptureAsync(
                    customKey,
                    ["--version"],
                    ProbeTimeout,
                    cancellationToken).ConfigureAwait(false);
                if (versionResult.StartFailed || versionResult.TimedOut)
                {
                    throw new IndexUnavailableException(
                        "plocate_unavailable",
                        string.IsNullOrWhiteSpace(versionResult.StartErrorMessage)
                            ? $"'{customKey}' is not installed or could not be launched."
                            : versionResult.StartErrorMessage);
                }

                var combinedVersion = (versionResult.StdOut + "\n" + versionResult.StdErr).Trim();
                if (IdentifyFlavor(combinedVersion) is null)
                {
                    throw new IndexUnavailableException(
                        "unsupported_tool",
                        $"'{customKey}' is not plocate or mlocate (GNU findutils locate is not supported).");
                }

                executable = customKey;
                _resolvedExecutables[customKey] = executable;
            }
        }
        else
        {
            executable = _resolvedExecutables.TryGetValue(string.Empty, out var cachedDefault) ? cachedDefault : "plocate";
        }

        var tokens = BuildSearchTokens(query, out var basenameGlobs, out var nonGlobNameTerms, out _);
        var limit = Math.Clamp(query.MaxResults <= 0 ? SearchBenchmarkConstants.IndexedCandidateLimit : query.MaxResults, 1, SearchBenchmarkConstants.IndexedCandidateLimit);
        var caseInsensitive = query.CaseSensitivity switch
        {
            CaseSensitivityMode.Sensitive => false,
            CaseSensitivityMode.Insensitive => true,
            _ => !tokens.Any(t => t.Any(char.IsUpper)),
        };

        var effectiveFoldersOnly = AdapterPathFilter.HasEffectiveFoldersOnly(query);
        var hasPostFilters = AdapterPathFilter.HasPostFilters(query) || basenameGlobs.Count > 0 || nonGlobNameTerms.Count > 0;
        var rawLimit = hasPostFilters ? Math.Min(limit * 4, 10_000) : limit;
        var singleRootScope = roots.Length == 1 && !string.Equals(roots[0].TrimEnd('/'), string.Empty, StringComparison.Ordinal)
            ? roots[0].Replace('\\', '/').TrimEnd('/') + "/"
            : null;

        var args = BuildArguments(tokens, rawLimit, caseInsensitive, singleRootScope);
        var timeout = query.TimeoutMs > 0 ? TimeSpan.FromMilliseconds(query.TimeoutMs) : SearchTimeout;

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

            if (roots.Length > 0 && !roots.Any(root => FileSystemPath.IsSameOrDescendantPath(path, root)))
            {
                continue;
            }

            if (AdapterPathFilter.IsExcludedByGlobs(path, query.ExcludeGlobs, roots))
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

            if (!query.IncludeHidden && AdapterPathFilter.IsHiddenPathOrName(entry.FullPath, entry.Name, roots: roots))
            {
                continue;
            }

            if (basenameGlobs.Count > 0 && !basenameGlobs.All(g => FileSystemName.MatchesSimpleExpression(g, entry.Name, ignoreCase: caseInsensitive)))
            {
                continue;
            }

            if (nonGlobNameTerms.Count > 0)
            {
                var nameComparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!nonGlobNameTerms.All(term => entry.Name.Contains(term, nameComparison)))
                {
                    continue;
                }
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
            else if (outcome.ExitCode == 1)
            {
                // plocate exit 1 with empty stderr means 0 matches; non-empty stderr means DB/permission failure.
                if (!string.IsNullOrWhiteSpace(outcome.StdErr))
                {
                    throw new IndexUnavailableException("plocate_index_error", outcome.StdErr.Trim());
                }
            }
            else if (outcome.ExitCode != 0)
            {
                throw new IndexUnavailableException(
                    "plocate_failed",
                    string.IsNullOrWhiteSpace(outcome.StdErr)
                        ? $"plocate exited with code {outcome.ExitCode}."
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

    internal static IReadOnlyList<string> BuildArguments(
        IReadOnlyList<string> tokens,
        int limit,
        bool caseInsensitive,
        string? rootScopePrefix = null)
    {
        var args = new List<string>(tokens.Count + 7) { "-0" };
        if (caseInsensitive)
        {
            args.Add("-i");
        }

        args.Add("-A");
        args.Add("-l");
        args.Add(limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        args.Add("--");
        foreach (var token in tokens)
        {
            args.Add(token);
        }

        if (!string.IsNullOrEmpty(rootScopePrefix))
        {
            args.Add(rootScopePrefix);
        }

        return args;
    }

    internal static string? IdentifyFlavor(string? versionOutput)
    {
        if (string.IsNullOrWhiteSpace(versionOutput))
        {
            return null;
        }

        if (versionOutput.Contains("plocate", StringComparison.OrdinalIgnoreCase))
        {
            return "plocate";
        }

        if (versionOutput.Contains("mlocate", StringComparison.OrdinalIgnoreCase))
        {
            return "mlocate";
        }

        // Explicitly reject GNU findutils locate.
        return null;
    }

    private static List<string> BuildSearchTokens(
        SearchFilesQuery query,
        out List<string> basenameGlobs,
        out List<string> nonGlobNameTerms,
        out bool hasSlashGlob)
    {
        var tokens = new List<string>();
        basenameGlobs = [];
        nonGlobNameTerms = [];
        hasSlashGlob = false;

        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            AddToken(query.Query.Trim(), query.MatchMode, tokens, basenameGlobs, nonGlobNameTerms, ref hasSlashGlob);
        }
        else
        {
            foreach (var group in query.NameTermGroups)
            {
                if (group.Count == 1 && !string.IsNullOrWhiteSpace(group[0]))
                {
                    AddToken(group[0].Trim(), query.MatchMode, tokens, basenameGlobs, nonGlobNameTerms, ref hasSlashGlob);
                }
            }
        }

        return tokens;
    }

    private static void AddToken(
        string raw,
        PatternMatchMode matchMode,
        List<string> tokens,
        List<string> basenameGlobs,
        List<string> nonGlobNameTerms,
        ref bool hasSlashGlob)
    {
        if (matchMode != PatternMatchMode.Substring && (raw.Contains('*') || raw.Contains('?')))
        {
            if (raw.Contains('/'))
            {
                hasSlashGlob = true;
            }
            else
            {
                // plocate matches globs against full paths; prepend */ so basename globs match at any depth.
                tokens.Add("*/" + raw);
                basenameGlobs.Add(raw);
                return;
            }
        }

        tokens.Add(raw);
        if (!raw.Contains('/') && !raw.Contains('\\'))
        {
            nonGlobNameTerms.Add(raw);
        }
    }

    private static string? ReadSystemUpdatedbConf()
    {
        try
        {
            return File.Exists(DefaultUpdatedbConfPath)
                ? File.ReadAllText(DefaultUpdatedbConfPath)
                : null;
        }
        catch
        {
            return null;
        }
    }

    internal static string? ParseMountInfoFilesystemType(string? mountInfoContent, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(mountInfoContent) || string.IsNullOrWhiteSpace(targetPath))
        {
            return null;
        }

        var normalized = targetPath.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0)
        {
            normalized = "/";
        }

        string? bestFsType = null;
        var bestMountLen = -1;

        foreach (var rawLine in mountInfoContent.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var sep = rawLine.IndexOf(" - ", StringComparison.Ordinal);
            if (sep <= 0)
            {
                continue;
            }

            var leftParts = rawLine[..sep].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var rightParts = rawLine[(sep + 3)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (leftParts.Length < 5 || rightParts.Length < 1)
            {
                continue;
            }

            var mountPoint = leftParts[4]
                .Replace(@"\040", " ", StringComparison.Ordinal)
                .Replace(@"\011", "\t", StringComparison.Ordinal)
                .Replace(@"\134", "\\", StringComparison.Ordinal)
                .TrimEnd('/');
            if (mountPoint.Length == 0)
            {
                mountPoint = "/";
            }

            var matches = mountPoint == "/"
                ? normalized.StartsWith('/')
                : (string.Equals(normalized, mountPoint, StringComparison.Ordinal)
                   || normalized.StartsWith(mountPoint + "/", StringComparison.Ordinal));

            if (matches && mountPoint.Length >= bestMountLen)
            {
                bestMountLen = mountPoint.Length;
                bestFsType = rightParts[0];
            }
        }

        return bestFsType;
    }

    private static string? ResolveLinuxFilesystemType(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            return File.Exists(MountInfoPath)
                ? ParseMountInfoFilesystemType(File.ReadAllText(MountInfoPath), path)
                : null;
        }
        catch
        {
            return null;
        }
    }
}
