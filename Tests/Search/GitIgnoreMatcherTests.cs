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
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Internal;
using Xunit;

namespace CrabCommander.Tests.Search;

using Directory = System.IO.Directory;

public class GitIgnoreMatcherTests : IDisposable
{
    private readonly string _root;

    public GitIgnoreMatcherTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.GitIgnore.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void FromRules_SupportsNegationTrailingSlashAnchoredAndComments()
    {
        var matcher = GitIgnoreMatcher.FromRules(
            [
                "# ignore logs except important.log",
                "*.log",
                "!important.log",
                @"#escaped-hash",
                @"\#literal-hash.txt",
                "build/",
                "/root-only.txt",
                "docs/*.draft",
            ],
            basePath: "/repo",
            caseSensitive: true);

        Assert.True(matcher.IsIgnored("/repo/app.log", isDirectory: false));
        Assert.True(matcher.IsIgnored("/repo/sub/app.log", isDirectory: false));
        Assert.False(matcher.IsIgnored("/repo/important.log", isDirectory: false));
        Assert.False(matcher.IsIgnored("/repo/sub/important.log", isDirectory: false));

        // Escaped '#' matches literal filename, while '#' comment is ignored
        Assert.True(matcher.IsIgnored("/repo/#literal-hash.txt", isDirectory: false));
        Assert.False(matcher.IsIgnored("/repo/#escaped-hash", isDirectory: false));

        // Trailing '/' applies only to directories, not regular files named "build"
        Assert.True(matcher.IsIgnored("/repo/build", isDirectory: true));
        Assert.True(matcher.IsIgnored("/repo/sub/build", isDirectory: true));
        Assert.False(matcher.IsIgnored("/repo/build", isDirectory: false));

        // Anchored leading '/' matches only at root
        Assert.True(matcher.IsIgnored("/repo/root-only.txt", isDirectory: false));
        Assert.False(matcher.IsIgnored("/repo/sub/root-only.txt", isDirectory: false));

        // Rule containing internal '/' is anchored to basePath
        Assert.True(matcher.IsIgnored("/repo/docs/spec.draft", isDirectory: false));
        Assert.False(matcher.IsIgnored("/repo/sub/docs/spec.draft", isDirectory: false));
    }

    [Fact]
    public void FromRules_SupportsCharacterClassesAndDoubleStarGlobs()
    {
        var matcher = GitIgnoreMatcher.FromRules(
            [
                "temp[0-9].txt",
                "note[!0-9].txt",
                "**/generated/*.cs",
                "dist/**",
                "a/**/b.txt",
            ],
            basePath: "/repo",
            caseSensitive: true);

        Assert.True(matcher.IsIgnored("/repo/temp3.txt", isDirectory: false));
        Assert.False(matcher.IsIgnored("/repo/tempa.txt", isDirectory: false));

        Assert.True(matcher.IsIgnored("/repo/notea.txt", isDirectory: false));
        Assert.False(matcher.IsIgnored("/repo/note5.txt", isDirectory: false));

        Assert.True(matcher.IsIgnored("/repo/generated/model.cs", isDirectory: false));
        Assert.True(matcher.IsIgnored("/repo/src/sub/generated/model.cs", isDirectory: false));

        Assert.True(matcher.IsIgnored("/repo/dist/bundle.js", isDirectory: false));
        Assert.True(matcher.IsIgnored("/repo/dist/sub/chunk.js", isDirectory: false));
        Assert.False(matcher.IsIgnored("/repo/dist", isDirectory: true));

        Assert.True(matcher.IsIgnored("/repo/a/b.txt", isDirectory: false));
        Assert.True(matcher.IsIgnored("/repo/a/x/y/b.txt", isDirectory: false));
        Assert.False(matcher.IsIgnored("/repo/other/a/b.txt", isDirectory: false));
    }

    [Fact]
    public void PrecedenceAndNesting_HonorGitExcludeGitIgnoreAndDotIgnoreAndAncestorPruning()
    {
        // Repo structure:
        //   _root/.git/info/exclude -> *.local
        //   _root/.gitignore        -> *.log, !force-keep.local, ignored_dir/
        //   _root/.ignore           -> !keep.log
        //   _root/sub/.gitignore    -> *.tmp
        var gitInfoDir = Path.Combine(_root, ".git", "info");
        Directory.CreateDirectory(gitInfoDir);
        File.WriteAllText(Path.Combine(gitInfoDir, "exclude"), "*.local\n");
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "*.log\n!force-keep.local\nignored_dir/\n");
        File.WriteAllText(Path.Combine(_root, ".ignore"), "!keep.log\n");

        var subDir = Path.Combine(_root, "sub");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, ".gitignore"), "*.tmp\n");

        var ignoredDir = Path.Combine(_root, "ignored_dir");
        Directory.CreateDirectory(ignoredDir);
        File.WriteAllText(Path.Combine(ignoredDir, "secret.txt"), "inside ignored dir");

        var matcher = GitIgnoreMatcher.FromDirectory(_root, caseSensitive: true);
        var rootScope = matcher.RootScope;
        Assert.NotNull(rootScope);

        // .git/info/exclude + .gitignore negation precedence
        Assert.True(matcher.IsIgnored(rootScope, Path.Combine(_root, "scratch.local"), isDirectory: false));
        Assert.False(matcher.IsIgnored(rootScope, Path.Combine(_root, "force-keep.local"), isDirectory: false));

        // .ignore overrides .gitignore within the same directory
        Assert.True(matcher.IsIgnored(rootScope, Path.Combine(_root, "debug.log"), isDirectory: false));
        Assert.False(matcher.IsIgnored(rootScope, Path.Combine(_root, "keep.log"), isDirectory: false));

        // Ancestor directory pruning: descendant under ignored_dir/ is ignored by IsIgnored
        Assert.True(matcher.IsIgnored(rootScope, ignoredDir, isDirectory: true));
        Assert.True(matcher.IsIgnored(rootScope, Path.Combine(ignoredDir, "secret.txt"), isDirectory: false));

        // Child scope inherits parent rules and adds sub/.gitignore
        var subScope = matcher.EnterDirectory(subDir, rootScope);
        Assert.True(matcher.IsIgnored(subScope, Path.Combine(subDir, "cache.tmp"), isDirectory: false));
        Assert.True(matcher.IsIgnored(subScope, Path.Combine(subDir, "sub.log"), isDirectory: false));
        Assert.False(matcher.IsIgnored(subScope, Path.Combine(_root, "root.tmp"), isDirectory: false));

        // Subdirectory-rooted CreateRootScope still walks up to .git repo root
        var rootedAtSub = GitIgnoreMatcher.FromDirectory(subDir, caseSensitive: true);
        Assert.True(rootedAtSub.IsIgnored(Path.Combine(subDir, "sub.log"), isDirectory: false));
        Assert.True(rootedAtSub.IsIgnored(Path.Combine(subDir, "scratch.local"), isDirectory: false));
        Assert.True(rootedAtSub.IsIgnored(Path.Combine(subDir, "cache.tmp"), isDirectory: false));
    }

    [Fact]
    public async Task InternalFileWalker_PrunesIgnoredDirectoriesBeforeDescending()
    {
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "pruned_dir/\n*.ignored\n");
        var prunedDir = Path.Combine(_root, "pruned_dir");
        var deepPruned = Path.Combine(prunedDir, "deep", "nested");
        Directory.CreateDirectory(deepPruned);
        for (var i = 0; i < 15; i++)
        {
            File.WriteAllText(Path.Combine(deepPruned, $"never_scanned_{i}.txt"), "x");
        }

        var keptDir = Path.Combine(_root, "kept");
        Directory.CreateDirectory(keptDir);
        File.WriteAllText(Path.Combine(keptDir, "visible.txt"), "ok");
        File.WriteAllText(Path.Combine(keptDir, "skip.ignored"), "no");

        var walker = new InternalFileWalker { IsWindowsHost = false };
        var batches = await CollectAllAsync(walker.SearchAsync(new SearchFilesQuery
        {
            RootPaths = [_root],
            RespectIgnoreFiles = true,
        }));

        var names = batches.SelectMany(b => b.Hits).Select(h => h.Entry.Name).ToList();
        Assert.Contains("visible.txt", names);
        Assert.DoesNotContain("pruned_dir", names);
        Assert.DoesNotContain("skip.ignored", names);
        Assert.DoesNotContain(names, n => n.StartsWith("never_scanned_", StringComparison.Ordinal));

        // Early pruning means EntriesScanned never counted the 15 deep files + 2 nested dirs inside pruned_dir
        var finalStats = batches[^1].Progress;
        Assert.True(finalStats.EntriesScanned < 10, $"Expected early pruning (< 10 scanned), got {finalStats.EntriesScanned}.");
    }

    private static async Task<System.Collections.Generic.List<T>> CollectAllAsync<T>(System.Collections.Generic.IAsyncEnumerable<T> source)
    {
        var list = new System.Collections.Generic.List<T>();
        await foreach (var item in source)
        {
            list.Add(item);
        }

        return list;
    }
}
