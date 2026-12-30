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
using CrabCommander.Common.Search.Adapters;
using CrabCommander.Common.Search.Internal;
using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.Tests.Search;

using Directory = System.IO.Directory;

[Collection(HeadlessAvaloniaCollection.Name)]
public sealed class SpotlightLiveMacTests
{
    private static bool IsStrictLiveMode =>
        string.Equals(Environment.GetEnvironmentVariable("CRABCOMMANDER_LIVE_SPOTLIGHT"), "1", StringComparison.Ordinal);

    private static bool SkipLiveIndexers =>
        string.Equals(Environment.GetEnvironmentVariable("CRABCOMMANDER_SKIP_LIVE_INDEXERS"), "1", StringComparison.Ordinal);

    private static async Task<bool> EnsureSpotlightReadyOrSkipAsync(SpotlightAdapter adapter)
    {
        if (SkipLiveIndexers && !IsStrictLiveMode)
        {
            return false;
        }

        var status = await adapter.ProbeAsync(new SearchProbeOptions(ForceRefresh: true));
        if (status.IsAvailable)
        {
            return true;
        }

        if (IsStrictLiveMode)
        {
            Assert.Fail($"Expected live Spotlight to be available, got {status.StatusCode}: {status.DiagnosticMessage}");
        }

        return false;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CrabCommander.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static async Task<List<SearchFilesBatch>> CollectAsync(IAsyncEnumerable<SearchFilesBatch> stream)
    {
        var list = new List<SearchFilesBatch>();
        await foreach (var item in stream)
        {
            list.Add(item);
        }

        return list;
    }

    private static async Task<bool> IsRepoIndexedBySpotlightAsync(SpotlightAdapter adapter, string repoRoot)
    {
        var batches = await CollectAsync(adapter.SearchAsync(new SearchFilesQuery
        {
            RootPaths = [repoRoot],
            Query = "SpotlightAdapter",
            MatchMode = PatternMatchMode.Substring,
            RespectIgnoreFiles = false,
            MaxResults = 20,
        }));
        var hits = batches.SelectMany(b => b.Hits).ToList();
        if (hits.Count > 0)
        {
            return true;
        }

        if (IsStrictLiveMode)
        {
            Assert.Fail($"Expected Spotlight to return hits for 'SpotlightAdapter' under '{repoRoot}'.");
        }

        return false;
    }

    [Fact]
    public async Task SpotlightAdapter_LiveMac_ProbeAndCapabilityProbeReportReady()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var adapter = new SpotlightAdapter();
        if (!await EnsureSpotlightReadyOrSkipAsync(adapter))
        {
            return;
        }

        var probe = new SearchCapabilityProbe();
        var caps = await probe.ProbeAsync(new SearchProbeOptions(ForceRefresh: true));
        Assert.Equal("macos", caps.HostOs);
        Assert.Equal("mdfind", caps.IndexedSearch.ToolName);
        Assert.True(caps.IndexedSearch.IsAvailable);
        Assert.Equal("ready", caps.IndexedSearch.StatusCode);
    }

    [Fact]
    public async Task SpotlightAdapter_LiveMac_ExecutesSubstringGlobCaseAndFoldersOnlyWithWalkerParity()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var adapter = new SpotlightAdapter();
        if (!await EnsureSpotlightReadyOrSkipAsync(adapter))
        {
            return;
        }

        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        if (!await IsRepoIndexedBySpotlightAsync(adapter, repoRoot!))
        {
            return;
        }

        var walker = new InternalFileWalker();
        var expectedSpotlightPath = Path.Combine(repoRoot!, "Common", "Search", "Adapters", "SpotlightAdapter.cs");

        // Substring
        var subBatches = await CollectAsync(adapter.SearchAsync(new SearchFilesQuery
        {
            RootPaths = [repoRoot!],
            Query = "SpotlightAdapter",
            MatchMode = PatternMatchMode.Substring,
            RespectIgnoreFiles = false,
            MaxResults = 50,
        }));
        Assert.Equal("mdfind", subBatches[^1].Progress.EngineUsed);
        Assert.Contains(subBatches.SelectMany(b => b.Hits), h => h.Entry.FullPath == expectedSpotlightPath);

        // Interior-* and ? globs: exact path-set parity with InternalFileWalker.
        foreach (var pattern in new[] { "Search*.cs", "*Jump*.cs", "SpotlightAdapte?.cs" })
        {
            var query = new SearchFilesQuery
            {
                RootPaths = [repoRoot!],
                Query = pattern,
                MatchMode = PatternMatchMode.Glob,
                CaseSensitivity = CaseSensitivityMode.Insensitive,
                IncludeHidden = false,
                RespectIgnoreFiles = false,
                MaxResults = 500,
            };

            var spotBatches = await CollectAsync(adapter.SearchAsync(query));
            Assert.Equal("mdfind", spotBatches[^1].Progress.EngineUsed);
            var spotPaths = spotBatches
                .SelectMany(b => b.Hits)
                .Select(h => h.Entry.FullPath)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();

            var walkBatches = await CollectAsync(walker.SearchAsync(query));
            var walkPaths = walkBatches
                .SelectMany(b => b.Hits)
                .Select(h => h.Entry.FullPath)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(walkPaths, spotPaths);
        }

        // CaseSensitivityMode.Sensitive
        var sensitiveHitBatches = await CollectAsync(adapter.SearchAsync(new SearchFilesQuery
        {
            RootPaths = [repoRoot!],
            Query = "SpotlightAdapter",
            MatchMode = PatternMatchMode.Substring,
            CaseSensitivity = CaseSensitivityMode.Sensitive,
            RespectIgnoreFiles = false,
            MaxResults = 20,
        }));
        Assert.Contains(sensitiveHitBatches.SelectMany(b => b.Hits), h => h.Entry.FullPath == expectedSpotlightPath);

        var sensitiveMissBatches = await CollectAsync(adapter.SearchAsync(new SearchFilesQuery
        {
            RootPaths = [repoRoot!],
            Query = "spotlightadapter",
            MatchMode = PatternMatchMode.Substring,
            CaseSensitivity = CaseSensitivityMode.Sensitive,
            RespectIgnoreFiles = false,
            MaxResults = 20,
        }));
        Assert.Empty(sensitiveMissBatches.SelectMany(b => b.Hits));

        // FoldersOnly matches regular folders.
        var folderBatches = await CollectAsync(adapter.SearchAsync(new SearchFilesQuery
        {
            RootPaths = [repoRoot!],
            Query = "Search",
            MatchMode = PatternMatchMode.Substring,
            FoldersOnly = true,
            RespectIgnoreFiles = false,
            MaxResults = 50,
        }));
        var folderPaths = folderBatches.SelectMany(b => b.Hits).Select(h => h.Entry.FullPath).ToList();
        Assert.Contains(Path.Combine(repoRoot!, "Common", "Search"), folderPaths);
        Assert.Contains(Path.Combine(repoRoot!, "Tests", "Search"), folderPaths);

        // FoldersOnly matches real .app package bundles via public.directory (not symlinked apps
        // such as /Applications/Safari.app, which TryStat skips when FollowSymlinks == false).
        if (Directory.Exists("/Applications"))
        {
            var realAppBundle = Directory.EnumerateDirectories("/Applications", "*.app")
                .Select(p => new DirectoryInfo(p))
                .FirstOrDefault(di => di.LinkTarget is null);
            if (realAppBundle is not null)
            {
                var appQueryName = Path.GetFileNameWithoutExtension(realAppBundle.Name);
                var appBatches = await CollectAsync(adapter.SearchAsync(new SearchFilesQuery
                {
                    RootPaths = ["/Applications"],
                    Query = appQueryName,
                    MatchMode = PatternMatchMode.Substring,
                    FoldersOnly = true,
                    RespectIgnoreFiles = false,
                    MaxResults = 50,
                }));
                Assert.Contains(appBatches.SelectMany(b => b.Hits), h => h.Entry.FullPath == realAppBundle.FullName);
            }
        }
    }

    [Fact]
    public async Task SearchRouter_LiveMac_EnforcesGitIgnoreGuardAndBlindSpotFallbacks()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var adapter = new SpotlightAdapter();
        if (!await EnsureSpotlightReadyOrSkipAsync(adapter))
        {
            return;
        }

        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        if (!await IsRepoIndexedBySpotlightAsync(adapter, repoRoot!))
        {
            return;
        }

        var router = new SearchRouter(
            new InternalFileWalker(),
            new InternalContentSearcher(),
            new SearchCapabilityProbe(adapter, hostOs: "macos"));

        // RespectIgnoreFiles = true => internal walker with gitignore_requires_internal_walker
        var ignoreBatches = await CollectAsync(router.SearchFiles(new SearchFilesQuery
        {
            RootPaths = [repoRoot!],
            Query = "SpotlightAdapter",
            MatchMode = PatternMatchMode.Substring,
            BackendMode = SearchBackendMode.Auto,
            RespectIgnoreFiles = true,
            MaxResults = 20,
        }));
        Assert.Equal("internal", ignoreBatches[^1].Progress.EngineUsed);
        Assert.Equal("gitignore_requires_internal_walker", ignoreBatches[^1].Progress.FallbackReason);

        // RespectIgnoreFiles = false => Spotlight (mdfind)
        var indexedBatches = await CollectAsync(router.SearchFiles(new SearchFilesQuery
        {
            RootPaths = [repoRoot!],
            Query = "SpotlightAdapter",
            MatchMode = PatternMatchMode.Substring,
            BackendMode = SearchBackendMode.Auto,
            RespectIgnoreFiles = false,
            MaxResults = 20,
        }));
        Assert.Equal("mdfind", indexedBatches[^1].Progress.EngineUsed);
        Assert.Equal(string.Empty, indexedBatches[^1].Progress.FallbackReason);

        // Blind spots => SpotlightAdapter.CanHandle rejects with spotlight_blind_spot and
        // SearchRouter falls back to internal walker.
        var tempBlindRoot = Path.Combine(Path.GetTempPath(), $"cc-spot-blind-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBlindRoot);
        File.WriteAllText(Path.Combine(tempBlindRoot, "blind_probe.txt"), "hi");
        try
        {
            var blindSpotQueries = new List<SearchFilesQuery>
            {
                new() { RootPaths = [tempBlindRoot], Query = "blind_probe", RespectIgnoreFiles = false, MaxResults = 5 },
                new() { RootPaths = [Path.Combine(repoRoot!, "Common", "Search", "Adapters")], Query = "SpotlightAdapter", IncludeHidden = true, RespectIgnoreFiles = false, MaxResults = 5 },
            };
            var gitDir = Path.Combine(repoRoot!, ".git");
            if (Directory.Exists(gitDir))
            {
                Assert.False(adapter.CanHandle(new SearchFilesQuery { RootPaths = [gitDir], Query = "HEAD", RespectIgnoreFiles = false }, out var gitReason));
                Assert.Equal("spotlight_blind_spot", gitReason);
            }

            if (Directory.Exists("/opt/homebrew"))
            {
                Assert.False(adapter.CanHandle(new SearchFilesQuery { RootPaths = ["/opt/homebrew"], Query = "nonexistent_cc_probe", RespectIgnoreFiles = false }, out var brewReason));
                Assert.Equal("spotlight_blind_spot", brewReason);
            }

            foreach (var q in blindSpotQueries)
            {
                var batches = await CollectAsync(router.SearchFiles(q));
                Assert.Equal("internal", batches[^1].Progress.EngineUsed);
                Assert.Equal("spotlight_blind_spot", batches[^1].Progress.FallbackReason);
            }
        }
        finally
        {
            try { Directory.Delete(tempBlindRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task JumpToAnywhere_LiveMac_UsesSpotlightWithNoiseFilterAndRespectIgnoreFilesFalse()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var adapter = new SpotlightAdapter();
        if (!await EnsureSpotlightReadyOrSkipAsync(adapter))
        {
            return;
        }

        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        if (!await IsRepoIndexedBySpotlightAsync(adapter, repoRoot!))
        {
            return;
        }

        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-jump-mac-{Guid.NewGuid():N}.db");
        try
        {
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var settings = new SettingsService(() => new SettingsDbContext(dbOpts));
            settings.Load();
            var frecency = new JumpFrecencyStore(settings.DbContextFactory);
            var provider = new LocalFileProvider();
            using var main = new MainViewModel(provider, new NoopDisposable(), new PathBarTestHelpers.RecordingDialogService(), settings, themeCatalog: null);
            main.Left.NavigateToPath(repoRoot!);

            var vm = new JumpToAnywhereViewModel(
                () => provider,
                frecency,
                settings,
                ServerScopeKey.Local,
                () => main.Left,
                () => main.Right);

            await vm.OpenAsync(main.Left);
            Assert.Equal(JumpScopeMode.All, vm.ScopeMode);

            vm.Query = "SpotlightAdapter";
            await vm.RefreshResultsAsync(CancellationToken.None);
            Assert.Contains("mdfind", vm.StatusText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(vm.Items, h => h.Name == "SpotlightAdapter.cs");

            // Search a term that commonly matches inside bin/obj/.git/System; JumpNoiseFilter must exclude them.
            var noiseFilter = new JumpNoiseFilter(settings.Current.JumpHardIgnoreDirs);
            vm.Query = "AssemblyInfo";
            await vm.RefreshResultsAsync(CancellationToken.None);
            Assert.Contains("mdfind", vm.StatusText, StringComparison.OrdinalIgnoreCase);
            Assert.All(vm.Items, h => Assert.False(noiseFilter.IsIgnored(h.FullPath), $"Expected JumpNoiseFilter to exclude '{h.FullPath}'."));
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    [Fact]
    public async Task SpotlightAdapter_LiveMac_SymlinkedSearchRoot_ResolvesCanonicalAndRewritesHits()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var adapter = new SpotlightAdapter();
        if (!await EnsureSpotlightReadyOrSkipAsync(adapter))
        {
            return;
        }

        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        if (!await IsRepoIndexedBySpotlightAsync(adapter, repoRoot!))
        {
            return;
        }

        var targetDir = Path.Combine(repoRoot!, "Common", "Search", "Adapters");
        var symlinkParent = Path.Combine(Path.GetTempPath(), $"cc-spot-sym-{Guid.NewGuid():N}");
        Directory.CreateDirectory(symlinkParent);
        var symlinkRoot = Path.Combine(symlinkParent, "adapters-link");
        Directory.CreateSymbolicLink(symlinkRoot, targetDir);

        try
        {
            var batches = await CollectAsync(adapter.SearchAsync(new SearchFilesQuery
            {
                RootPaths = [symlinkRoot],
                Query = "SpotlightAdapter",
                MatchMode = PatternMatchMode.Substring,
                RespectIgnoreFiles = false,
                MaxResults = 20,
            }));

            var hits = batches.SelectMany(b => b.Hits).ToList();
            Assert.Contains(hits, h => h.Entry.Name == "SpotlightAdapter.cs");
            Assert.All(hits, h => Assert.StartsWith(symlinkRoot, h.Entry.FullPath, StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(symlinkParent, recursive: true); } catch { }
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
