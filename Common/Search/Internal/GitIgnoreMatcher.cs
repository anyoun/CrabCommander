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
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace CrabCommander.Common.Search.Internal;

using Directory = System.IO.Directory;

/// <summary>
/// Pure managed <c>.gitignore</c>, <c>.ignore</c>, and <c>.git/info/exclude</c> matcher with
/// directory-scoped rule stacks and early directory pruning.
/// </summary>
public sealed class GitIgnoreMatcher
{
    public static GitIgnoreMatcher Empty { get; } = new(caseSensitive: !OperatingSystem.IsWindows());

    private readonly bool _caseSensitive;
    private readonly GitIgnoreScope? _rootScope;

    public GitIgnoreMatcher(bool caseSensitive = true)
    {
        _caseSensitive = caseSensitive;
    }

    private GitIgnoreMatcher(bool caseSensitive, GitIgnoreScope? rootScope)
    {
        _caseSensitive = caseSensitive;
        _rootScope = rootScope;
    }

    public static GitIgnoreMatcher FromDirectory(string rootDirectory, bool? caseSensitive = null)
    {
        var sensitive = caseSensitive ?? !OperatingSystem.IsWindows();
        var matcher = new GitIgnoreMatcher(sensitive);
        var scope = matcher.CreateRootScope(rootDirectory);
        return new GitIgnoreMatcher(sensitive, scope);
    }

    public static GitIgnoreMatcher FromRules(IEnumerable<string> lines, string basePath = "", bool caseSensitive = true)
    {
        var rules = ParseRules(lines, caseSensitive);
        var normBase = NormalizeDir(basePath);
        var scope = rules.Count > 0 ? new GitIgnoreScope(null, normBase, rules) : null;
        return new GitIgnoreMatcher(caseSensitive, scope);
    }

    public GitIgnoreScope? RootScope => _rootScope;

    public bool IsIgnored(string path, bool isDirectory)
    {
        if (_rootScope is null || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return IsIgnored(_rootScope, path, isDirectory);
    }

    public GitIgnoreScope? CreateRootScope(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            return null;
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(rootDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }

        // Collect ancestors up to a .git repository root (if present) so searches rooted inside
        // a subdirectory still honor repo-level .git/info/exclude and .gitignore files.
        var ancestors = new List<string>();
        var current = new DirectoryInfo(fullRoot);
        var foundGitRepo = false;

        while (current is not null)
        {
            ancestors.Add(current.FullName);
            var gitPath = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
            {
                foundGitRepo = true;
                break;
            }

            current = current.Parent;
        }

        if (!foundGitRepo)
        {
            // Outside a git repository, only load rules from rootDirectory itself.
            return EnterDirectory(fullRoot, null);
        }

        GitIgnoreScope? scope = null;
        for (var i = ancestors.Count - 1; i >= 0; i--)
        {
            scope = EnterDirectory(ancestors[i], scope);
        }

        return scope;
    }

    public GitIgnoreScope? EnterDirectory(string directoryFullPath, GitIgnoreScope? parentScope)
    {
        if (string.IsNullOrWhiteSpace(directoryFullPath))
        {
            return parentScope;
        }

        var rules = new List<GitIgnoreRule>();

        // Precedence order (later wins): .git/info/exclude -> .gitignore -> .ignore
        var excludePath = Path.Combine(directoryFullPath, ".git", "info", "exclude");
        TryReadIgnoreFile(excludePath, rules);

        var gitIgnorePath = Path.Combine(directoryFullPath, ".gitignore");
        TryReadIgnoreFile(gitIgnorePath, rules);

        var ignorePath = Path.Combine(directoryFullPath, ".ignore");
        TryReadIgnoreFile(ignorePath, rules);

        if (rules.Count == 0)
        {
            return parentScope;
        }

        return new GitIgnoreScope(parentScope, NormalizeDir(directoryFullPath), rules);
    }

    public GitIgnoreScope? AddRules(string baseDirectory, IEnumerable<string> lines, GitIgnoreScope? parentScope)
    {
        var parsed = ParseRules(lines, _caseSensitive);
        if (parsed.Count == 0)
        {
            return parentScope;
        }

        return new GitIgnoreScope(parentScope, NormalizeDir(baseDirectory), parsed);
    }

    public bool IsIgnored(GitIgnoreScope? scope, string entryPath, bool isDirectory)
    {
        if (scope is null || string.IsNullOrWhiteSpace(entryPath))
        {
            return false;
        }

        var normalized = NormalizeEntryPath(entryPath);
        if (normalized.Length == 0)
        {
            return false;
        }

        var scopes = scope.FlattenFromRoot();

        // Check ancestor directories first relative to the outermost base so that if an ancestor
        // directory is ignored (e.g. "build/"), descendants ("build/important.txt") are also ignored.
        var rootBase = scopes[0].BaseDir;
        var relStart = GetRelativeStartIndex(normalized, rootBase, _caseSensitive);
        if (relStart >= 0)
        {
            var slashIdx = normalized.IndexOf('/', relStart);
            while (slashIdx >= 0)
            {
                var ancestorDir = normalized[..slashIdx];
                if (IsSingleEntryIgnored(scopes, ancestorDir, isDirectory: true, _caseSensitive))
                {
                    return true;
                }

                slashIdx = normalized.IndexOf('/', slashIdx + 1);
            }
        }

        return IsSingleEntryIgnored(scopes, normalized, isDirectory, _caseSensitive);
    }

    /// <summary>
    /// Fast single-entry check used during top-down directory traversal where parent directories
    /// have already been checked and pruned.
    /// </summary>
    internal bool IsSingleEntryIgnored(GitIgnoreScope? scope, string entryPath, bool isDirectory)
    {
        if (scope is null || string.IsNullOrWhiteSpace(entryPath))
        {
            return false;
        }

        var normalized = NormalizeEntryPath(entryPath);
        if (normalized.Length == 0)
        {
            return false;
        }

        return IsSingleEntryIgnored(scope.FlattenFromRoot(), normalized, isDirectory, _caseSensitive);
    }

    private static bool IsSingleEntryIgnored(
        IReadOnlyList<GitIgnoreScope> scopes,
        string normalizedEntryPath,
        bool isDirectory,
        bool caseSensitive)
    {
        var lastSlash = normalizedEntryPath.LastIndexOf('/');
        var basename = lastSlash >= 0 ? normalizedEntryPath[(lastSlash + 1)..] : normalizedEntryPath;
        var ignored = false;

        for (var s = 0; s < scopes.Count; s++)
        {
            var scope = scopes[s];
            var relStart = GetRelativeStartIndex(normalizedEntryPath, scope.BaseDir, caseSensitive);
            if (relStart < 0)
            {
                continue;
            }

            var relPath = relStart == 0 ? normalizedEntryPath : normalizedEntryPath[relStart..];
            if (relPath.Length == 0)
            {
                continue;
            }

            var rules = scope.Rules;
            for (var r = 0; r < rules.Count; r++)
            {
                var rule = rules[r];
                if (rule.DirectoryOnly && !isDirectory)
                {
                    continue;
                }

                if (rule.IsNegation && !ignored)
                {
                    continue;
                }

                if (!rule.IsNegation && ignored)
                {
                    continue;
                }

                var target = rule.IsAnchored ? relPath : basename;
                if (rule.IsMatch(target))
                {
                    ignored = !rule.IsNegation;
                }
            }
        }

        return ignored;
    }

    private static int GetRelativeStartIndex(string normalizedPath, string baseDir, bool caseSensitive)
    {
        if (baseDir.Length == 0)
        {
            return 0;
        }

        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (baseDir == "/")
        {
            return normalizedPath.StartsWith('/') ? 1 : 0;
        }

        if (!normalizedPath.StartsWith(baseDir, comparison))
        {
            return -1;
        }

        if (normalizedPath.Length == baseDir.Length)
        {
            return normalizedPath.Length;
        }

        return normalizedPath[baseDir.Length] == '/' ? baseDir.Length + 1 : -1;
    }

    private void TryReadIgnoreFile(string filePath, List<GitIgnoreRule> target)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            while (reader.ReadLine() is { } line)
            {
                if (TryParseRule(line, _caseSensitive, out var rule))
                {
                    target.Add(rule);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    internal static List<GitIgnoreRule> ParseRules(IEnumerable<string> lines, bool caseSensitive)
    {
        var rules = new List<GitIgnoreRule>();
        foreach (var line in lines)
        {
            if (TryParseRule(line, caseSensitive, out var rule))
            {
                rules.Add(rule);
            }
        }

        return rules;
    }

    internal static bool TryParseRule(string rawLine, bool caseSensitive, out GitIgnoreRule rule)
    {
        rule = default!;
        if (string.IsNullOrEmpty(rawLine))
        {
            return false;
        }

        var line = rawLine.TrimEnd('\r');
        line = TrimUnescapedTrailingSpaces(line);
        if (line.Length == 0)
        {
            return false;
        }

        if (line[0] == '#')
        {
            return false;
        }

        var isNegation = false;
        if (line[0] == '!')
        {
            isNegation = true;
            line = line[1..];
            if (line.Length == 0)
            {
                return false;
            }
        }

        var directoryOnly = false;
        if (EndsWithUnescapedSlash(line))
        {
            directoryOnly = true;
            line = line[..^1];
            if (line.Length == 0)
            {
                return false;
            }
        }

        var hasLeadingSlash = line[0] == '/';
        if (hasLeadingSlash)
        {
            line = line[1..];
            if (line.Length == 0)
            {
                return false;
            }
        }

        var isAnchored = hasLeadingSlash || ContainsUnescapedSlash(line);

        var regex = CompileGlobToRegex(line, caseSensitive);
        if (regex is null)
        {
            return false;
        }

        rule = new GitIgnoreRule(isNegation, directoryOnly, isAnchored, regex);
        return true;
    }

    private static string TrimUnescapedTrailingSpaces(string line)
    {
        var end = line.Length;
        while (end > 0 && line[end - 1] == ' ')
        {
            // Count preceding backslashes
            var backslashes = 0;
            var j = end - 2;
            while (j >= 0 && line[j] == '\\')
            {
                backslashes++;
                j--;
            }

            if ((backslashes & 1) == 1)
            {
                break;
            }

            end--;
        }

        return line[..end];
    }

    private static bool EndsWithUnescapedSlash(string line)
    {
        if (line.Length == 0 || line[^1] != '/')
        {
            return false;
        }

        var backslashes = 0;
        for (var i = line.Length - 2; i >= 0 && line[i] == '\\'; i--)
        {
            backslashes++;
        }

        return (backslashes & 1) == 0;
    }

    private static bool ContainsUnescapedSlash(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\')
            {
                i++;
                continue;
            }

            if (line[i] == '/')
            {
                return true;
            }
        }

        return false;
    }

    private static Regex? CompileGlobToRegex(string pattern, bool caseSensitive)
    {
        var sb = new StringBuilder(pattern.Length * 2 + 8);
        sb.Append('^');

        var i = 0;
        var len = pattern.Length;
        while (i < len)
        {
            var ch = pattern[i];
            if (ch == '\\')
            {
                if (i + 1 < len)
                {
                    sb.Append(Regex.Escape(pattern[i + 1].ToString()));
                    i += 2;
                }
                else
                {
                    sb.Append(@"\\");
                    i++;
                }

                continue;
            }

            if (ch == '*')
            {
                var isDoubleStar = i + 1 < len && pattern[i + 1] == '*';
                if (isDoubleStar)
                {
                    // Consume any additional consecutive '*'
                    var starEnd = i + 2;
                    while (starEnd < len && pattern[starEnd] == '*')
                    {
                        starEnd++;
                    }

                    var atStart = i == 0 || pattern[i - 1] == '/';
                    var followedBySlash = starEnd < len && pattern[starEnd] == '/';
                    var atEnd = starEnd == len;

                    if (atStart && followedBySlash)
                    {
                        // "**/" at start or "/ ** /" in middle matches zero or more directories.
                        sb.Append("(?:.+/)?");
                        i = starEnd + 1;
                        continue;
                    }

                    if (atStart && atEnd)
                    {
                        // "**" at start/end (including "/**") matches one or more non-empty chars (or anything).
                        sb.Append(".+");
                        i = starEnd;
                        continue;
                    }

                    // Other "**" behaves as ".*"
                    sb.Append(".*");
                    i = starEnd;
                    continue;
                }

                sb.Append("[^/]*");
                i++;
                continue;
            }

            if (ch == '?')
            {
                sb.Append("[^/]");
                i++;
                continue;
            }

            if (ch == '[')
            {
                var closeIdx = FindClosingBracket(pattern, i + 1);
                if (closeIdx > i + 1)
                {
                    var classBody = pattern.Substring(i + 1, closeIdx - i - 1);
                    sb.Append('[');
                    if (classBody.StartsWith('!') || classBody.StartsWith('^'))
                    {
                        sb.Append('^');
                        AppendCharClassBody(sb, classBody[1..]);
                    }
                    else
                    {
                        AppendCharClassBody(sb, classBody);
                    }
                    sb.Append(']');
                    i = closeIdx + 1;
                    continue;
                }

                sb.Append(@"\[");
                i++;
                continue;
            }

            sb.Append(Regex.Escape(ch.ToString()));
            i++;
        }

        sb.Append('$');

        var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
        if (!caseSensitive)
        {
            options |= RegexOptions.IgnoreCase;
        }

        try
        {
            return new Regex(sb.ToString(), options, TimeSpan.FromMilliseconds(250));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static int FindClosingBracket(string pattern, int start)
    {
        var idx = start;
        if (idx < pattern.Length && (pattern[idx] == '!' || pattern[idx] == '^'))
        {
            idx++;
        }

        if (idx < pattern.Length && pattern[idx] == ']')
        {
            idx++;
        }

        while (idx < pattern.Length)
        {
            if (pattern[idx] == '\\')
            {
                idx += 2;
                continue;
            }

            if (pattern[idx] == ']')
            {
                return idx;
            }

            idx++;
        }

        return -1;
    }

    private static void AppendCharClassBody(StringBuilder sb, string body)
    {
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '\\' && i + 1 < body.Length)
            {
                sb.Append('\\').Append(body[i + 1]);
                i++;
            }
            else if (c == '[' || c == ']')
            {
                sb.Append('\\').Append(c);
            }
            else
            {
                sb.Append(c);
            }
        }
    }

    private static string NormalizeDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return string.Empty;
        }

        var unified = dir.Trim().Replace('\\', '/');
        if (unified == "/")
        {
            return "/";
        }

        return unified.TrimEnd('/');
    }

    private static string NormalizeEntryPath(string path)
    {
        var unified = path.Trim().Replace('\\', '/');
        if (unified == "/")
        {
            return "/";
        }

        return unified.TrimEnd('/');
    }

    public sealed class GitIgnoreScope
    {
        internal GitIgnoreScope? Parent { get; }
        internal string BaseDir { get; }
        internal IReadOnlyList<GitIgnoreRule> Rules { get; }

        internal GitIgnoreScope(GitIgnoreScope? parent, string baseDir, IReadOnlyList<GitIgnoreRule> rules)
        {
            Parent = parent;
            BaseDir = baseDir;
            Rules = rules;
        }

        internal IReadOnlyList<GitIgnoreScope> FlattenFromRoot()
        {
            var count = 0;
            for (var c = this; c is not null; c = c.Parent)
            {
                count++;
            }

            var array = new GitIgnoreScope[count];
            var idx = count - 1;
            for (var c = this; c is not null; c = c.Parent)
            {
                array[idx--] = c;
            }

            return array;
        }
    }

    internal readonly record struct GitIgnoreRule(
        bool IsNegation,
        bool DirectoryOnly,
        bool IsAnchored,
        Regex Pattern)
    {
        public bool IsMatch(string input)
        {
            try
            {
                return Pattern.IsMatch(input);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
    }
}
