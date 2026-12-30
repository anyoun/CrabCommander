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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Internal;
using Xunit;

namespace CrabCommander.Tests.Search;

using Directory = System.IO.Directory;

public class InternalFileWalkerTests : IDisposable
{
    private readonly string _root;

    public InternalFileWalkerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.FileWalker.{Guid.NewGuid():N}");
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
    public async Task ParallelWalk_DepthAndNonRecursive_RespectMaxDepthAndHiddenAndIgnoreFlags()
    {
        var depth1 = Path.Combine(_root, "d1");
        var depth2 = Path.Combine(depth1, "d2");
        var depth3 = Path.Combine(depth2, "d3");
        Directory.CreateDirectory(depth3);

        File.WriteAllText(Path.Combine(_root, "root.txt"), "r");
        File.WriteAllText(Path.Combine(depth1, "level1.txt"), "1");
        File.WriteAllText(Path.Combine(depth2, "level2.txt"), "2");
        File.WriteAllText(Path.Combine(depth3, "level3.txt"), "3");

        File.WriteAllText(Path.Combine(_root, ".hidden.txt"), "h");
        var hiddenDir = Path.Combine(_root, ".secret");
        Directory.CreateDirectory(hiddenDir);
        File.WriteAllText(Path.Combine(hiddenDir, "inside.txt"), "s");

        File.WriteAllText(Path.Combine(_root, ".gitignore"), "*.ignored\n");
        File.WriteAllText(Path.Combine(_root, "skip.ignored"), "i");

        // Multi-branch fanout to exercise parallel workers
        for (var b = 0; b < 6; b++)
        {
            var branch = Path.Combine(_root, $"branch_{b}");
            Directory.CreateDirectory(branch);
            File.WriteAllText(Path.Combine(branch, $"item_{b}.cs"), "class C {}");
        }

        var walker = new InternalFileWalker { IsWindowsHost = false };

        // Recursive = false: only direct children of _root (no hidden, no .ignored)
        var flat = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [_root],
            Recursive = false,
            IncludeHidden = false,
            RespectIgnoreFiles = true,
        });
        Assert.Contains("root.txt", flat);
        Assert.Contains("d1", flat);
        Assert.DoesNotContain("level1.txt", flat);
        Assert.DoesNotContain(".hidden.txt", flat);
        Assert.DoesNotContain("skip.ignored", flat);

        // MaxDepth = 2: includes root.txt (depth 1), d1 (depth 1), level1.txt (depth 2), d2 (depth 2), NOT level2.txt (depth 3)
        var maxDepth2 = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [_root],
            MaxDepth = 2,
            IncludeHidden = false,
            RespectIgnoreFiles = true,
        });
        Assert.Contains("root.txt", maxDepth2);
        Assert.Contains("level1.txt", maxDepth2);
        Assert.Contains("d2", maxDepth2);
        Assert.DoesNotContain("level2.txt", maxDepth2);
        Assert.DoesNotContain("level3.txt", maxDepth2);

        // IncludeHidden = true & RespectIgnoreFiles = false reveals hidden and .ignored entries
        var all = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [_root],
            IncludeHidden = true,
            RespectIgnoreFiles = false,
        });
        Assert.Contains(".hidden.txt", all);
        Assert.Contains("inside.txt", all);
        Assert.Contains("skip.ignored", all);
        Assert.Contains("level3.txt", all);
        Assert.Contains("item_5.cs", all);
    }

    [Fact]
    public async Task SymlinkLoopProtection_SkipsSymlinksByDefaultAndGuardsCyclesWhenFollowed()
    {
        var dirA = Path.Combine(_root, "a");
        var dirB = Path.Combine(_root, "b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        File.WriteAllText(Path.Combine(dirA, "file_a.txt"), "a");
        File.WriteAllText(Path.Combine(dirB, "file_b.txt"), "b");

        var loopInA = Path.Combine(dirA, "to_b");
        var loopInB = Path.Combine(dirB, "to_a");
        try
        {
            Directory.CreateSymbolicLink(loopInA, dirB);
            Directory.CreateSymbolicLink(loopInB, dirA);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Windows without Developer Mode / elevated symlink privilege
            return;
        }

        var walker = new InternalFileWalker { IsWindowsHost = false };

        // FollowSymlinks = false: symlinks skipped by default
        var noFollow = await CollectPathsAsync(walker, new SearchFilesQuery
        {
            RootPaths = [dirA],
            FollowSymlinks = false,
        });
        Assert.Contains(Path.Combine(dirA, "file_a.txt"), noFollow);
        Assert.DoesNotContain(noFollow, p => p.Contains("file_b.txt", StringComparison.Ordinal));

        // FollowSymlinks = true: follows to_b into dirB, finds file_b.txt, and terminates despite a <-> b cycle
        var follow = await CollectPathsAsync(walker, new SearchFilesQuery
        {
            RootPaths = [dirA],
            FollowSymlinks = true,
        });
        Assert.Contains(Path.Combine(dirA, "file_a.txt"), follow);
        Assert.Contains(follow, p => p.EndsWith("file_b.txt", StringComparison.Ordinal));

        // type:symlink with FollowSymlinks = false still reports symlink entry without descending into it
        var symlinksOnly = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [dirA],
            FollowSymlinks = false,
            TypeFilter = "symlinks",
        });
        Assert.Equal(["to_b"], symlinksOnly);
    }

    [Fact]
    public async Task RootResolution_HandlesComputerRootEmptyRootsAndMissingDirectory()
    {
        var drive1 = Path.Combine(_root, "drive_c");
        var drive2 = Path.Combine(_root, "drive_d");
        var unready = Path.Combine(_root, "drive_f");
        Directory.CreateDirectory(drive1);
        Directory.CreateDirectory(drive2);
        Directory.CreateDirectory(unready);
        File.WriteAllText(Path.Combine(drive1, "from_c.txt"), "c");
        File.WriteAllText(Path.Combine(drive2, "from_d.txt"), "d");
        File.WriteAllText(Path.Combine(unready, "from_f.txt"), "f");

        Task<IReadOnlyList<DriveVolume>> FakeDrives(CancellationToken ct) => Task.FromResult<IReadOnlyList<DriveVolume>>(
        [
            new DriveVolume("C:", drive1, "OS", "Fixed", 1000, 500, true, "NTFS"),
            new DriveVolume("D:", drive2, "Data", "Fixed", 1000, 500, true, "NTFS"),
            new DriveVolume("F:", unready, "CD", "CDRom", null, null, false, ""),
        ]);

        // Non-Windows host: empty roots resolve to ["/"] and computer:// throws DirectoryNotFoundException
        var posixResolved = await InternalFileWalker.ResolveRootPathsAsync([], isWindowsHost: false, FakeDrives, CancellationToken.None);
        Assert.Equal(["/"], posixResolved);

        var posixWalker = new InternalFileWalker(FakeDrives) { IsWindowsHost = false };
        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () =>
        {
            await foreach (var _ in posixWalker.SearchAsync(new SearchFilesQuery { RootPaths = [FileSystemPath.ComputerRootPath] }))
            {
            }
        });

        // Missing explicit directory throws DirectoryNotFoundException
        var missingPath = Path.Combine(_root, "does-not-exist");
        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () =>
        {
            await foreach (var _ in posixWalker.SearchAsync(new SearchFilesQuery { RootPaths = [missingPath] }))
            {
            }
        });

        // Windows host: computer:// and empty RootPaths expand to ready drives only
        var winWalker = new InternalFileWalker(FakeDrives) { IsWindowsHost = true };
        var fromComputerRoot = await CollectNamesAsync(winWalker, new SearchFilesQuery
        {
            RootPaths = [FileSystemPath.ComputerRootPath],
        });
        Assert.Contains("from_c.txt", fromComputerRoot);
        Assert.Contains("from_d.txt", fromComputerRoot);
        Assert.DoesNotContain("from_f.txt", fromComputerRoot);

        var fromEmptyRoots = await CollectNamesAsync(winWalker, new SearchFilesQuery
        {
            RootPaths = [],
        });
        Assert.Contains("from_c.txt", fromEmptyRoots);
        Assert.Contains("from_d.txt", fromEmptyRoots);
    }

    [Fact]
    public async Task MetadataPathTypeExtAndPatternModes_FilterAccurately()
    {
        var src = Path.Combine(_root, "src");
        var obj = Path.Combine(_root, "obj");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(obj);

        var targetCs = Path.Combine(src, "MyController.cs");
        var smallCs = Path.Combine(src, "Small.cs");
        var oldDoc = Path.Combine(src, "notes.md");
        var excludedCs = Path.Combine(src, "MyController.g.cs");
        var objCs = Path.Combine(obj, "MyController.cs");

        File.WriteAllText(targetCs, new string('c', 200));
        File.WriteAllText(smallCs, "c");
        File.WriteAllText(oldDoc, new string('m', 200));
        File.WriteAllText(excludedCs, new string('g', 200));
        File.WriteAllText(objCs, new string('o', 200));

        var cutoff = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(targetCs, cutoff.AddDays(5));
        File.SetLastWriteTimeUtc(oldDoc, cutoff.AddDays(-10));

        var walker = new InternalFileWalker { IsWindowsHost = false };

        var filtered = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [_root],
            IncludePathPrefixes = ["src"],
            ExcludeGlobs = ["obj"],
            ExcludeNameGlobs = ["*.g.cs"],
            IncludeGlobs = ["*.cs"],
            TypeFilter = "code",
            MinSizeBytes = 50,
            MinModifiedUtcTicks = cutoff.Ticks,
            NameTermGroups = [["*Controller*"]],
        });
        Assert.Equal(["MyController.cs"], filtered);

        // Regex match mode
        var regexHits = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [src],
            Query = @"^MyController\.cs$",
            MatchMode = PatternMatchMode.Regex,
            CaseSensitivity = CaseSensitivityMode.Sensitive,
        });
        Assert.Equal(["MyController.cs"], regexHits);

        // Fuzzy match mode
        var fuzzyHits = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [src],
            Query = "mctrl",
            MatchMode = PatternMatchMode.Fuzzy,
        });
        Assert.Contains("MyController.cs", fuzzyHits);

        // FoldersOnly + ExcludeTypeFilter
        var dirsOnly = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [_root],
            FoldersOnly = true,
            ExcludeGlobs = ["obj"],
        });
        Assert.Equal(["src"], dirsOnly);
    }

    [Fact]
    public async Task MaxResultsAndCancellation_TruncateAndCancelCleanly()
    {
        for (var i = 0; i < 40; i++)
        {
            File.WriteAllText(Path.Combine(_root, $"entry_{i:D2}.txt"), "x");
        }

        var walker = new InternalFileWalker { IsWindowsHost = false };
        var batches = new List<SearchFilesBatch>();
        await foreach (var batch in walker.SearchAsync(new SearchFilesQuery
        {
            RootPaths = [_root],
            MaxResults = 5,
        }))
        {
            batches.Add(batch);
        }

        var hits = batches.SelectMany(b => b.Hits).ToList();
        Assert.Equal(5, hits.Count);
        Assert.True(batches[^1].IsFinal);
        Assert.True(batches[^1].Progress.Truncated);
        Assert.Equal("max_results", batches[^1].Progress.TruncationReason);

        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in walker.SearchAsync(new SearchFilesQuery { RootPaths = [_root] }, preCancelled.Token))
            {
            }
        });

        using var inFlightCts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in walker.SearchAsync(new SearchFilesQuery { RootPaths = [_root] }, inFlightCts.Token))
            {
                inFlightCts.Cancel();
            }
        });
    }

    [Fact]
    public async Task EarlyDisposeAndMaxResults_WithOver600Files_DoNotDeadlock()
    {
        for (var d = 0; d < 10; d++)
        {
            var sub = Path.Combine(_root, $"sub_{d:D2}");
            Directory.CreateDirectory(sub);
            for (var f = 0; f < 65; f++)
            {
                File.WriteAllText(Path.Combine(sub, $"f_{f:D2}.txt"), "x");
            }
        }

        var walker = new InternalFileWalker { IsWindowsHost = false };

        // Early break / DisposeAsync without cancelling CancellationToken must drain/unwind cleanly
        await Task.Run(async () =>
        {
            await using var enumerator = walker.SearchAsync(new SearchFilesQuery
            {
                RootPaths = [_root],
            }).GetAsyncEnumerator();

            Assert.True(await enumerator.MoveNextAsync());
        }).WaitAsync(TimeSpan.FromSeconds(10));

        // MaxResults = 10 over 650+ entries drains cleanly without channel deadlock
        var capped = await Task.Run(async () =>
        {
            var list = new List<SearchFilesBatch>();
            await foreach (var batch in walker.SearchAsync(new SearchFilesQuery
            {
                RootPaths = [_root],
                MaxResults = 10,
            }))
            {
                list.Add(batch);
            }

            return list;
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(10, capped.SelectMany(b => b.Hits).Count());
        Assert.True(capped[^1].IsFinal);
        Assert.True(capped[^1].Progress.Truncated);
        Assert.Equal("max_results", capped[^1].Progress.TruncationReason);
    }

    [Theory]
    [InlineData(CaseSensitivityMode.Smart)]
    [InlineData(CaseSensitivityMode.Sensitive)]
    public async Task Extensions_AlwaysMatchAndExcludeCaseInsensitively_AcrossCaseModes(CaseSensitivityMode caseMode)
    {
        File.WriteAllText(Path.Combine(_root, "lower.cs"), "x");
        File.WriteAllText(Path.Combine(_root, "UPPER.CS"), "x");
        File.WriteAllText(Path.Combine(_root, "symbols.pdb"), "x");
        File.WriteAllText(Path.Combine(_root, "SYMBOLS.PDB"), "x");
        File.WriteAllText(Path.Combine(_root, "readme.txt"), "x");

        var parsedInclude = SearchQueryParser.Parse($"ext:CS case:{(caseMode == CaseSensitivityMode.Sensitive ? "sensitive" : "smart")}");
        Assert.True(parsedInclude.IsValid);

        var walker = new InternalFileWalker { IsWindowsHost = false };
        var includeNames = await CollectNamesAsync(walker, parsedInclude.ToSearchFilesQuery([_root]));
        Assert.Equal(["UPPER.CS", "lower.cs"], includeNames.OrderBy(x => x, StringComparer.Ordinal).ToArray());

        var parsedExclude = SearchQueryParser.Parse($"-ext:PDB case:{(caseMode == CaseSensitivityMode.Sensitive ? "sensitive" : "smart")}");
        Assert.True(parsedExclude.IsValid);

        var excludeNames = await CollectNamesAsync(walker, parsedExclude.ToSearchFilesQuery([_root]));
        Assert.Equal(["UPPER.CS", "lower.cs", "readme.txt"], excludeNames.OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task IncludePathPrefixes_PrunesUnrelatedSiblingSubtreesEarly()
    {
        var targetSub = Path.Combine(_root, "src", "Common");
        var siblingDeep = Path.Combine(_root, "other", "deep", "nested");
        Directory.CreateDirectory(targetSub);
        Directory.CreateDirectory(siblingDeep);
        File.WriteAllText(Path.Combine(targetSub, "Hit.cs"), "x");
        for (var i = 0; i < 15; i++)
        {
            File.WriteAllText(Path.Combine(siblingDeep, $"Skip_{i:D2}.cs"), "x");
        }

        var walker = new InternalFileWalker { IsWindowsHost = false };
        var batches = new List<SearchFilesBatch>();
        await foreach (var batch in walker.SearchAsync(new SearchFilesQuery
        {
            RootPaths = [_root],
            IncludePathPrefixes = ["src/Common"],
            RespectIgnoreFiles = false,
        }))
        {
            batches.Add(batch);
        }

        var hits = batches.SelectMany(b => b.Hits).Select(h => h.Entry.Name).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(["Common", "Hit.cs"], hits);

        // Root has 2 dirs ("src", "other"), "src" has 1 dir ("Common"), "Common" has 1 file ("Hit.cs") => 4 scanned entries;
        // none of the 15 files inside "other/deep/nested" are visited.
        Assert.True(batches[^1].Progress.EntriesScanned < 10, $"Expected sibling subtree pruning, scanned {batches[^1].Progress.EntriesScanned} entries.");
    }

    [Fact]
    public async Task IncludeAndExcludePathFilters_HonorCaseInsensitiveModeOnUnix()
    {
        var srcDir = Path.Combine(_root, "src");
        var buildDir = Path.Combine(srcDir, "build");
        Directory.CreateDirectory(buildDir);
        File.WriteAllText(Path.Combine(srcDir, "Program.cs"), "x");
        File.WriteAllText(Path.Combine(buildDir, "Artifact.cs"), "x");

        var walker = new InternalFileWalker { IsWindowsHost = false };

        var insensitive = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [_root],
            IncludePathPrefixes = ["SRC"],
            ExcludeGlobs = ["BUILD"],
            CaseSensitivity = CaseSensitivityMode.Insensitive,
            RespectIgnoreFiles = false,
        });
        Assert.Equal(["Program.cs", "src"], insensitive.OrderBy(x => x, StringComparer.Ordinal).ToArray());

        var sensitive = await CollectNamesAsync(walker, new SearchFilesQuery
        {
            RootPaths = [_root],
            IncludePathPrefixes = ["SRC"],
            ExcludeGlobs = ["BUILD"],
            CaseSensitivity = CaseSensitivityMode.Sensitive,
            RespectIgnoreFiles = false,
        });
        Assert.Empty(sensitive);
    }

    private static async Task<List<string>> CollectNamesAsync(InternalFileWalker walker, SearchFilesQuery query)
    {
        var names = new List<string>();
        await foreach (var batch in walker.SearchAsync(query))
        {
            names.AddRange(batch.Hits.Select(h => h.Entry.Name));
        }

        return names;
    }

    private static async Task<List<string>> CollectPathsAsync(InternalFileWalker walker, SearchFilesQuery query)
    {
        var paths = new List<string>();
        await foreach (var batch in walker.SearchAsync(query))
        {
            paths.AddRange(batch.Hits.Select(h => h.Entry.FullPath));
        }

        return paths;
    }
}
