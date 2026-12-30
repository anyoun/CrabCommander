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

namespace CrabCommander.Common.Search;

public enum SearchBackendMode
{
    Auto = 0,
    ExternalOnly = 1,
    InternalOnly = 2,
}

public enum PatternMatchMode
{
    Glob = 0,
    Substring = 1,
    Regex = 2,
    Fuzzy = 3,
}

public enum CaseSensitivityMode
{
    Smart = 0,
    Insensitive = 1,
    Sensitive = 2,
}

public enum SearchSyntaxTokenKind
{
    Tag = 0,
    Operator = 1,
    Value = 2,
    Exclusion = 3,
    QuotedPhrase = 4,
    BareTerm = 5,
    AndKeyword = 6,
    Error = 7,
}

public sealed record SearchToolStatus(
    string ToolName,
    string ResolvedPath,
    string Version,
    bool IsAvailable,
    string StatusCode,
    string DiagnosticMessage);

public sealed record SearchCapabilities(
    string HostOs,
    SearchToolStatus IndexedSearch,
    SearchToolStatus FullTextSearch)
{
    public static SearchCapabilities InternalOnlyDefault { get; } = new(
        HostOs: OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
        IndexedSearch: new SearchToolStatus(
            ToolName: "internal",
            ResolvedPath: string.Empty,
            Version: string.Empty,
            IsAvailable: false,
            StatusCode: "internal-only",
            DiagnosticMessage: "Using built-in .NET search engine."),
        FullTextSearch: new SearchToolStatus(
            ToolName: "internal",
            ResolvedPath: string.Empty,
            Version: ".NET 10 SIMD",
            IsAvailable: true,
            StatusCode: "ready",
            DiagnosticMessage: "Built-in .NET 10 SIMD + NonBacktracking content search engine."));
}

public sealed record SearchProbeOptions(
    bool ForceRefresh = false,
    string CustomPlocatePath = "",
    string CustomEverythingInstance = "");

public static class SearchBenchmarkConstants
{
    public const int LocalIndexedDebounceMs = 70;
    public const int RemoteOrInternalDebounceMs = 150;
    public const int FileSearchBatchSize = 256;
    public const int ContentSearchBatchSize = 64;
    public const int IndexedCandidateLimit = 2000;
}

public sealed record SearchFilesQuery
{
    public IReadOnlyList<string> RootPaths { get; init; } = Array.Empty<string>();

    public string ActiveDirectoryHint { get; init; } = string.Empty;

    public string Query { get; init; } = string.Empty;

    public PatternMatchMode MatchMode { get; init; } = PatternMatchMode.Glob;

    public CaseSensitivityMode CaseSensitivity { get; init; } = CaseSensitivityMode.Smart;

    public SearchBackendMode BackendMode { get; init; } = SearchBackendMode.Auto;

    public bool Recursive { get; init; } = true;

    public int MaxDepth { get; init; } = 0;

    public bool FoldersOnly { get; init; } = false;

    public bool IncludeHidden { get; init; } = false;

    public bool RespectIgnoreFiles { get; init; } = true;

    public bool FollowSymlinks { get; init; } = false;

    public IReadOnlyList<string> IncludeGlobs { get; init; } = Array.Empty<string>();

    public IReadOnlyList<IReadOnlyList<string>> NameTermGroups { get; init; } = Array.Empty<IReadOnlyList<string>>();

    public IReadOnlyList<string> IncludePathPrefixes { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ExcludeGlobs { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ExcludeNameGlobs { get; init; } = Array.Empty<string>();

    public long? MinSizeBytes { get; init; }

    public long? MaxSizeBytes { get; init; }

    public long? MinModifiedUtcTicks { get; init; }

    public long? MaxModifiedUtcTicks { get; init; }

    public string TypeFilter { get; init; } = string.Empty;

    public string ExcludeTypeFilter { get; init; } = string.Empty;

    public int MaxResults { get; init; } = 2000;

    public int TimeoutMs { get; init; } = 0;

    public string CustomToolPath { get; init; } = string.Empty;

    public string CustomEverythingInstance { get; init; } = string.Empty;
}

public sealed record SearchFileHit(
    FileOrDirectory Entry,
    int RankScore,
    IReadOnlyList<int> MatchedIndices);

public sealed record SearchProgressStats(
    long EntriesScanned,
    long MatchesFound,
    long InaccessibleCount,
    long SkippedBinaryCount,
    long SkippedLargeFileCount,
    long OversizedLinesSkipped,
    long ElapsedMs,
    string EngineUsed,
    string FallbackReason,
    bool Truncated,
    string TruncationReason,
    IReadOnlyList<string> Warnings)
{
    public SearchProgressStats()
        : this(0, 0, 0, 0, 0, 0, 0, "internal", string.Empty, false, string.Empty, Array.Empty<string>())
    {
    }
}

public sealed record SearchFilesBatch(
    IReadOnlyList<SearchFileHit> Hits,
    SearchProgressStats Progress,
    bool IsFinal);

public sealed record SearchContentQuery
{
    public const long DefaultMaxFileSizeBytes = 10L * 1024L * 1024L;

    public IReadOnlyList<string> RootPaths { get; init; } = Array.Empty<string>();

    public string Query { get; init; } = string.Empty;

    public bool IsRegex { get; init; } = false;

    public CaseSensitivityMode CaseSensitivity { get; init; } = CaseSensitivityMode.Smart;

    public bool WholeWord { get; init; } = false;

    public bool Recursive { get; init; } = true;

    public int MaxDepth { get; init; } = 0;

    public IReadOnlyList<string> IncludeGlobs { get; init; } = Array.Empty<string>();

    public IReadOnlyList<IReadOnlyList<string>> NameTermGroups { get; init; } = Array.Empty<IReadOnlyList<string>>();

    public IReadOnlyList<string> IncludePathPrefixes { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ExcludeGlobs { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ExcludeNameGlobs { get; init; } = Array.Empty<string>();

    public bool IncludeHidden { get; init; } = false;

    public bool RespectIgnoreFiles { get; init; } = true;

    public bool FollowSymlinks { get; init; } = false;

    public bool IncludeBinary { get; init; } = false;

    public int ContextLines { get; init; } = 0;

    public long? MinSizeBytes { get; init; }

    public long? MaxSizeBytes { get; init; }

    public long MaxFileSizeBytes { get; init; } = DefaultMaxFileSizeBytes;

    public long? MinModifiedUtcTicks { get; init; }

    public long? MaxModifiedUtcTicks { get; init; }

    public string TypeFilter { get; init; } = string.Empty;

    public string ExcludeTypeFilter { get; init; } = string.Empty;

    public int MaxMatchesPerFile { get; init; } = 200;

    public int MaxTotalMatches { get; init; } = 10_000;

    public int MaxFiles { get; init; } = 2_000;

    public int TimeoutMs { get; init; } = 0;
}

public sealed record SubmatchSpan(int CharStart, int CharLength);

public sealed record ContentLineMatch(
    int LineNumber,
    long AbsoluteByteOffset,
    string LineText,
    bool LineTruncated,
    bool IsContext,
    IReadOnlyList<SubmatchSpan> Submatches);

public sealed record SearchContentFileResult(
    FileOrDirectory File,
    IReadOnlyList<ContentLineMatch> Lines,
    int TotalMatchesInFile,
    bool PerFileCapReached,
    long? BinaryOffset);

public sealed record SearchContentBatch(
    IReadOnlyList<SearchContentFileResult> Files,
    SearchProgressStats Progress,
    bool IsFinal);
