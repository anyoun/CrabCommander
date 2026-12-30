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
using System.Linq;
using System.Text;
using CrabCommander.Common.Search;
using ReactiveUI;

namespace CrabCommander.UI.ViewModels;

public sealed record SearchAutocompleteItem(string InsertText, string DisplayText, string Description);

public sealed record SearchReferenceEntry(string Syntax, string Description, string Example);

/// <summary>
/// Pure caret-aware autocomplete engine for the inline search query grammar.
/// </summary>
public static class SearchAutocompleteEngine
{
    public static IReadOnlyList<string> StarterExamples { get; } =
    [
        "ext:cs,axaml",
        "content:\"TODO\" ext:cs",
        "modified:7d size:>1mb",
        "-path:bin/,obj/",
        "type:image",
    ];

    public static IReadOnlyList<SearchReferenceEntry> ReferenceEntries { get; } =
    [
        new("name:", "Filename or glob match (*, ?, comma/OR list)", "name:*View*,*.axaml"),
        new("ext:", "Extension shorthand (case-insensitive)", "ext:cs,proto,md"),
        new("content:", "Full-text SIMD literal search", "content:\"foo bar\""),
        new("regex:", "Linear-time NonBacktracking regex search", "regex:Search.*Async"),
        new("type:", "File type or kind (comma/OR list)", "type:code,document"),
        new("size:", "Size comparison or range (b/kb/mb/gb)", "size:>100kb / size:1mb..50mb"),
        new("modified:", "Relative age or ISO date range", "modified:7d / >=2026-12-01"),
        new("path: / -path:", "Include or exclude path prefixes", "-path:bin/,obj/"),
        new("hidden: / gitignore:", "Include hidden or ignore .gitignore", "hidden:true gitignore:false"),
        new("case: / binary:", "Case mode (smart/true/false) or binary scan", "case:true binary:true"),
        new("subfolders: / symlinks:", "Control recursion and symlink traversal", "subfolders:false"),
    ];

    private static readonly (string Prefix, string Insert, string Desc)[] TagSuggestions =
    [
        ("name:", "name:", "Filename or glob pattern"),
        ("ext:", "ext:", "File extension list"),
        ("content:", "content:", "Full-text literal search"),
        ("regex:", "regex:", "Full-text regex search"),
        ("type:", "type:", "File category or kind"),
        ("size:", "size:>1kb", "File size filter"),
        ("modified:", "modified:7d", "Last modified filter"),
        ("path:", "path:", "Include path prefix"),
        ("-path:", "-path:", "Exclude path prefix"),
        ("-name:", "-name:", "Exclude filename glob"),
        ("-ext:", "-ext:", "Exclude extension"),
        ("-type:", "-type:", "Exclude file category"),
        ("subfolders:", "subfolders:false", "Recursive descent (default true)"),
        ("gitignore:", "gitignore:false", "Respect .gitignore (default true)"),
        ("hidden:", "hidden:true", "Include hidden/dotfiles"),
        ("symlinks:", "symlinks:true", "Follow directory symlinks"),
        ("case:", "case:true", "Case sensitivity (smart/true/false)"),
        ("binary:", "binary:true", "Include binary files in content search"),
    ];

    private static readonly Dictionary<string, (string Value, string Desc)[]> ValuePresets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["type"] =
        [
            ("code", "Source code files"),
            ("image", "Image files"),
            ("video", "Video files"),
            ("audio", "Audio files"),
            ("document", "Documents & text"),
            ("spreadsheet", "Spreadsheets"),
            ("presentation", "Presentations"),
            ("archive", "Compressed archives"),
            ("executable", "Executable binaries"),
            ("library", "Shared/static libraries"),
            ("file", "Files only"),
            ("dir", "Folders only"),
            ("symlink", "Symbolic links"),
        ],
        ["-type"] =
        [
            ("code", "Exclude source code"),
            ("image", "Exclude images"),
            ("video", "Exclude videos"),
            ("audio", "Exclude audio"),
            ("document", "Exclude documents"),
            ("spreadsheet", "Exclude spreadsheets"),
            ("presentation", "Exclude presentations"),
            ("archive", "Exclude archives"),
            ("executable", "Exclude executables"),
            ("library", "Exclude libraries"),
        ],
        ["modified"] =
        [
            ("24h", "Modified in last 24 hours"),
            ("7d", "Modified in last 7 days"),
            ("30d", "Modified in last 30 days"),
        ],
        ["size"] =
        [
            (">1kb", "Larger than 1 KB"),
            (">1mb", "Larger than 1 MB"),
            (">10mb", "Larger than 10 MB"),
            ("1mb..50mb", "Between 1 MB and 50 MB"),
        ],
        ["case"] =
        [
            ("smart", "Smart case (default)"),
            ("true", "Case-sensitive"),
            ("false", "Case-insensitive"),
        ],
        ["hidden"] = [("true", "Include hidden files"), ("false", "Exclude hidden files")],
        ["gitignore"] = [("false", "Ignore .gitignore rules"), ("true", "Respect .gitignore rules")],
        ["subfolders"] = [("false", "Current folder only"), ("true", "Search recursively")],
        ["symlinks"] = [("true", "Follow directory symlinks"), ("false", "Skip symlinks")],
        ["binary"] = [("true", "Include binary files"), ("false", "Skip binary files")],
    };

    public static (int TokenStart, int TokenEnd, IReadOnlyList<SearchAutocompleteItem> Items) GetSuggestions(
        string? queryText,
        int caretIndex)
    {
        var text = queryText ?? string.Empty;
        var caret = Math.Clamp(caretIndex, 0, text.Length);

        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            start--;
        }

        var end = caret;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        var token = text.Substring(start, caret - start);
        var colon = token.IndexOf(':');
        if (colon > 0)
        {
            var facet = token.Substring(0, colon);
            var valuePrefix = token.Substring(colon + 1);
            if (ValuePresets.TryGetValue(facet, out var presets))
            {
                var matches = presets
                    .Where(p => string.IsNullOrEmpty(valuePrefix) || p.Value.StartsWith(valuePrefix, StringComparison.OrdinalIgnoreCase))
                    .Select(p => new SearchAutocompleteItem($"{facet}:{p.Value}", p.Value, p.Desc))
                    .ToList();
                return (start, end, matches);
            }

            return (start, end, Array.Empty<SearchAutocompleteItem>());
        }

        if (token.Length == 0)
        {
            return (start, end, TagSuggestions
                .Select(t => new SearchAutocompleteItem(t.Insert, t.Prefix, t.Desc))
                .ToList());
        }

        var tagMatches = TagSuggestions
            .Where(t => t.Prefix.StartsWith(token, StringComparison.OrdinalIgnoreCase))
            .Select(t => new SearchAutocompleteItem(t.Insert, t.Prefix, t.Desc))
            .ToList();
        return (start, end, tagMatches);
    }

    public static (string NewText, int NewCaret) ApplySuggestion(
        string? queryText,
        int tokenStart,
        int tokenEnd,
        SearchAutocompleteItem item)
    {
        var text = queryText ?? string.Empty;
        var s = Math.Clamp(tokenStart, 0, text.Length);
        var e = Math.Clamp(tokenEnd, s, text.Length);
        var prefix = text.Substring(0, s);
        var suffix = text.Substring(e);
        var replacement = item.InsertText;
        var nextText = prefix + replacement + suffix;
        var nextCaret = prefix.Length + replacement.Length;
        return (nextText, nextCaret);
    }
}

/// <summary>
/// Manages inline search bar state, discoverability helpers, validation alerts,
/// recent history entries, and toggle syncing for a single pane's <c>InlineSearchBarView</c>.
/// </summary>
public sealed class InlineSearchBarViewModel : ViewModelBase
{
    public ObservableCollection<SearchAutocompleteItem> Suggestions { get; } = [];
    public ObservableCollection<string> RecentQueries { get; } = [];

    private bool _isAutocompleteOpen;
    public bool IsAutocompleteOpen
    {
        get => _isAutocompleteOpen;
        set => this.RaiseAndSetIfChanged(ref _isAutocompleteOpen, value);
    }

    private int _selectedSuggestionIndex = -1;
    public int SelectedSuggestionIndex
    {
        get => _selectedSuggestionIndex;
        set => this.RaiseAndSetIfChanged(ref _selectedSuggestionIndex, value);
    }

    private bool _isReferenceFlyoutOpen;
    public bool IsReferenceFlyoutOpen
    {
        get => _isReferenceFlyoutOpen;
        set => this.RaiseAndSetIfChanged(ref _isReferenceFlyoutOpen, value);
    }

    public bool IsSubfoldersDisabled { get; private set; }
    public bool IsGitIgnoreDisabled { get; private set; }
    public bool IsHiddenIncluded { get; private set; }
    public bool IsSymlinksFollowed { get; private set; }
    public bool IsCaseSensitive { get; private set; }
    public bool IsBinaryIncluded { get; private set; }

    public int LastTokenStart { get; private set; }
    public int LastTokenEnd { get; private set; }

    public IReadOnlyList<SearchReferenceEntry> ReferenceEntries => SearchAutocompleteEngine.ReferenceEntries;
    public IReadOnlyList<string> StarterExamples => SearchAutocompleteEngine.StarterExamples;

    public string SaveSearchToolTip => OperatingSystem.IsMacOS()
        ? "Save this search to Bookmarks (⌘D)"
        : "Save this search to Bookmarks (Ctrl+D)";

    public void UpdateActiveOptionStates(string? queryText)
    {
        var parsed = SearchQueryParser.Parse(queryText ?? string.Empty);
        IsSubfoldersDisabled = !parsed.Recursive;
        IsGitIgnoreDisabled = !parsed.RespectIgnoreFiles;
        IsHiddenIncluded = parsed.IncludeHidden;
        IsSymlinksFollowed = parsed.FollowSymlinks;
        IsCaseSensitive = parsed.CaseSensitivity == CaseSensitivityMode.Sensitive;
        IsBinaryIncluded = parsed.IncludeBinary;
        this.RaisePropertyChanged(nameof(IsSubfoldersDisabled));
        this.RaisePropertyChanged(nameof(IsGitIgnoreDisabled));
        this.RaisePropertyChanged(nameof(IsHiddenIncluded));
        this.RaisePropertyChanged(nameof(IsSymlinksFollowed));
        this.RaisePropertyChanged(nameof(IsCaseSensitive));
        this.RaisePropertyChanged(nameof(IsBinaryIncluded));
    }

    public void LoadRecentQueries(IReadOnlyList<string> entries)
    {
        RecentQueries.Clear();
        foreach (var entry in entries)
        {
            if (!string.IsNullOrWhiteSpace(entry))
            {
                RecentQueries.Add(entry);
            }
        }
    }

    public void UpdateAutocomplete(string queryText, int caretIndex, bool openIfEmpty = false)
    {
        var (start, end, items) = SearchAutocompleteEngine.GetSuggestions(queryText, caretIndex);
        LastTokenStart = start;
        LastTokenEnd = end;
        Suggestions.Clear();
        foreach (var item in items)
        {
            Suggestions.Add(item);
        }

        SelectedSuggestionIndex = Suggestions.Count > 0 ? 0 : -1;
        IsAutocompleteOpen = Suggestions.Count > 0 && (openIfEmpty || !string.IsNullOrEmpty(GetCurrentToken(queryText, start, caretIndex)));
    }

    public void ClosePopups()
    {
        IsAutocompleteOpen = false;
        IsReferenceFlyoutOpen = false;
    }

    public (string NewText, int NewCaret)? CommitSelectedSuggestion(string queryText)
    {
        if (!IsAutocompleteOpen || _selectedSuggestionIndex < 0 || _selectedSuggestionIndex >= Suggestions.Count)
        {
            return null;
        }

        var item = Suggestions[_selectedSuggestionIndex];
        var result = SearchAutocompleteEngine.ApplySuggestion(queryText, LastTokenStart, LastTokenEnd, item);
        IsAutocompleteOpen = false;
        return result;
    }

    public void MoveSuggestionSelection(int delta)
    {
        if (Suggestions.Count == 0)
        {
            SelectedSuggestionIndex = -1;
            return;
        }

        SelectedSuggestionIndex = _selectedSuggestionIndex < 0
            ? 0
            : Math.Clamp(_selectedSuggestionIndex + delta, 0, Suggestions.Count - 1);
    }

    public static (string NewText, int NewCaret) SetOrToggleFacet(string? queryText, string facetKey, string? facetValue)
    {
        var tokens = TokenizePreservingQuotes(queryText ?? string.Empty);
        var prefix = facetKey + ":";
        tokens.RemoveAll(t => t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(facetValue))
        {
            tokens.Add(prefix + facetValue);
        }

        var next = string.Join(' ', tokens);
        return (next, next.Length);
    }

    internal static List<string> TokenizePreservingQuotes(string text)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '"' && (i == 0 || text[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
                current.Append(ch);
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static string GetCurrentToken(string text, int start, int caret)
    {
        var s = Math.Clamp(start, 0, text.Length);
        var c = Math.Clamp(caret, s, text.Length);
        return text.Substring(s, c - s);
    }
}
