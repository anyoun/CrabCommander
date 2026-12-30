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
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CrabCommander.Common.Search;

public sealed record SearchSyntaxSpan(int Start, int Length, SearchSyntaxTokenKind Kind);

public sealed record SearchValidationError(int Start, int Length, string Code, string Message);

public sealed record ParsedSearchQuery
{
    public string RawQuery { get; init; } = string.Empty;

    public bool HasContentQuery { get; init; }

    public bool HasContentFacet { get; init; }

    public string ContentPattern { get; init; } = string.Empty;

    public bool IsContentRegex { get; init; }

    public IReadOnlyList<IReadOnlyList<string>> NameTermGroups { get; init; } = Array.Empty<IReadOnlyList<string>>();

    public IReadOnlyList<IReadOnlyList<string>> ExtensionOrGroups { get; init; } = Array.Empty<IReadOnlyList<string>>();

    public IReadOnlyList<string> IncludePathPrefixes { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ExcludePathPrefixes { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ExcludeNamePatterns { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> IncludeTypes { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ExcludeTypes { get; init; } = Array.Empty<string>();

    public long? MinSizeBytes { get; init; }

    public long? MaxSizeBytes { get; init; }

    public long? MinModifiedUtcTicks { get; init; }

    public long? MaxModifiedUtcTicks { get; init; }

    public bool Recursive { get; init; } = true;

    public bool RespectIgnoreFiles { get; init; } = true;

    public bool IncludeHidden { get; init; } = false;

    public bool FollowSymlinks { get; init; } = false;

    public CaseSensitivityMode CaseSensitivity { get; init; } = CaseSensitivityMode.Smart;

    public bool IncludeBinary { get; init; } = false;

    public bool? RegexToggle { get; init; }

    public IReadOnlyList<SearchSyntaxSpan> SyntaxSpans { get; init; } = Array.Empty<SearchSyntaxSpan>();

    public IReadOnlyList<SearchValidationError> Errors { get; init; } = Array.Empty<SearchValidationError>();

    public bool IsValid => Errors.Count == 0;

    public SearchFilesQuery ToSearchFilesQuery(
        IReadOnlyList<string>? rootPaths = null,
        string activeDirectoryHint = "",
        SearchBackendMode backendMode = SearchBackendMode.Auto,
        int maxResults = 2000,
        int timeoutMs = 0,
        string customToolPath = "",
        string customEverythingInstance = "")
    {
        var includeGlobs = BuildIncludeGlobs();
        var hasWildcards = HasAnyGlobWildcard(NameTermGroups);
        var matchMode = NameTermGroups.Count > 0 && !hasWildcards
            ? PatternMatchMode.Substring
            : PatternMatchMode.Glob;

        var primaryQuery = NameTermGroups.Count == 1 && NameTermGroups[0].Count == 1
            ? NameTermGroups[0][0]
            : string.Empty;

        var foldersOnly = IncludeTypes.Count > 0 && IncludeTypes.All(t => t == "dirs");

        return new SearchFilesQuery
        {
            RootPaths = rootPaths ?? Array.Empty<string>(),
            ActiveDirectoryHint = activeDirectoryHint ?? string.Empty,
            Query = primaryQuery,
            MatchMode = matchMode,
            CaseSensitivity = CaseSensitivity,
            BackendMode = backendMode,
            Recursive = Recursive,
            MaxDepth = Recursive ? 0 : 1,
            FoldersOnly = foldersOnly,
            IncludeHidden = IncludeHidden,
            RespectIgnoreFiles = RespectIgnoreFiles,
            FollowSymlinks = FollowSymlinks,
            IncludeGlobs = includeGlobs,
            NameTermGroups = NameTermGroups,
            IncludePathPrefixes = IncludePathPrefixes,
            ExcludeGlobs = ExcludePathPrefixes,
            ExcludeNameGlobs = ExcludeNamePatterns,
            MinSizeBytes = MinSizeBytes,
            MaxSizeBytes = MaxSizeBytes,
            MinModifiedUtcTicks = MinModifiedUtcTicks,
            MaxModifiedUtcTicks = MaxModifiedUtcTicks,
            TypeFilter = string.Join(',', IncludeTypes),
            ExcludeTypeFilter = string.Join(',', ExcludeTypes),
            MaxResults = maxResults,
            TimeoutMs = timeoutMs,
            CustomToolPath = customToolPath ?? string.Empty,
            CustomEverythingInstance = customEverythingInstance ?? string.Empty,
        };
    }

    public SearchContentQuery ToSearchContentQuery(
        IReadOnlyList<string>? rootPaths = null,
        bool wholeWord = false,
        int contextLines = 0,
        long maxFileSizeBytes = SearchContentQuery.DefaultMaxFileSizeBytes,
        int maxMatchesPerFile = 200,
        int maxTotalMatches = 10_000,
        int maxFiles = 2_000,
        int timeoutMs = 0)
    {
        return new SearchContentQuery
        {
            RootPaths = rootPaths ?? Array.Empty<string>(),
            Query = ContentPattern,
            IsRegex = IsContentRegex,
            CaseSensitivity = CaseSensitivity,
            WholeWord = wholeWord,
            Recursive = Recursive,
            MaxDepth = Recursive ? 0 : 1,
            IncludeGlobs = BuildIncludeGlobs(),
            NameTermGroups = NameTermGroups,
            IncludePathPrefixes = IncludePathPrefixes,
            ExcludeGlobs = ExcludePathPrefixes,
            ExcludeNameGlobs = ExcludeNamePatterns,
            IncludeHidden = IncludeHidden,
            RespectIgnoreFiles = RespectIgnoreFiles,
            FollowSymlinks = FollowSymlinks,
            IncludeBinary = IncludeBinary,
            ContextLines = contextLines,
            MinSizeBytes = MinSizeBytes,
            MaxSizeBytes = MaxSizeBytes,
            MaxFileSizeBytes = maxFileSizeBytes,
            MinModifiedUtcTicks = MinModifiedUtcTicks,
            MaxModifiedUtcTicks = MaxModifiedUtcTicks,
            TypeFilter = string.Join(',', IncludeTypes),
            ExcludeTypeFilter = string.Join(',', ExcludeTypes),
            MaxMatchesPerFile = maxMatchesPerFile,
            MaxTotalMatches = maxTotalMatches,
            MaxFiles = maxFiles,
            TimeoutMs = timeoutMs,
        };
    }

    private IReadOnlyList<string> BuildIncludeGlobs()
    {
        if (ExtensionOrGroups.Count == 0)
        {
            return Array.Empty<string>();
        }

        var globs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in ExtensionOrGroups)
        {
            foreach (var ext in group)
            {
                if (string.IsNullOrWhiteSpace(ext))
                {
                    continue;
                }

                var normalized = ext.Trim().TrimStart('*', '.').ToLowerInvariant();
                if (normalized.Length == 0)
                {
                    continue;
                }

                var glob = "*." + normalized;
                if (seen.Add(glob))
                {
                    globs.Add(glob);
                }
            }
        }

        return globs;
    }

    private static bool HasAnyGlobWildcard(IReadOnlyList<IReadOnlyList<string>> groups)
    {
        foreach (var group in groups)
        {
            foreach (var term in group)
            {
                if (term.Contains('*') || term.Contains('?'))
                {
                    return true;
                }
            }
        }

        return false;
    }
}

public static class SearchQueryParser
{
    private static readonly Dictionary<string, string> TypeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["file"] = "files",
        ["files"] = "files",
        ["dir"] = "dirs",
        ["dirs"] = "dirs",
        ["folder"] = "dirs",
        ["folders"] = "dirs",
        ["directory"] = "dirs",
        ["directories"] = "dirs",
        ["symlink"] = "symlinks",
        ["symlinks"] = "symlinks",
        ["link"] = "symlinks",
        ["links"] = "symlinks",
        ["code"] = "code",
        ["image"] = "image",
        ["images"] = "image",
        ["img"] = "image",
        ["photo"] = "image",
        ["photos"] = "image",
        ["video"] = "video",
        ["videos"] = "video",
        ["vid"] = "video",
        ["audio"] = "audio",
        ["aud"] = "audio",
        ["music"] = "audio",
        ["document"] = "document",
        ["documents"] = "document",
        ["doc"] = "document",
        ["docs"] = "document",
        ["spreadsheet"] = "spreadsheet",
        ["spreadsheets"] = "spreadsheet",
        ["sheet"] = "spreadsheet",
        ["presentation"] = "presentation",
        ["presentations"] = "presentation",
        ["archive"] = "archive",
        ["archives"] = "archive",
        ["executable"] = "executable",
        ["executables"] = "executable",
        ["exe"] = "executable",
        ["exec"] = "executable",
        ["library"] = "library",
        ["libraries"] = "library",
        ["lib"] = "library",
        ["generic"] = "generic",
        ["genericfile"] = "generic",
        ["other"] = "generic",
    };

    private enum FacetKind
    {
        None,
        Content,
        Regex,
        Name,
        Ext,
        Path,
        Size,
        Modified,
        Type,
        Subfolders,
        GitIgnore,
        Hidden,
        Symlinks,
        Case,
        Binary,
        ExcludePath,
        ExcludeName,
        ExcludeExt,
        ExcludeType,
    }

    private sealed record RawToken(
        int Start,
        int Length,
        string Text,
        string UnquotedText,
        bool WasQuoted);

    public static ParsedSearchQuery Parse(string? rawQuery, DateTimeOffset? utcNow = null)
    {
        var query = rawQuery ?? string.Empty;
        var now = utcNow ?? DateTimeOffset.UtcNow;

        if (string.IsNullOrWhiteSpace(query))
        {
            return new ParsedSearchQuery { RawQuery = query };
        }

        var tokens = Tokenize(query);
        var spans = new List<SearchSyntaxSpan>(tokens.Count * 2);
        var errors = new List<SearchValidationError>();

        var nameTermGroups = new List<IReadOnlyList<string>>();
        var extensionOrGroups = new List<IReadOnlyList<string>>();
        var includePathPrefixes = new List<string>();
        var excludePathPrefixes = new List<string>();
        var excludeNamePatterns = new List<string>();
        var includeTypes = new List<string>();
        var excludeTypes = new List<string>();

        var hasContentFacet = false;
        var contentPattern = string.Empty;
        var contentSpanIndex = -1;
        var typeSpanIndices = new List<int>();
        var isExplicitRegexPattern = false;
        bool? regexToggle = null;

        long? minSizeBytes = null;
        long? maxSizeBytes = null;
        long? minModifiedUtcTicks = null;
        long? maxModifiedUtcTicks = null;

        var recursive = true;
        var respectIgnoreFiles = true;
        var includeHidden = false;
        var followSymlinks = false;
        var caseSensitivity = CaseSensitivityMode.Smart;
        var includeBinary = false;

        List<string>? activeListGroup = null;
        FacetKind activeListFacet = FacetKind.None;

        var i = 0;
        while (i < tokens.Count)
        {
            var token = tokens[i];

            if (!token.WasQuoted && token.Text == "AND")
            {
                spans.Add(new SearchSyntaxSpan(token.Start, token.Length, SearchSyntaxTokenKind.AndKeyword));
                activeListGroup = null;
                activeListFacet = FacetKind.None;
                i++;
                continue;
            }

            if (!token.WasQuoted && token.Text == "OR" && activeListFacet != FacetKind.None)
            {
                spans.Add(new SearchSyntaxSpan(token.Start, token.Length, SearchSyntaxTokenKind.Operator));
                i++;
                if (i < tokens.Count)
                {
                    var next = tokens[i];
                    if (TryIdentifyFacet(next, out _, out _, out _) || next.Text is "AND" or "OR")
                    {
                        activeListGroup = null;
                        activeListFacet = FacetKind.None;
                        continue;
                    }

                    var spanStartBefore = spans.Count;
                    AppendFacetValues(
                        activeListFacet,
                        next,
                        0,
                        spans,
                        errors,
                        activeListGroup,
                        includePathPrefixes,
                        excludePathPrefixes,
                        excludeNamePatterns,
                        includeTypes,
                        excludeTypes);
                    if (activeListFacet == FacetKind.Type)
                    {
                        for (var s = spanStartBefore; s < spans.Count; s++)
                        {
                            typeSpanIndices.Add(s);
                        }
                    }
                    i++;
                }

                continue;
            }

            if (!token.WasQuoted && token.Text == "OR")
            {
                spans.Add(new SearchSyntaxSpan(token.Start, token.Length, SearchSyntaxTokenKind.Error));
                errors.Add(new SearchValidationError(
                    token.Start,
                    token.Length,
                    "invalid_or_operator",
                    "'OR' is only supported within facet value lists (for example 'ext:cs OR ts' or 'name:foo OR bar'). Use 'regex:a|b' for content alternation."));
                activeListGroup = null;
                activeListFacet = FacetKind.None;
                i++;
                continue;
            }

            if (TryIdentifyFacet(token, out var facet, out var tagLen, out var isExclusion))
            {
                spans.Add(new SearchSyntaxSpan(
                    token.Start,
                    tagLen,
                    isExclusion ? SearchSyntaxTokenKind.Exclusion : SearchSyntaxTokenKind.Tag));
                if (facet == FacetKind.Type)
                {
                    typeSpanIndices.Add(spans.Count - 1);
                }

                var valueStart = token.Start + tagLen;
                var rawValuePart = token.Text[tagLen..];
                var hasValue = rawValuePart.Length > 0;

                if (IsListFacet(facet))
                {
                    List<string>? targetGroup = null;
                    if (facet == FacetKind.Name)
                    {
                        targetGroup = new List<string>();
                        nameTermGroups.Add(targetGroup);
                    }
                    else if (facet == FacetKind.Ext)
                    {
                        targetGroup = new List<string>();
                        extensionOrGroups.Add(targetGroup);
                    }

                    if (hasValue)
                    {
                        var spanStartBefore = spans.Count;
                        AppendFacetValues(
                            facet,
                            token,
                            tagLen,
                            spans,
                            errors,
                            targetGroup,
                            includePathPrefixes,
                            excludePathPrefixes,
                            excludeNamePatterns,
                            includeTypes,
                            excludeTypes);
                        if (facet == FacetKind.Type)
                        {
                            for (var s = spanStartBefore; s < spans.Count; s++)
                            {
                                typeSpanIndices.Add(s);
                            }
                        }

                        activeListFacet = facet;
                        activeListGroup = targetGroup;
                    }
                    else
                    {
                        activeListFacet = FacetKind.None;
                        activeListGroup = null;
                    }

                    // Remove empty group if nothing was added (e.g. trailing empty "name:")
                    if (targetGroup is { Count: 0 })
                    {
                        if (facet == FacetKind.Name)
                        {
                            nameTermGroups.RemoveAt(nameTermGroups.Count - 1);
                        }
                        else if (facet == FacetKind.Ext)
                        {
                            extensionOrGroups.RemoveAt(extensionOrGroups.Count - 1);
                        }

                        activeListGroup = null;
                        activeListFacet = FacetKind.None;
                    }

                    i++;
                    continue;
                }

                activeListFacet = FacetKind.None;
                activeListGroup = null;

                var unquotedVal = UnquoteValue(rawValuePart, out var valWasQuoted);
                switch (facet)
                {
                    case FacetKind.Content:
                        hasContentFacet = true;
                        if (hasValue)
                        {
                            contentPattern = unquotedVal;
                            isExplicitRegexPattern = false;
                            contentSpanIndex = spans.Count;
                            spans.Add(new SearchSyntaxSpan(
                                valueStart,
                                rawValuePart.Length,
                                valWasQuoted ? SearchSyntaxTokenKind.QuotedPhrase : SearchSyntaxTokenKind.Value));
                        }
                        break;

                    case FacetKind.Regex:
                        hasContentFacet = true;
                        if (hasValue)
                        {
                            if (!valWasQuoted && string.Equals(unquotedVal, "true", StringComparison.OrdinalIgnoreCase))
                            {
                                regexToggle = true;
                                spans.Add(new SearchSyntaxSpan(valueStart, rawValuePart.Length, SearchSyntaxTokenKind.Value));
                            }
                            else if (!valWasQuoted && string.Equals(unquotedVal, "false", StringComparison.OrdinalIgnoreCase))
                            {
                                regexToggle = false;
                                spans.Add(new SearchSyntaxSpan(valueStart, rawValuePart.Length, SearchSyntaxTokenKind.Value));
                            }
                            else
                            {
                                contentPattern = unquotedVal;
                                isExplicitRegexPattern = true;
                                contentSpanIndex = spans.Count;
                                spans.Add(new SearchSyntaxSpan(
                                    valueStart,
                                    rawValuePart.Length,
                                    valWasQuoted ? SearchSyntaxTokenKind.QuotedPhrase : SearchSyntaxTokenKind.Value));
                            }
                        }
                        break;

                    case FacetKind.Size:
                        if (!hasValue)
                        {
                            errors.Add(new SearchValidationError(token.Start, token.Length, "invalid_size", "Missing size value after 'size:'."));
                        }
                        else
                        {
                            ParseSizeFacet(
                                rawValuePart,
                                valueStart,
                                spans,
                                errors,
                                ref minSizeBytes,
                                ref maxSizeBytes);
                        }
                        break;

                    case FacetKind.Modified:
                        if (!hasValue)
                        {
                            errors.Add(new SearchValidationError(token.Start, token.Length, "invalid_date", "Missing date or age after 'modified:'."));
                        }
                        else
                        {
                            ParseModifiedFacet(
                                rawValuePart,
                                valueStart,
                                now,
                                spans,
                                errors,
                                ref minModifiedUtcTicks,
                                ref maxModifiedUtcTicks);
                        }
                        break;

                    case FacetKind.Subfolders:
                        ParseBoolFacet(unquotedVal, valueStart, rawValuePart.Length, "subfolders", spans, errors, ref recursive);
                        break;

                    case FacetKind.GitIgnore:
                        ParseBoolFacet(unquotedVal, valueStart, rawValuePart.Length, "gitignore", spans, errors, ref respectIgnoreFiles);
                        break;

                    case FacetKind.Hidden:
                        ParseBoolFacet(unquotedVal, valueStart, rawValuePart.Length, "hidden", spans, errors, ref includeHidden);
                        break;

                    case FacetKind.Symlinks:
                        ParseBoolFacet(unquotedVal, valueStart, rawValuePart.Length, "symlinks", spans, errors, ref followSymlinks);
                        break;

                    case FacetKind.Binary:
                        ParseBoolFacet(unquotedVal, valueStart, rawValuePart.Length, "binary", spans, errors, ref includeBinary);
                        break;

                    case FacetKind.Case:
                        if (hasValue)
                        {
                            if (string.Equals(unquotedVal, "smart", StringComparison.OrdinalIgnoreCase))
                            {
                                caseSensitivity = CaseSensitivityMode.Smart;
                                spans.Add(new SearchSyntaxSpan(valueStart, rawValuePart.Length, SearchSyntaxTokenKind.Value));
                            }
                            else if (string.Equals(unquotedVal, "insensitive", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(unquotedVal, "ignore", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(unquotedVal, "no", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(unquotedVal, "false", StringComparison.OrdinalIgnoreCase))
                            {
                                caseSensitivity = CaseSensitivityMode.Insensitive;
                                spans.Add(new SearchSyntaxSpan(valueStart, rawValuePart.Length, SearchSyntaxTokenKind.Value));
                            }
                            else if (string.Equals(unquotedVal, "sensitive", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(unquotedVal, "exact", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(unquotedVal, "yes", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(unquotedVal, "true", StringComparison.OrdinalIgnoreCase))
                            {
                                caseSensitivity = CaseSensitivityMode.Sensitive;
                                spans.Add(new SearchSyntaxSpan(valueStart, rawValuePart.Length, SearchSyntaxTokenKind.Value));
                            }
                            else
                            {
                                spans.Add(new SearchSyntaxSpan(valueStart, rawValuePart.Length, SearchSyntaxTokenKind.Error));
                                errors.Add(new SearchValidationError(valueStart, rawValuePart.Length, "invalid_case", $"Invalid case mode '{unquotedVal}'. Expected true, false, smart, insensitive, or sensitive."));
                            }
                        }
                        break;
                }

                i++;
                continue;
            }

            // Bare term (or quoted bare phrase)
            var bareGroup = new List<string>();
            if (!string.IsNullOrEmpty(token.UnquotedText))
            {
                bareGroup.Add(token.UnquotedText);
                nameTermGroups.Add(bareGroup);
                activeListFacet = FacetKind.Name;
                activeListGroup = bareGroup;
            }
            else
            {
                activeListFacet = FacetKind.None;
                activeListGroup = null;
            }

            spans.Add(new SearchSyntaxSpan(
                token.Start,
                token.Length,
                token.WasQuoted ? SearchSyntaxTokenKind.QuotedPhrase : SearchSyntaxTokenKind.BareTerm));
            i++;
        }

        // Resolve content regex mode (regex:true/false toggles content:, regex:<pattern> forces regex)
        var isContentRegex = isExplicitRegexPattern || regexToggle == true;
        if (regexToggle == false && !isExplicitRegexPattern)
        {
            isContentRegex = false;
        }

        var hasContentQuery = hasContentFacet && !string.IsNullOrEmpty(contentPattern);

        // Validate regex pattern using RegexOptions.NonBacktracking
        if (isContentRegex && !string.IsNullOrEmpty(contentPattern))
        {
            try
            {
                _ = new Regex(contentPattern, RegexOptions.NonBacktracking);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                var errStart = contentSpanIndex >= 0 ? spans[contentSpanIndex].Start : 0;
                var errLen = contentSpanIndex >= 0 ? spans[contentSpanIndex].Length : query.Length;
                if (contentSpanIndex >= 0)
                {
                    spans[contentSpanIndex] = spans[contentSpanIndex] with { Kind = SearchSyntaxTokenKind.Error };
                }

                errors.Add(new SearchValidationError(errStart, errLen, "invalid_regex", $"Invalid regular expression: {ex.Message}"));
            }
        }

        // Validate contradictory content:/regex: + type:dir or type:symlink
        if (hasContentFacet && includeTypes.Count > 0 && includeTypes.All(t => t is "dirs" or "symlinks"))
        {
            foreach (var idx in typeSpanIndices)
            {
                spans[idx] = spans[idx] with { Kind = SearchSyntaxTokenKind.Error };
            }

            errors.Add(new SearchValidationError(
                0,
                query.Length,
                "contradictory_type_and_content",
                "Content search cannot match only directories or symlinks without file types."));
        }

        return new ParsedSearchQuery
        {
            RawQuery = query,
            HasContentQuery = hasContentQuery,
            HasContentFacet = hasContentFacet,
            ContentPattern = contentPattern,
            IsContentRegex = isContentRegex,
            NameTermGroups = nameTermGroups,
            ExtensionOrGroups = extensionOrGroups,
            IncludePathPrefixes = includePathPrefixes,
            ExcludePathPrefixes = excludePathPrefixes,
            ExcludeNamePatterns = excludeNamePatterns,
            IncludeTypes = includeTypes,
            ExcludeTypes = excludeTypes,
            MinSizeBytes = minSizeBytes,
            MaxSizeBytes = maxSizeBytes,
            MinModifiedUtcTicks = minModifiedUtcTicks,
            MaxModifiedUtcTicks = maxModifiedUtcTicks,
            Recursive = recursive,
            RespectIgnoreFiles = respectIgnoreFiles,
            IncludeHidden = includeHidden,
            FollowSymlinks = followSymlinks,
            CaseSensitivity = caseSensitivity,
            IncludeBinary = includeBinary,
            RegexToggle = regexToggle,
            SyntaxSpans = spans,
            Errors = errors,
        };
    }

    private static List<RawToken> Tokenize(string input)
    {
        var tokens = new List<RawToken>();
        var idx = 0;
        var len = input.Length;

        while (idx < len)
        {
            while (idx < len && char.IsWhiteSpace(input[idx]))
            {
                idx++;
            }

            if (idx >= len)
            {
                break;
            }

            var start = idx;
            var inQuotes = false;
            var sawOpeningQuoteAtStart = input[idx] == '"';
            var sb = new StringBuilder();

            while (idx < len)
            {
                var ch = input[idx];
                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                    idx++;
                    continue;
                }

                if (!inQuotes && char.IsWhiteSpace(ch))
                {
                    break;
                }

                sb.Append(ch);
                idx++;
            }

            var rawText = input[start..idx];
            tokens.Add(new RawToken(start, idx - start, rawText, sb.ToString(), sawOpeningQuoteAtStart));
        }

        return tokens;
    }

    private static bool TryIdentifyFacet(RawToken token, out FacetKind kind, out int tagLength, out bool isExclusion)
    {
        kind = FacetKind.None;
        tagLength = 0;
        isExclusion = false;

        if (token.WasQuoted)
        {
            return false;
        }

        var colonIdx = token.Text.IndexOf(':');
        if (colonIdx <= 0)
        {
            return false;
        }

        // Ignore quotes before colon
        var quoteIdx = token.Text.IndexOf('"');
        if (quoteIdx >= 0 && quoteIdx < colonIdx)
        {
            return false;
        }

        var prefix = token.Text[..(colonIdx + 1)];
        tagLength = prefix.Length;

        if (prefix.StartsWith('-'))
        {
            isExclusion = true;
            kind = prefix.ToLowerInvariant() switch
            {
                "-path:" => FacetKind.ExcludePath,
                "-name:" => FacetKind.ExcludeName,
                "-ext:" => FacetKind.ExcludeExt,
                "-type:" => FacetKind.ExcludeType,
                _ => FacetKind.None,
            };
        }
        else
        {
            kind = prefix.ToLowerInvariant() switch
            {
                "content:" => FacetKind.Content,
                "regex:" => FacetKind.Regex,
                "name:" => FacetKind.Name,
                "ext:" => FacetKind.Ext,
                "path:" => FacetKind.Path,
                "size:" => FacetKind.Size,
                "modified:" => FacetKind.Modified,
                "type:" => FacetKind.Type,
                "subfolders:" => FacetKind.Subfolders,
                "gitignore:" => FacetKind.GitIgnore,
                "hidden:" => FacetKind.Hidden,
                "symlinks:" => FacetKind.Symlinks,
                "case:" => FacetKind.Case,
                "binary:" => FacetKind.Binary,
                _ => FacetKind.None,
            };
        }

        return kind != FacetKind.None;
    }

    private static bool IsListFacet(FacetKind kind) => kind is
        FacetKind.Name or
        FacetKind.Ext or
        FacetKind.Path or
        FacetKind.Type or
        FacetKind.ExcludePath or
        FacetKind.ExcludeName or
        FacetKind.ExcludeExt or
        FacetKind.ExcludeType;

    private static void AppendFacetValues(
        FacetKind facet,
        RawToken token,
        int valueOffsetInToken,
        List<SearchSyntaxSpan> spans,
        List<SearchValidationError> errors,
        List<string>? targetGroup,
        List<string> includePathPrefixes,
        List<string> excludePathPrefixes,
        List<string> excludeNamePatterns,
        List<string> includeTypes,
        List<string> excludeTypes)
    {
        var rawSlice = token.Text[valueOffsetInToken..];
        var absStart = token.Start + valueOffsetInToken;

        // If the entire value is a single quoted phrase without unquoted commas, keep it intact
        if (rawSlice.StartsWith('"') && FindNextUnquotedComma(rawSlice, 0) < 0)
        {
            var unquoted = UnquoteValue(rawSlice, out _);
            if (!string.IsNullOrEmpty(unquoted))
            {
                AddSingleListValue(
                    facet,
                    unquoted,
                    absStart,
                    rawSlice.Length,
                    wasQuoted: true,
                    spans,
                    errors,
                    targetGroup,
                    includePathPrefixes,
                    excludePathPrefixes,
                    excludeNamePatterns,
                    includeTypes,
                    excludeTypes);
            }
            else
            {
                spans.Add(new SearchSyntaxSpan(absStart, rawSlice.Length, SearchSyntaxTokenKind.QuotedPhrase));
            }

            return;
        }

        // Split by unquoted commas
        var pos = 0;
        while (pos < rawSlice.Length)
        {
            var commaIdx = FindNextUnquotedComma(rawSlice, pos);
            var itemLen = (commaIdx < 0 ? rawSlice.Length : commaIdx) - pos;
            if (itemLen > 0)
            {
                var rawItem = rawSlice.Substring(pos, itemLen);
                var itemUnquoted = UnquoteValue(rawItem, out var wasQuoted);
                if (!string.IsNullOrEmpty(itemUnquoted))
                {
                    AddSingleListValue(
                        facet,
                        itemUnquoted,
                        absStart + pos,
                        itemLen,
                        wasQuoted,
                        spans,
                        errors,
                        targetGroup,
                        includePathPrefixes,
                        excludePathPrefixes,
                        excludeNamePatterns,
                        includeTypes,
                        excludeTypes);
                }
            }

            if (commaIdx < 0)
            {
                break;
            }

            spans.Add(new SearchSyntaxSpan(absStart + commaIdx, 1, SearchSyntaxTokenKind.Operator));
            pos = commaIdx + 1;
        }
    }

    private static int FindNextUnquotedComma(string s, int start)
    {
        var inQuotes = false;
        for (var i = start; i < s.Length; i++)
        {
            if (s[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (s[i] == ',' && !inQuotes)
            {
                return i;
            }
        }

        return -1;
    }

    private static void AddSingleListValue(
        FacetKind facet,
        string value,
        int spanStart,
        int spanLength,
        bool wasQuoted,
        List<SearchSyntaxSpan> spans,
        List<SearchValidationError> errors,
        List<string>? targetGroup,
        List<string> includePathPrefixes,
        List<string> excludePathPrefixes,
        List<string> excludeNamePatterns,
        List<string> includeTypes,
        List<string> excludeTypes)
    {
        var defaultKind = wasQuoted ? SearchSyntaxTokenKind.QuotedPhrase : SearchSyntaxTokenKind.Value;
        switch (facet)
        {
            case FacetKind.Name:
                targetGroup?.Add(value);
                spans.Add(new SearchSyntaxSpan(spanStart, spanLength, defaultKind));
                break;

            case FacetKind.Ext:
                var normExt = value.Trim().TrimStart('*', '.').ToLowerInvariant();
                if (normExt.Length > 0)
                {
                    targetGroup?.Add(normExt);
                }
                spans.Add(new SearchSyntaxSpan(spanStart, spanLength, defaultKind));
                break;

            case FacetKind.Path:
                includePathPrefixes.Add(value.Replace('\\', '/'));
                spans.Add(new SearchSyntaxSpan(spanStart, spanLength, defaultKind));
                break;

            case FacetKind.ExcludePath:
                excludePathPrefixes.Add(value.Replace('\\', '/'));
                spans.Add(new SearchSyntaxSpan(spanStart, spanLength, defaultKind));
                break;

            case FacetKind.ExcludeName:
                excludeNamePatterns.Add(value);
                spans.Add(new SearchSyntaxSpan(spanStart, spanLength, defaultKind));
                break;

            case FacetKind.ExcludeExt:
                var normExExt = value.Trim().TrimStart('*', '.').ToLowerInvariant();
                if (normExExt.Length > 0)
                {
                    excludeNamePatterns.Add("*." + normExExt);
                }
                spans.Add(new SearchSyntaxSpan(spanStart, spanLength, defaultKind));
                break;

            case FacetKind.Type:
                if (TypeAliases.TryGetValue(value.Trim(), out var canonicalIncludeType))
                {
                    if (!includeTypes.Contains(canonicalIncludeType, StringComparer.Ordinal))
                    {
                        includeTypes.Add(canonicalIncludeType);
                    }
                    spans.Add(new SearchSyntaxSpan(spanStart, spanLength, defaultKind));
                }
                else
                {
                    spans.Add(new SearchSyntaxSpan(spanStart, spanLength, SearchSyntaxTokenKind.Error));
                    errors.Add(new SearchValidationError(spanStart, spanLength, "invalid_type", $"Unknown file type '{value}'."));
                }
                break;

            case FacetKind.ExcludeType:
                if (TypeAliases.TryGetValue(value.Trim(), out var canonicalExcludeType))
                {
                    if (!excludeTypes.Contains(canonicalExcludeType, StringComparer.Ordinal))
                    {
                        excludeTypes.Add(canonicalExcludeType);
                    }
                    spans.Add(new SearchSyntaxSpan(spanStart, spanLength, defaultKind));
                }
                else
                {
                    spans.Add(new SearchSyntaxSpan(spanStart, spanLength, SearchSyntaxTokenKind.Error));
                    errors.Add(new SearchValidationError(spanStart, spanLength, "invalid_type", $"Unknown file type '{value}'."));
                }
                break;
        }
    }

    private static string UnquoteValue(string raw, out bool wasQuoted)
    {
        if (!raw.Contains('"'))
        {
            wasQuoted = false;
            return raw;
        }

        wasQuoted = true;
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '"')
            {
                continue;
            }

            sb.Append(raw[i]);
        }

        return sb.ToString();
    }

    private static void ParseBoolFacet(
        string value,
        int valueStart,
        int valueLen,
        string facetName,
        List<SearchSyntaxSpan> spans,
        List<SearchValidationError> errors,
        ref bool target)
    {
        if (valueLen == 0)
        {
            return;
        }

        if (value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value == "1"
            || value.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            target = true;
            spans.Add(new SearchSyntaxSpan(valueStart, valueLen, SearchSyntaxTokenKind.Value));
        }
        else if (value.Equals("false", StringComparison.OrdinalIgnoreCase)
            || value.Equals("no", StringComparison.OrdinalIgnoreCase)
            || value == "0"
            || value.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            target = false;
            spans.Add(new SearchSyntaxSpan(valueStart, valueLen, SearchSyntaxTokenKind.Value));
        }
        else
        {
            spans.Add(new SearchSyntaxSpan(valueStart, valueLen, SearchSyntaxTokenKind.Error));
            errors.Add(new SearchValidationError(valueStart, valueLen, "invalid_boolean", $"Invalid boolean '{value}' for '{facetName}:'."));
        }
    }

    private static void ParseSizeFacet(
        string raw,
        int valueStart,
        List<SearchSyntaxSpan> spans,
        List<SearchValidationError> errors,
        ref long? minBytes,
        ref long? maxBytes)
    {
        var rangeIdx = raw.IndexOf("..", StringComparison.Ordinal);
        if (rangeIdx >= 0)
        {
            var left = raw[..rangeIdx];
            var right = raw[(rangeIdx + 2)..];
            if (left.Length == 0 && right.Length == 0)
            {
                spans.Add(new SearchSyntaxSpan(valueStart, raw.Length, SearchSyntaxTokenKind.Error));
                errors.Add(new SearchValidationError(valueStart, raw.Length, "invalid_size", "Empty size range '..'."));
                return;
            }

            long? leftBytes = null;
            long? rightBytes = null;
            var ok = true;
            var rangeSpansStart = spans.Count;

            if (left.Length > 0)
            {
                if (TryParseByteSize(left, out var lb))
                {
                    leftBytes = lb;
                    spans.Add(new SearchSyntaxSpan(valueStart, left.Length, SearchSyntaxTokenKind.Value));
                }
                else
                {
                    ok = false;
                    spans.Add(new SearchSyntaxSpan(valueStart, left.Length, SearchSyntaxTokenKind.Error));
                    errors.Add(new SearchValidationError(valueStart, left.Length, "invalid_size", $"Invalid size '{left}'."));
                }
            }

            spans.Add(new SearchSyntaxSpan(valueStart + rangeIdx, 2, SearchSyntaxTokenKind.Operator));

            if (right.Length > 0)
            {
                if (TryParseByteSize(right, out var rb))
                {
                    rightBytes = rb;
                    spans.Add(new SearchSyntaxSpan(valueStart + rangeIdx + 2, right.Length, SearchSyntaxTokenKind.Value));
                }
                else
                {
                    ok = false;
                    spans.Add(new SearchSyntaxSpan(valueStart + rangeIdx + 2, right.Length, SearchSyntaxTokenKind.Error));
                    errors.Add(new SearchValidationError(valueStart + rangeIdx + 2, right.Length, "invalid_size", $"Invalid size '{right}'."));
                }
            }

            if (ok && leftBytes.HasValue && rightBytes.HasValue && leftBytes.Value > rightBytes.Value)
            {
                for (var s = rangeSpansStart; s < spans.Count; s++)
                {
                    spans[s] = spans[s] with { Kind = SearchSyntaxTokenKind.Error };
                }

                errors.Add(new SearchValidationError(valueStart, raw.Length, "invalid_size_range", $"Size range minimum ({left}) exceeds maximum ({right})."));
                return;
            }

            if (ok)
            {
                if (leftBytes.HasValue)
                {
                    minBytes = minBytes.HasValue ? Math.Max(minBytes.Value, leftBytes.Value) : leftBytes.Value;
                }
                if (rightBytes.HasValue)
                {
                    maxBytes = maxBytes.HasValue ? Math.Min(maxBytes.Value, rightBytes.Value) : rightBytes.Value;
                }
            }

            return;
        }

        var op = ExtractComparisonOperator(raw, out var opLen);
        var operand = raw[opLen..];
        if (opLen > 0)
        {
            spans.Add(new SearchSyntaxSpan(valueStart, opLen, SearchSyntaxTokenKind.Operator));
        }

        if (operand.Length == 0 || !TryParseByteSize(operand, out var bytes))
        {
            var errStart = valueStart + opLen;
            var errLen = Math.Max(1, operand.Length);
            if (operand.Length > 0)
            {
                spans.Add(new SearchSyntaxSpan(errStart, operand.Length, SearchSyntaxTokenKind.Error));
            }
            errors.Add(new SearchValidationError(valueStart, raw.Length, "invalid_size", $"Invalid size '{raw}'."));
            return;
        }

        spans.Add(new SearchSyntaxSpan(valueStart + opLen, operand.Length, SearchSyntaxTokenKind.Value));

        switch (op)
        {
            case ">":
                var gtMin = bytes < long.MaxValue ? bytes + 1 : long.MaxValue;
                minBytes = minBytes.HasValue ? Math.Max(minBytes.Value, gtMin) : gtMin;
                break;
            case ">=":
                minBytes = minBytes.HasValue ? Math.Max(minBytes.Value, bytes) : bytes;
                break;
            case "<":
                var ltMax = bytes > 0 ? bytes - 1 : -1L;
                maxBytes = maxBytes.HasValue ? Math.Min(maxBytes.Value, ltMax) : ltMax;
                break;
            case "<=":
                maxBytes = maxBytes.HasValue ? Math.Min(maxBytes.Value, bytes) : bytes;
                break;
            default: // "=" or bare
                minBytes = minBytes.HasValue ? Math.Max(minBytes.Value, bytes) : bytes;
                maxBytes = maxBytes.HasValue ? Math.Min(maxBytes.Value, bytes) : bytes;
                break;
        }
    }

    private static bool TryParseByteSize(string text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var numEnd = 0;
        while (numEnd < trimmed.Length && (char.IsAsciiDigit(trimmed[numEnd]) || trimmed[numEnd] == '.'))
        {
            numEnd++;
        }

        if (numEnd == 0)
        {
            return false;
        }

        var numPart = trimmed[..numEnd];
        var unitPart = trimmed[numEnd..].Trim();

        if (!decimal.TryParse(numPart, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var numericValue)
            || numericValue < 0m)
        {
            return false;
        }

        long multiplier = unitPart.ToLowerInvariant() switch
        {
            "" or "b" => 1L,
            "k" or "kb" or "kib" => 1024L,
            "m" or "mb" or "mib" => 1024L * 1024L,
            "g" or "gb" or "gib" => 1024L * 1024L * 1024L,
            "t" or "tb" or "tib" => 1024L * 1024L * 1024L * 1024L,
            _ => -1L,
        };

        if (multiplier <= 0)
        {
            return false;
        }

        try
        {
            var product = decimal.Truncate(numericValue * multiplier);
            if (product > long.MaxValue)
            {
                return false;
            }

            bytes = (long)product;
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static void ParseModifiedFacet(
        string raw,
        int valueStart,
        DateTimeOffset now,
        List<SearchSyntaxSpan> spans,
        List<SearchValidationError> errors,
        ref long? minTicks,
        ref long? maxTicks)
    {
        var rangeIdx = raw.IndexOf("..", StringComparison.Ordinal);
        if (rangeIdx >= 0)
        {
            var left = raw[..rangeIdx];
            var right = raw[(rangeIdx + 2)..];
            if (left.Length == 0 && right.Length == 0)
            {
                spans.Add(new SearchSyntaxSpan(valueStart, raw.Length, SearchSyntaxTokenKind.Error));
                errors.Add(new SearchValidationError(valueStart, raw.Length, "invalid_date", "Empty date range '..'."));
                return;
            }

            long? leftStartTicks = null;
            long? rightEndTicks = null;
            var ok = true;
            var rangeSpansStart = spans.Count;

            if (left.Length > 0)
            {
                if (TryParseDateOrAge(left, now, out var lStart, out _, out _))
                {
                    leftStartTicks = lStart;
                    spans.Add(new SearchSyntaxSpan(valueStart, left.Length, SearchSyntaxTokenKind.Value));
                }
                else
                {
                    ok = false;
                    spans.Add(new SearchSyntaxSpan(valueStart, left.Length, SearchSyntaxTokenKind.Error));
                    errors.Add(new SearchValidationError(valueStart, left.Length, "invalid_date", $"Invalid date or age '{left}'."));
                }
            }

            spans.Add(new SearchSyntaxSpan(valueStart + rangeIdx, 2, SearchSyntaxTokenKind.Operator));

            if (right.Length > 0)
            {
                if (TryParseDateOrAge(right, now, out var rStart, out var rEnd, out var rIsRelative))
                {
                    rightEndTicks = rIsRelative ? rStart : rEnd;
                    spans.Add(new SearchSyntaxSpan(valueStart + rangeIdx + 2, right.Length, SearchSyntaxTokenKind.Value));
                }
                else
                {
                    ok = false;
                    spans.Add(new SearchSyntaxSpan(valueStart + rangeIdx + 2, right.Length, SearchSyntaxTokenKind.Error));
                    errors.Add(new SearchValidationError(valueStart + rangeIdx + 2, right.Length, "invalid_date", $"Invalid date or age '{right}'."));
                }
            }

            if (ok && leftStartTicks.HasValue && rightEndTicks.HasValue && leftStartTicks.Value > rightEndTicks.Value)
            {
                for (var s = rangeSpansStart; s < spans.Count; s++)
                {
                    spans[s] = spans[s] with { Kind = SearchSyntaxTokenKind.Error };
                }

                errors.Add(new SearchValidationError(valueStart, raw.Length, "invalid_date_range", $"Modified range start ({left}) is after end ({right})."));
                return;
            }

            if (ok)
            {
                if (leftStartTicks.HasValue)
                {
                    minTicks = minTicks.HasValue ? Math.Max(minTicks.Value, leftStartTicks.Value) : leftStartTicks.Value;
                }
                if (rightEndTicks.HasValue)
                {
                    maxTicks = maxTicks.HasValue ? Math.Min(maxTicks.Value, rightEndTicks.Value) : rightEndTicks.Value;
                }
            }

            return;
        }

        var op = ExtractComparisonOperator(raw, out var opLen);
        var operand = raw[opLen..];
        if (opLen > 0)
        {
            spans.Add(new SearchSyntaxSpan(valueStart, opLen, SearchSyntaxTokenKind.Operator));
        }

        if (operand.Length == 0 || !TryParseDateOrAge(operand, now, out var startTicks, out var endTicks, out var isRelativeAge))
        {
            if (operand.Length > 0)
            {
                spans.Add(new SearchSyntaxSpan(valueStart + opLen, operand.Length, SearchSyntaxTokenKind.Error));
            }
            errors.Add(new SearchValidationError(valueStart, raw.Length, "invalid_date", $"Invalid date or age '{raw}'."));
            return;
        }

        spans.Add(new SearchSyntaxSpan(valueStart + opLen, operand.Length, SearchSyntaxTokenKind.Value));

        if (isRelativeAge)
        {
            // Relative age: bare/<= /< means within the last <age> (newer than now - age); >/>= means older than <age>.
            switch (op)
            {
                case ">":
                    var olderMax = startTicks > 0 ? startTicks - 1 : 0L;
                    maxTicks = maxTicks.HasValue ? Math.Min(maxTicks.Value, olderMax) : olderMax;
                    break;
                case ">=":
                    maxTicks = maxTicks.HasValue ? Math.Min(maxTicks.Value, startTicks) : startTicks;
                    break;
                case "<":
                    var newerMin = startTicks < long.MaxValue ? startTicks + 1 : long.MaxValue;
                    minTicks = minTicks.HasValue ? Math.Max(minTicks.Value, newerMin) : newerMin;
                    break;
                default: // "" or "<=" or "=" -> within last N duration
                    minTicks = minTicks.HasValue ? Math.Max(minTicks.Value, startTicks) : startTicks;
                    break;
            }
        }
        else
        {
            switch (op)
            {
                case ">":
                    var gtMin = endTicks < long.MaxValue ? endTicks + 1 : long.MaxValue;
                    minTicks = minTicks.HasValue ? Math.Max(minTicks.Value, gtMin) : gtMin;
                    break;
                case ">=":
                    minTicks = minTicks.HasValue ? Math.Max(minTicks.Value, startTicks) : startTicks;
                    break;
                case "<":
                    var ltMax = startTicks > 0 ? startTicks - 1 : 0L;
                    maxTicks = maxTicks.HasValue ? Math.Min(maxTicks.Value, ltMax) : ltMax;
                    break;
                case "<=":
                    maxTicks = maxTicks.HasValue ? Math.Min(maxTicks.Value, endTicks) : endTicks;
                    break;
                default: // bare or "=" -> that date/day
                    minTicks = minTicks.HasValue ? Math.Max(minTicks.Value, startTicks) : startTicks;
                    maxTicks = maxTicks.HasValue ? Math.Min(maxTicks.Value, endTicks) : endTicks;
                    break;
            }
        }
    }

    private static bool TryParseDateOrAge(
        string text,
        DateTimeOffset now,
        out long startUtcTicks,
        out long endUtcTicks,
        out bool isRelativeAge)
    {
        startUtcTicks = 0;
        endUtcTicks = 0;
        isRelativeAge = false;

        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (string.Equals(trimmed, "today", StringComparison.OrdinalIgnoreCase))
        {
            var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            startUtcTicks = dayStart.UtcTicks;
            endUtcTicks = dayStart.AddDays(1).UtcTicks - 1;
            return true;
        }

        if (string.Equals(trimmed, "yesterday", StringComparison.OrdinalIgnoreCase))
        {
            var dayStart = new DateTimeOffset(now.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
            startUtcTicks = dayStart.UtcTicks;
            endUtcTicks = dayStart.AddDays(1).UtcTicks - 1;
            return true;
        }

        // Relative age: <N>s|m|h|d|w|y
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[^1]))
        {
            var unit = char.ToLowerInvariant(trimmed[^1]);
            var numSlice = trimmed[..^1];
            if (double.TryParse(numSlice, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                && amount >= 0
                && !double.IsNaN(amount)
                && !double.IsInfinity(amount))
            {
                try
                {
                    TimeSpan? span = unit switch
                    {
                        's' => TimeSpan.FromSeconds(amount),
                        'm' => TimeSpan.FromMinutes(amount),
                        'h' => TimeSpan.FromHours(amount),
                        'd' => TimeSpan.FromDays(amount),
                        'w' => TimeSpan.FromDays(amount * 7.0),
                        'y' => TimeSpan.FromDays(amount * 365.0),
                        _ => null,
                    };

                    if (span.HasValue)
                    {
                        var cutoff = now - span.Value;
                        isRelativeAge = true;
                        startUtcTicks = cutoff.UtcTicks;
                        endUtcTicks = now.UtcTicks;
                        return true;
                    }
                }
                catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException or ArgumentException)
                {
                    return false;
                }
            }
        }

        // Strict ISO date YYYY-MM-DD
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            var dayStart = new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero);
            startUtcTicks = dayStart.UtcTicks;
            endUtcTicks = dayStart.AddDays(1).UtcTicks - 1;
            return true;
        }

        // Full ISO-8601 timestamp (must contain '-' and 'T' or ':' to avoid numeric false positives)
        if ((trimmed.Contains('T') || trimmed.Contains(':'))
            && DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            startUtcTicks = dto.UtcTicks;
            endUtcTicks = dto.UtcTicks;
            return true;
        }

        return false;
    }

    private static string ExtractComparisonOperator(string raw, out int length)
    {
        if (raw.StartsWith(">=", StringComparison.Ordinal) || raw.StartsWith("<=", StringComparison.Ordinal))
        {
            length = 2;
            return raw[..2];
        }

        if (raw.StartsWith('>') || raw.StartsWith('<') || raw.StartsWith('='))
        {
            length = 1;
            return raw[..1];
        }

        length = 0;
        return string.Empty;
    }
}
