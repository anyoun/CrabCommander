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
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Adapters;
using Everything3.Net;
using Everything3.Net.Protocol;
using Everything3.Net.Transport;

namespace CrabCommander.Tests.Search;

internal sealed class WindowsLiveEverythingFactAttribute : FactAttribute
{
    public WindowsLiveEverythingFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Live Everything 1.5 IPC tests require Windows.";
            return;
        }

        if (string.Equals(Environment.GetEnvironmentVariable("EVERYTHING3_LIVE_TEST"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var hasPipe = false;
        foreach (var instance in new string?[] { null, "1.5a" })
        {
            foreach (var pipeName in NamedPipeEverything3Transport.GetCandidatePipeNames(instance))
            {
                if (File.Exists($@"\\.\pipe\{pipeName}"))
                {
                    hasPipe = true;
                    break;
                }
            }

            if (hasPipe)
            {
                break;
            }
        }

        if (!hasPipe)
        {
            Skip = "No running Everything 1.5 named pipe detected (set EVERYTHING3_LIVE_TEST=1 to force).";
        }
    }
}

public sealed class ExternalAdapterTests
{
    [Fact]
    public void UpdatedbConfParser_ParsesPrunePathsFsAndNames()
    {
        const string conf = """
            # Sample Debian updatedb.conf
            PRUNE_BIND_MOUNTS="yes"
            PRUNEPATHS="/tmp /var/spool /media /mnt /proc /sys"
            PRUNEFS="NFS nfs4 fuse sshfs tmpfs"
            PRUNENAMES=".git .hg .svn"
            """;

        var parsed = UpdatedbConfParser.Parse(conf);
        Assert.Contains("/tmp", parsed.PrunePaths);
        Assert.Contains("/mnt", parsed.PrunePaths);
        Assert.Contains("sshfs", parsed.PruneFilesystems);
        Assert.Contains(".git", parsed.PruneNames);

        Assert.True(parsed.IsPathPruned("/tmp"));
        Assert.True(parsed.IsPathPruned("/tmp/build/out"));
        Assert.True(parsed.IsPathPruned("/mnt/nas/photos"));
        Assert.False(parsed.IsPathPruned("/home/user/projects"));
    }

    [Fact]
    public async Task PlocateAdapter_Probe_AcceptsPlocateAndRejectsGnuFindutilsLocate()
    {
        var gnuRunner = new FakeProcessRunner
        {
            OnCapture = (exe, args) =>
            {
                if (args is ["--version"])
                {
                    return new ExternalProcessResult(0, "locate (GNU findutils) 4.9.0", string.Empty);
                }

                return new ExternalProcessResult(0, string.Empty, string.Empty);
            },
        };

        var gnuAdapter = new PlocateAdapter(gnuRunner, () => string.Empty);
        var gnuStatus = await gnuAdapter.ProbeAsync(new SearchProbeOptions());
        Assert.False(gnuStatus.IsAvailable);
        Assert.Equal("unsupported_tool", gnuStatus.StatusCode);

        var plocateRunner = new FakeProcessRunner
        {
            OnCapture = (exe, args) =>
            {
                if (args is ["--version"])
                {
                    return new ExternalProcessResult(0, "plocate 1.1.22", string.Empty);
                }

                if (args is ["-l", "1", "--", "/"])
                {
                    return new ExternalProcessResult(0, "/etc/hosts", string.Empty);
                }

                return new ExternalProcessResult(1, string.Empty, "unexpected");
            },
        };

        var plocateAdapter = new PlocateAdapter(plocateRunner, () => "PRUNEPATHS=\"/tmp\"");
        var status = await plocateAdapter.ProbeAsync(new SearchProbeOptions());
        Assert.True(status.IsAvailable);
        Assert.Equal("plocate", status.ToolName);
        Assert.Equal("ready", status.StatusCode);
    }

    [Fact]
    public async Task PlocateAdapter_UsesDoubleDashSeparator_AndDisambiguatesExitCode1()
    {
        IReadOnlyList<string>? capturedArgs = null;
        var emptyExit1Runner = new FakeProcessRunner
        {
            OnStream = (exe, args, max) =>
            {
                capturedArgs = args;
                return ([], new NullDelimitedStreamOutcome(1, string.Empty, LimitReached: false, TimedOut: false));
            },
        };

        var adapter = new PlocateAdapter(emptyExit1Runner, () => string.Empty, StatStub, directoryExists: _ => true);
        var query = new SearchFilesQuery { Query = "-dashfile", RootPaths = ["/home/user"], RespectIgnoreFiles = false };
        Assert.True(adapter.CanHandle(query, out _));

        var batches = new List<SearchFilesBatch>();
        await foreach (var b in adapter.SearchAsync(query))
        {
            batches.Add(b);
        }

        Assert.NotNull(capturedArgs);
        var dashDashIdx = capturedArgs!.ToList().IndexOf("--");
        Assert.True(dashDashIdx >= 0 && dashDashIdx < capturedArgs.Count - 1);
        Assert.Equal("-dashfile", capturedArgs[dashDashIdx + 1]);
        Assert.Equal("/home/user/", capturedArgs[dashDashIdx + 2]);
        Assert.Contains("-0", capturedArgs);
        Assert.DoesNotContain("--regex", capturedArgs);
        Assert.Single(batches);
        Assert.True(batches[0].IsFinal);
        Assert.Empty(batches[0].Hits);

        // Now exit 1 WITH non-empty stderr => IndexUnavailableException for Auto fallback.
        var badDbRunner = new FakeProcessRunner
        {
            OnStream = (exe, args, max) =>
                ([], new NullDelimitedStreamOutcome(1, "/var/lib/plocate/plocate.db: No such file", LimitReached: false, TimedOut: false)),
        };
        var failingAdapter = new PlocateAdapter(badDbRunner, () => string.Empty, StatStub, directoryExists: _ => true);
        await Assert.ThrowsAsync<IndexUnavailableException>(async () =>
        {
            await foreach (var _ in failingAdapter.SearchAsync(query))
            {
            }
        });
    }

    [Fact]
    public void PlocateAdapter_CanHandle_RejectsPrunedPathsAndMetadataFilters()
    {
        var adapter = new PlocateAdapter(new FakeProcessRunner(), () => "PRUNEPATHS=\"/tmp /mnt\"");

        Assert.False(adapter.CanHandle(
            new SearchFilesQuery { Query = "foo", RootPaths = ["/home/user"], RespectIgnoreFiles = true },
            out var ignoreReason));
        Assert.Equal("gitignore_requires_internal_walker", ignoreReason);

        Assert.False(adapter.CanHandle(
            new SearchFilesQuery { Query = "foo", RootPaths = ["/tmp/work"], RespectIgnoreFiles = false },
            out var prunedReason));
        Assert.Equal("updatedb_pruned_path", prunedReason);

        Assert.False(adapter.CanHandle(
            new SearchFilesQuery { Query = "foo", RootPaths = ["/home/user"], MinSizeBytes = 1024, RespectIgnoreFiles = false },
            out var metaReason));
        Assert.Equal("metadata_filters_require_walker", metaReason);

        // PRUNEFS & PRUNENAMES checks + unsupported facet rejection.
        var fullConfAdapter = new PlocateAdapter(
            new FakeProcessRunner(),
            () => "PRUNEPATHS=\"/tmp\"\nPRUNEFS=\"sshfs fuse\"\nPRUNENAMES=\".git node_modules\"",
            getFilesystemType: path => path.StartsWith("/remote", StringComparison.Ordinal) ? "sshfs" : "ext4");

        Assert.False(fullConfAdapter.CanHandle(
            new SearchFilesQuery { Query = "foo", RootPaths = ["/remote/proj"], RespectIgnoreFiles = false },
            out var fsReason));
        Assert.Equal("updatedb_pruned_fs", fsReason);

        Assert.False(fullConfAdapter.CanHandle(
            new SearchFilesQuery { Query = "foo", RootPaths = ["/home/user/repo/.git"], RespectIgnoreFiles = false },
            out var nameReason));
        Assert.Equal("updatedb_pruned_name", nameReason);

        Assert.False(fullConfAdapter.CanHandle(
            new SearchFilesQuery { Query = "foo", RootPaths = ["/home/user"], IncludePathPrefixes = ["src/"], RespectIgnoreFiles = false },
            out var prefixReason));
        Assert.Equal("path_prefix_requires_internal_walker", prefixReason);

        Assert.False(fullConfAdapter.CanHandle(
            new SearchFilesQuery { Query = "fbr", RootPaths = ["/home/user"], MatchMode = PatternMatchMode.Fuzzy, RespectIgnoreFiles = false },
            out var fuzzyReason));
        Assert.Equal("fuzzy_requires_internal_walker", fuzzyReason);

        Assert.False(fullConfAdapter.CanHandle(
            new SearchFilesQuery { NameTermGroups = [["a", "b"]], RootPaths = ["/home/user"], RespectIgnoreFiles = false },
            out var orReason));
        Assert.Equal("or_group_requires_internal_walker", orReason);

        Assert.False(fullConfAdapter.CanHandle(
            new SearchFilesQuery { Query = "foo", RootPaths = ["/a", "/b"], RespectIgnoreFiles = false },
            out var multiRootReason));
        Assert.Equal("multi_root_requires_internal_walker", multiRootReason);
    }

    [Fact]
    public async Task PlocateAdapter_TranslatesBasenameGlobs_ChecksMountInfo_AndValidatesMissingRoot()
    {
        const string mountInfo = """
            24 0 8:1 / / rw,relatime - ext4 /dev/sda1 rw
            42 24 0:35 / /mnt/sshfs\040share rw - fuse.sshfs user@host:/ rw
            """;
        Assert.Equal("ext4", PlocateAdapter.ParseMountInfoFilesystemType(mountInfo, "/home/alice/repo"));
        Assert.Equal("fuse.sshfs", PlocateAdapter.ParseMountInfoFilesystemType(mountInfo, "/mnt/sshfs share/docs"));

        IReadOnlyList<string>? capturedArgs = null;
        var runner = new FakeProcessRunner
        {
            OnStream = (_, args, _) =>
            {
                capturedArgs = args;
                return (["/home/alice/repo/App.cs", "/home/alice/repo/sub/App.txt"], new NullDelimitedStreamOutcome(0, string.Empty, false, false));
            },
        };

        var adapter = new PlocateAdapter(runner, () => string.Empty, StatStub, directoryExists: p => p == "/home/alice/repo");
        var hits = new List<CrabCommander.Common.Search.SearchFileHit>();
        await foreach (var b in adapter.SearchAsync(new SearchFilesQuery
        {
            Query = "*.cs",
            RootPaths = ["/home/alice/repo"],
            RespectIgnoreFiles = false,
        }))
        {
            hits.AddRange(b.Hits);
        }

        Assert.NotNull(capturedArgs);
        Assert.Contains("*/*.cs", capturedArgs!);
        Assert.Single(hits);
        Assert.Equal("App.cs", hits[0].Entry.Name);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () =>
        {
            await foreach (var _ in adapter.SearchAsync(new SearchFilesQuery
            {
                Query = "*.cs",
                RootPaths = ["/does/not/exist"],
                RespectIgnoreFiles = false,
            }))
            {
            }
        });
    }

    [Fact]
    public async Task PlocateAdapter_ProbingFailingCustomPath_DoesNotOverwriteDefaultResolvedExecutable()
    {
        var streamedExecutables = new List<string>();
        var runner = new FakeProcessRunner
        {
            OnCapture = (exe, args) =>
            {
                if (exe == "/bad/plocate")
                {
                    return new ExternalProcessResult(-1, string.Empty, string.Empty, StartFailed: true, StartErrorMessage: "not found");
                }

                if (args is ["--version"])
                {
                    return new ExternalProcessResult(0, "plocate 1.1.23", string.Empty);
                }

                return new ExternalProcessResult(0, "/etc/hosts", string.Empty);
            },
            OnStream = (exe, _, _) =>
            {
                streamedExecutables.Add(exe);
                return ([], new NullDelimitedStreamOutcome(1, string.Empty, false, false));
            },
        };

        var adapter = new PlocateAdapter(runner, () => string.Empty, StatStub, directoryExists: _ => true);
        var defaultStatus = await adapter.ProbeAsync(new SearchProbeOptions());
        Assert.True(defaultStatus.IsAvailable);

        var customStatus = await adapter.ProbeAsync(new SearchProbeOptions(CustomPlocatePath: "/bad/plocate"));
        Assert.False(customStatus.IsAvailable);

        await foreach (var _ in adapter.SearchAsync(new SearchFilesQuery
        {
            Query = "hosts",
            RootPaths = ["/etc"],
            RespectIgnoreFiles = false,
        }))
        {
        }

        Assert.Equal(["plocate"], streamedExecutables);
    }

    [Fact]
    public async Task EverythingSdk3Adapter_ProbesDefaultThen15a_AndExecutesDuplexSearch()
    {
        var probedInstances = new List<string?>();
        await using var server = new FakeEverythingServer(query =>
            new Everything3ResultList(
                totalFolderCount: 0,
                totalFileCount: 1,
                viewportOffset: 0,
                viewportCount: query.ViewportCount,
                items:
                [
                    new Everything3ResultItem(
                        isFolder: false,
                        new Dictionary<Everything3PropertyId, object?>
                        {
                            [Everything3PropertyId.Name] = "README.md",
                            [Everything3PropertyId.Path] = @"C:\Repo",
                            [Everything3PropertyId.FullPathAndName] = @"C:\Repo\README.md",
                            [Everything3PropertyId.Size] = 2048L,
                            [Everything3PropertyId.DateModified] = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc),
                        }),
                ]));

        var factory = new FakeEverythingTransportFactory(instance =>
        {
            probedInstances.Add(instance);
            if (instance == "1.5a")
            {
                return server.CreateTransport();
            }

            return new MissingPipeTransport();
        });

        var adapter = new EverythingSdk3Adapter(factory, directoryExists: _ => true);
        var status = await adapter.ProbeAsync(new SearchProbeOptions());

        Assert.Equal([null, "1.5a"], probedInstances);
        Assert.True(status.IsAvailable);
        Assert.Equal("everything3", status.ToolName);
        Assert.Equal("ready", status.StatusCode);

        var query = new SearchFilesQuery
        {
            RootPaths = [@"C:\Repo"],
            Query = "README",
            MaxResults = 50,
            RespectIgnoreFiles = false,
        };
        Assert.True(adapter.CanHandle(query, out _));

        var batches = new List<SearchFilesBatch>();
        await foreach (var b in adapter.SearchAsync(query))
        {
            batches.Add(b);
        }

        Assert.Single(batches);
        Assert.Equal("everything3", batches[0].Progress.EngineUsed);
        var hit = Assert.Single(batches[0].Hits);
        Assert.Equal(@"C:\Repo\README.md", hit.Entry.FullPath);
        Assert.Equal(2048L, hit.Entry.File.SizeBytes);
    }

    [Fact]
    public async Task EverythingSdk3Adapter_ReportsLegacy14Diagnostic_AndBypassesUnc()
    {
        var factory = new FakeEverythingTransportFactory(_ => new MissingPipeTransport());
        var adapter = new EverythingSdk3Adapter(factory, isLegacy14Detected: () => true);

        var status = await adapter.ProbeAsync(new SearchProbeOptions());
        Assert.False(status.IsAvailable);
        Assert.Equal("legacy_1_4", status.StatusCode);
        Assert.Contains("Everything 1.4", status.DiagnosticMessage);

        Assert.False(adapter.CanHandle(
            new SearchFilesQuery { Query = "report", RootPaths = [@"\\server\share\docs"], RespectIgnoreFiles = false },
            out var uncReason));
        Assert.Equal("unc_or_unindexed_volume", uncReason);

        Assert.False(adapter.CanHandle(
            new SearchFilesQuery { Query = "report", RootPaths = [@"C:\Repo"], RespectIgnoreFiles = true },
            out var ignoreReason));
        Assert.Equal("gitignore_requires_internal_walker", ignoreReason);

        Assert.False(adapter.CanHandle(
            new SearchFilesQuery { Query = "report", RootPaths = [@"C:\Repo"], MatchMode = PatternMatchMode.Regex, RespectIgnoreFiles = false },
            out var regexReason));
        Assert.Equal("regex_requires_internal_walker", regexReason);

        var state = EverythingSdk3Adapter.BuildSearchState(new SearchFilesQuery
        {
            RootPaths = ["C:/Repo/"],
            Query = "a|b",
            TypeFilter = "dirs",
            RespectIgnoreFiles = false,
        }, 100);
        Assert.StartsWith(@"""C:\Repo\""", state.SearchText);
        Assert.Contains("\"a|b\"", state.SearchText);
        Assert.True(state.FoldersOnly);
        Assert.False(state.Regex);
    }

    [Fact]
    public async Task SpotlightAdapter_EscapesMdQuery_ProbesMdutil_AndBypassesBlindSpots()
    {
        var mdQuery = SpotlightAdapter.BuildMdQuery(@"a*b?""c\d'e", CaseSensitivityMode.Insensitive, foldersOnly: true);
        Assert.StartsWith("kMDItemFSName == \"*", mdQuery);
        Assert.Contains(@"a\*b\?\""c\\d\'e", mdQuery);
        Assert.Contains("public.directory", mdQuery);

        var runner = new FakeProcessRunner
        {
            OnCapture = (exe, args) => exe == "mdutil"
                ? new ExternalProcessResult(0, "/:\n\tIndexing enabled.", string.Empty)
                : new ExternalProcessResult(1, string.Empty, "unexpected"),
            OnStream = (exe, args, max) =>
            {
                Assert.Equal("mdfind", exe);
                Assert.Equal("-0", args[0]);
                Assert.Equal("-onlyin", args[1]);
                Assert.Equal("/Users/alice/docs", args[2]);
                Assert.Equal("kMDItemFSName == \"*notes*\"cd", args[3]);
                return (["/Users/alice/docs/notes.md"], new NullDelimitedStreamOutcome(0, string.Empty, false, false));
            },
        };

        var adapter = new SpotlightAdapter(runner, StatStub, directoryExists: _ => true);
        var status = await adapter.ProbeAsync(new SearchProbeOptions());
        Assert.True(status.IsAvailable);
        Assert.Equal("mdfind", status.ToolName);

        var globQuery = SpotlightAdapter.BuildMdQuery("*.cs", CaseSensitivityMode.Insensitive, foldersOnly: false, PatternMatchMode.Glob);
        Assert.Equal("kMDItemFSName == \"*.cs\"cd", globQuery);

        Assert.False(adapter.CanHandle(new SearchFilesQuery { Query = "x", RootPaths = ["/Users/alice/docs"], RespectIgnoreFiles = true }, out var ignoreReason));
        Assert.Equal("gitignore_requires_internal_walker", ignoreReason);
        Assert.False(adapter.CanHandle(new SearchFilesQuery { Query = "x", RootPaths = ["/tmp"], RespectIgnoreFiles = false }, out var tmpReason));
        Assert.Equal("spotlight_blind_spot", tmpReason);
        Assert.False(adapter.CanHandle(new SearchFilesQuery { Query = "x", RootPaths = ["/Users/alice/.config"], RespectIgnoreFiles = false }, out var dotReason));
        Assert.Equal("spotlight_blind_spot", dotReason);
        Assert.False(adapter.CanHandle(new SearchFilesQuery { Query = "x", RootPaths = ["/Users/alice"], IncludeHidden = true, RespectIgnoreFiles = false }, out var hiddenReason));
        Assert.Equal("spotlight_blind_spot", hiddenReason);
        Assert.False(adapter.CanHandle(new SearchFilesQuery { Query = "x", RootPaths = ["/a", "/b"], RespectIgnoreFiles = false }, out var multiRootReason));
        Assert.Equal("multi_root_requires_internal_walker", multiRootReason);

        var batches = new List<SearchFilesBatch>();
        await foreach (var b in adapter.SearchAsync(new SearchFilesQuery { Query = "notes", RootPaths = ["/Users/alice/docs"], RespectIgnoreFiles = false }))
        {
            batches.Add(b);
        }

        Assert.Single(batches);
        Assert.Equal("mdfind", batches[0].Progress.EngineUsed);
        Assert.Single(batches[0].Hits);

        // Mixed glob + bare-word terms keep exact glob for wildcard term and substring for bare term.
        string? capturedMixedMdQuery = null;
        var mixedRunner = new FakeProcessRunner
        {
            OnStream = (_, args, _) =>
            {
                capturedMixedMdQuery = args[^1];
                return (["/Users/alice/docs/notes.cs"], new NullDelimitedStreamOutcome(0, string.Empty, false, false));
            },
        };
        var mixedAdapter = new SpotlightAdapter(mixedRunner, StatStub, directoryExists: _ => true);
        await foreach (var _ in mixedAdapter.SearchAsync(new SearchFilesQuery
        {
            RootPaths = ["/Users/alice/docs"],
            NameTermGroups = [["*.cs"], ["notes"]],
            MatchMode = PatternMatchMode.Glob,
            RespectIgnoreFiles = false,
        }))
        {
        }

        Assert.Equal("kMDItemFSName == \"*.cs\"cd && kMDItemFSName == \"*notes*\"cd", capturedMixedMdQuery);
    }

    [Fact]
    public async Task SpotlightAdapter_DecomposesInteriorWildcards_RejectsWildcardOnly_AndPostFiltersBasename()
    {
        Assert.Equal(
            "kMDItemFSName == \"Search*\"cd && kMDItemFSName == \"*.cs\"cd",
            SpotlightAdapter.BuildMdQuery("Search*.cs", CaseSensitivityMode.Insensitive, foldersOnly: false, PatternMatchMode.Glob));
        Assert.Equal(
            "kMDItemFSName == \"*Jump*\"cd && kMDItemFSName == \"*.cs\"cd",
            SpotlightAdapter.BuildMdQuery("*Jump*.cs", CaseSensitivityMode.Insensitive, foldersOnly: false, PatternMatchMode.Glob));
        Assert.Equal(
            "kMDItemFSName == \"SpotlightAdapte*\"cd && kMDItemFSName == \"*.cs\"cd",
            SpotlightAdapter.BuildMdQuery("SpotlightAdapte?.cs", CaseSensitivityMode.Insensitive, foldersOnly: false, PatternMatchMode.Glob));

        string? capturedQuery = null;
        var runner = new FakeProcessRunner
        {
            OnStream = (_, args, _) =>
            {
                capturedQuery = args[^1];
                return (
                    [
                        "/Users/alice/repo/SpotlightAdapter.cs",
                        "/Users/alice/repo/SpotlightAdapters.cs",
                        "/Users/alice/repo/SpotlightAdapterFactory.cs",
                    ],
                    new NullDelimitedStreamOutcome(0, string.Empty, false, false));
            },
        };

        var adapter = new SpotlightAdapter(runner, StatStub, directoryExists: _ => true, resolveCanonicalPath: _ => null);

        Assert.False(adapter.CanHandle(new SearchFilesQuery { Query = "*", RootPaths = ["/Users/alice/repo"], MatchMode = PatternMatchMode.Glob, RespectIgnoreFiles = false }, out var starReason));
        Assert.Equal("wildcard_only_requires_walker", starReason);
        Assert.False(adapter.CanHandle(new SearchFilesQuery { Query = "???", RootPaths = ["/Users/alice/repo"], MatchMode = PatternMatchMode.Glob, RespectIgnoreFiles = false }, out var qReason));
        Assert.Equal("wildcard_only_requires_walker", qReason);

        var hits = new List<string>();
        await foreach (var b in adapter.SearchAsync(new SearchFilesQuery
        {
            Query = "SpotlightAdapte?.cs",
            RootPaths = ["/Users/alice/repo"],
            MatchMode = PatternMatchMode.Glob,
            CaseSensitivity = CaseSensitivityMode.Insensitive,
            RespectIgnoreFiles = false,
        }))
        {
            hits.AddRange(b.Hits.Select(h => h.Entry.FullPath));
        }

        Assert.Equal("kMDItemFSName == \"SpotlightAdapte*\"cd && kMDItemFSName == \"*.cs\"cd", capturedQuery);
        Assert.Equal(["/Users/alice/repo/SpotlightAdapter.cs"], hits);
    }

    [Fact]
    public async Task SpotlightAdapter_HandlesCanonicalRoots_ExpandedBlindSpots_AndUnindexedVolumes()
    {
        // Expanded blind spots and ~/Library/Preferences vs ~/Library/CloudStorage
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/opt/homebrew"));
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/bin"));
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/sbin"));
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/var/log"));
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/private/var/folders/x"));
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/etc"));
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/private/etc"));
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/dev"));
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/Users/alice/Library/Preferences"));
        Assert.True(SpotlightAdapter.IsBlindSpotPath("/Users/alice/Library/Preferences/com.apple.finder.plist"));
        Assert.False(SpotlightAdapter.IsBlindSpotPath("/Users/alice/Library/CloudStorage/Dropbox"));
        Assert.False(SpotlightAdapter.IsBlindSpotPath("/Users/alice/Library/Mobile Documents"));

        // Symlink resolving into a blind spot is rejected in CanHandle.
        var blindLinkAdapter = new SpotlightAdapter(
            new FakeProcessRunner(),
            StatStub,
            directoryExists: _ => true,
            resolveCanonicalPath: p => p == "/Users/alice/tmp-link" ? "/private/tmp/real" : null);
        Assert.False(blindLinkAdapter.CanHandle(
            new SearchFilesQuery { Query = "foo", RootPaths = ["/Users/alice/tmp-link"], RespectIgnoreFiles = false },
            out var blindLinkReason));
        Assert.Equal("spotlight_blind_spot", blindLinkReason);

        // Symlink resolving to an indexed directory passes canonical path to -onlyin and rewrites hits back.
        IReadOnlyList<string>? capturedArgs = null;
        var indexedLinkRunner = new FakeProcessRunner
        {
            OnStream = (_, args, _) =>
            {
                capturedArgs = args;
                return (["/Users/alice/real-docs/guide.md"], new NullDelimitedStreamOutcome(0, string.Empty, false, false));
            },
        };
        var indexedLinkAdapter = new SpotlightAdapter(
            indexedLinkRunner,
            StatStub,
            directoryExists: _ => true,
            resolveCanonicalPath: p => p == "/Users/alice/docs-link" ? "/Users/alice/real-docs" : null);
        var linkHits = new List<string>();
        await foreach (var b in indexedLinkAdapter.SearchAsync(new SearchFilesQuery
        {
            Query = "guide",
            RootPaths = ["/Users/alice/docs-link"],
            RespectIgnoreFiles = false,
        }))
        {
            linkHits.AddRange(b.Hits.Select(h => h.Entry.FullPath));
        }

        Assert.NotNull(capturedArgs);
        Assert.Equal("-onlyin", capturedArgs![1]);
        Assert.Equal("/Users/alice/real-docs", capturedArgs[2]);
        Assert.Equal(["/Users/alice/docs-link/guide.md"], linkHits);

        // Unindexed external volume throws IndexUnavailableException("spotlight_volume_unindexed") and falls back via SearchRouter.
        Assert.Equal("/Volumes/MyUsb", SpotlightAdapter.TryGetExternalVolumeRoot("/Volumes/MyUsb/docs"));
        Assert.Null(SpotlightAdapter.TryGetExternalVolumeRoot("/Volumes"));
        Assert.Null(SpotlightAdapter.TryGetExternalVolumeRoot("/Users/alice/docs"));

        var unindexedVolumeRunner = new FakeProcessRunner
        {
            OnCapture = (exe, args) =>
            {
                if (exe == "mdutil" && args is ["-s", "/"])
                {
                    return new ExternalProcessResult(0, "/:\n\tIndexing enabled.", string.Empty);
                }

                if (exe == "mdutil" && args is ["-s", "/Volumes/MyUsb"])
                {
                    return new ExternalProcessResult(0, "/Volumes/MyUsb:\n\tIndexing disabled.", string.Empty);
                }

                return new ExternalProcessResult(1, string.Empty, "unexpected");
            },
        };
        var volumeAdapter = new SpotlightAdapter(unindexedVolumeRunner, StatStub, directoryExists: _ => true, resolveCanonicalPath: _ => null);
        var ex = await Assert.ThrowsAsync<IndexUnavailableException>(async () =>
        {
            await foreach (var _ in volumeAdapter.SearchAsync(new SearchFilesQuery
            {
                Query = "photo",
                RootPaths = ["/Volumes/MyUsb/DCIM"],
                RespectIgnoreFiles = false,
            }))
            {
            }
        });
        Assert.Equal("spotlight_volume_unindexed", ex.ReasonCode);

        var tempDir = Path.Combine(Path.GetTempPath(), $"cc-spot-vol-fallback-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "photo.txt"), "hi");
        try
        {
            var routerVolRunner = new FakeProcessRunner
            {
                OnCapture = (exe, args) =>
                {
                    if (exe == "mdutil" && args is ["-s", "/"])
                    {
                        return new ExternalProcessResult(0, "/:\n\tIndexing enabled.", string.Empty);
                    }

                    if (exe == "mdutil" && args is ["-s", "/Volumes/MyUsb"])
                    {
                        return new ExternalProcessResult(0, "/Volumes/MyUsb:\n\tIndexing disabled.", string.Empty);
                    }

                    return new ExternalProcessResult(1, string.Empty, "unexpected");
                },
            };
            var routerAdapter = new SpotlightAdapter(
                routerVolRunner,
                StatStub,
                directoryExists: _ => true,
                resolveCanonicalPath: p => p == tempDir ? "/Volumes/MyUsb/fake" : null,
                isBlindSpotPath: _ => false);
            var router = new SearchRouter(
                new CrabCommander.Common.Search.Internal.InternalFileWalker(),
                new CrabCommander.Common.Search.Internal.InternalContentSearcher(),
                new SearchCapabilityProbe(routerAdapter, hostOs: "macos"));
            var batches = new List<SearchFilesBatch>();
            await foreach (var b in router.SearchFiles(new SearchFilesQuery
            {
                Query = "photo",
                MatchMode = PatternMatchMode.Substring,
                RootPaths = [tempDir],
                BackendMode = SearchBackendMode.Auto,
                RespectIgnoreFiles = false,
            }))
            {
                batches.Add(b);
            }

            Assert.Equal("internal", batches[^1].Progress.EngineUsed);
            Assert.Equal("spotlight_volume_unindexed", batches[^1].Progress.FallbackReason);
            Assert.Contains(batches.SelectMany(b => b.Hits), h => h.Entry.Name == "photo.txt");
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SpotlightAdapter_TryResolveCanonicalPath_ResolvesMultiHopNestedSymlinksAndFailsClosedOnLoops()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"cc-spot-real-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(root);
        try
        {
            var realTarget = Path.Combine(root, "realTarget");
            var realSub = Path.Combine(realTarget, "sub");
            System.IO.Directory.CreateDirectory(realSub);

            var midLink = Path.Combine(root, "midLink");
            System.IO.Directory.CreateSymbolicLink(midLink, realTarget);

            var outerLink = Path.Combine(root, "outerLink");
            System.IO.Directory.CreateSymbolicLink(outerLink, Path.Combine(midLink, "sub"));

            Assert.True(SymlinkUtility.TryGetRealPath(realSub, out var expectedCanonical));

            var resolved = SpotlightAdapter.TryResolveCanonicalPath(outerLink);
            Assert.Equal(expectedCanonical, resolved);
            Assert.DoesNotContain("midLink", resolved!, StringComparison.Ordinal);

            Assert.True(SymlinkUtility.TryGetRealPathManaged(outerLink, out var managedCanonical));
            Assert.Equal(expectedCanonical, managedCanonical);
            Assert.DoesNotContain("midLink", managedCanonical, StringComparison.Ordinal);

            // Symlink loop must fail closed (return null / false) rather than returning a partial path.
            var loopA = Path.Combine(root, "loopA");
            var loopB = Path.Combine(root, "loopB");
            System.IO.Directory.CreateSymbolicLink(loopA, loopB);
            System.IO.Directory.CreateSymbolicLink(loopB, loopA);

            Assert.Null(SpotlightAdapter.TryResolveCanonicalPath(loopA));
            Assert.False(SymlinkUtility.TryGetRealPathManaged(loopA, out _));

            // Missing paths and broken symlinks must fail closed (matching POSIX realpath(3)).
            var missingPath = Path.Combine(root, "does-not-exist");
            var brokenLink = Path.Combine(root, "brokenLink");
            System.IO.Directory.CreateSymbolicLink(brokenLink, Path.Combine(root, "missing-target"));

            Assert.False(SymlinkUtility.TryGetRealPath(missingPath, out _));
            Assert.False(SymlinkUtility.TryGetRealPathManaged(missingPath, out _));
            Assert.Null(SpotlightAdapter.TryResolveCanonicalPath(missingPath));

            Assert.False(SymlinkUtility.TryGetRealPath(brokenLink, out _));
            Assert.False(SymlinkUtility.TryGetRealPathManaged(brokenLink, out _));
            Assert.Null(SpotlightAdapter.TryResolveCanonicalPath(brokenLink));
        }
        finally
        {
            try { System.IO.Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AdapterPathFilter_EvaluatesExclusionsAndHiddenRelativeToRoots()
    {
        var binRoot = new[] { "/home/alice/bin/mytool" };
        Assert.False(AdapterPathFilter.IsExcludedByGlobs("/home/alice/bin/mytool/src/app.cs", ["bin/"], binRoot));
        Assert.True(AdapterPathFilter.IsExcludedByGlobs("/home/alice/bin/mytool/bin/debug.dll", ["bin/"], binRoot));
        Assert.True(AdapterPathFilter.IsExcludedByGlobs("/home/alice/bin/mytool/src/gen.g.cs", ["src/*.g.cs"], binRoot));
        Assert.False(AdapterPathFilter.IsExcludedByGlobs("/home/alice/bin/mytool/lib/gen.g.cs", ["src/*.g.cs"], binRoot));
        Assert.True(AdapterPathFilter.IsExcludedByGlobs("/usr/lib/foo.so", ["/usr/lib"], binRoot));

        var hiddenRoot = new[] { "/home/alice/.config/app" };
        Assert.False(AdapterPathFilter.IsHiddenPathOrName("/home/alice/.config/app/settings.json", "settings.json", roots: hiddenRoot));
        Assert.True(AdapterPathFilter.IsHiddenPathOrName("/home/alice/.config/app/.secret/key", "key", roots: hiddenRoot));
        Assert.True(AdapterPathFilter.IsHiddenPathOrName("/home/alice/.config/app/.env", ".env", roots: hiddenRoot));
    }

    [Fact]
    public async Task EverythingSdk3Adapter_AppliesRawLimitHeadroom_RejectsEmptyQuery_SmartCase_SanitizeAndCacheEviction()
    {
        Everything3SearchState? capturedState = null;
        var dbLoaded = true;
        await using var server = new FakeEverythingServer(
            state =>
            {
                capturedState = state;
                var items = new List<Everything3ResultItem>
                {
                    new(isFolder: false, new Dictionary<Everything3PropertyId, object?>
                    {
                        [Everything3PropertyId.Name] = "ignored.tmp",
                        [Everything3PropertyId.Path] = @"C:\Repo\node_modules",
                        [Everything3PropertyId.FullPathAndName] = @"C:\Repo\node_modules\ignored.tmp",
                        [Everything3PropertyId.Size] = 10L,
                    }),
                    new(isFolder: false, new Dictionary<Everything3PropertyId, object?>
                    {
                        [Everything3PropertyId.Name] = "Match.cs",
                        [Everything3PropertyId.Path] = @"C:\Repo\src",
                        [Everything3PropertyId.FullPathAndName] = @"C:\Repo\src\Match.cs",
                        [Everything3PropertyId.Size] = 20L,
                    }),
                    new(isFolder: false, new Dictionary<Everything3PropertyId, object?>
                    {
                        [Everything3PropertyId.Name] = "Match2.cs",
                        [Everything3PropertyId.Path] = @"C:\Repo\src",
                        [Everything3PropertyId.FullPathAndName] = @"C:\Repo\src\Match2.cs",
                        [Everything3PropertyId.Size] = 30L,
                    }),
                };
                return new Everything3ResultList(0, 3, 0, state.ViewportCount, items);
            },
            () => dbLoaded);

        var factory = new FakeEverythingTransportFactory(_ => server.CreateTransport());
        var adapter = new EverythingSdk3Adapter(factory, directoryExists: _ => true);

        Assert.False(adapter.CanHandle(new SearchFilesQuery { RootPaths = [@"C:\Repo"], IncludeGlobs = ["*.cs"], RespectIgnoreFiles = false }, out var emptyReason));
        Assert.Equal("empty_query_requires_internal_walker", emptyReason);

        var ready = await adapter.ProbeAsync(new SearchProbeOptions());
        Assert.True(ready.IsAvailable);

        dbLoaded = false;
        var notReady = await adapter.ProbeAsync(new SearchProbeOptions());
        Assert.False(notReady.IsAvailable);
        Assert.Equal("index_unavailable", notReady.StatusCode);

        var query = new SearchFilesQuery
        {
            RootPaths = [@"C:\Repo"],
            Query = "Match",
            MaxResults = 1,
            ExcludeGlobs = ["node_modules"],
            CaseSensitivity = CaseSensitivityMode.Smart,
            RespectIgnoreFiles = false,
        };
        var results = new List<SearchFilesBatch>();
        await foreach (var batch in adapter.SearchAsync(query))
        {
            results.Add(batch);
        }

        Assert.NotNull(capturedState);
        Assert.Equal(4u, capturedState!.ViewportCount);
        Assert.True(capturedState.MatchCase);
        Assert.Single(results);
        Assert.True(results[0].Progress.Truncated);
        var hit = Assert.Single(results[0].Hits);
        Assert.Equal(@"C:\Repo\src\Match.cs", hit.Entry.FullPath);

        Assert.Equal("\"a!b\"", EverythingSdk3Adapter.SanitizeLiteralTerm("a!b"));
        Assert.Equal("\"a;b\"", EverythingSdk3Adapter.SanitizeLiteralTerm("a;b"));
    }

    [Fact]
    public async Task PlocateAdapter_ChecksBracketRoots_RejectsSubstringWildcardsAndBracketGlobs_AndPostFiltersBasename()
    {
        var config = new UpdatedbConfig(PrunePaths: [], PruneFilesystems: ["fuse"], PruneNames: []);
        Assert.True(config.IsFilesystemPruned("fuse.sshfs"));
        Assert.False(config.IsFilesystemPruned("ext4"));

        var runner = new FakeProcessRunner
        {
            OnStream = (_, _, _) =>
            (
                [
                    "/home/alice/notes/unrelated.txt",
                    "/home/alice/notes/meeting-notes.md",
                ],
                new NullDelimitedStreamOutcome(0, string.Empty, false, false)
            ),
        };
        var adapter = new PlocateAdapter(runner, readUpdatedbConf: () => string.Empty, statEntry: StatStub, directoryExists: _ => true);

        Assert.False(adapter.CanHandle(new SearchFilesQuery { Query = "foo", RootPaths = ["/home/[abc]"], RespectIgnoreFiles = false }, out var bracketRootReason));
        Assert.Equal("glob_root_requires_internal_walker", bracketRootReason);

        Assert.False(adapter.CanHandle(new SearchFilesQuery
        {
            Query = "foo*.txt",
            RootPaths = ["/home/alice"],
            MatchMode = PatternMatchMode.Substring,
            RespectIgnoreFiles = false,
        }, out var subWildReason));
        Assert.Equal("substring_wildcard_requires_internal_walker", subWildReason);

        Assert.False(adapter.CanHandle(new SearchFilesQuery
        {
            Query = "foo[0].txt",
            RootPaths = ["/home/alice"],
            MatchMode = PatternMatchMode.Glob,
            RespectIgnoreFiles = false,
        }, out var bracketGlobReason));
        Assert.Equal("bracket_pattern_requires_internal_walker", bracketGlobReason);

        // Non-glob basename post-filter rejects ancestor-directory-only matches under /home/alice/notes.
        var matched = new List<string>();
        await foreach (var batch in adapter.SearchAsync(new SearchFilesQuery
        {
            Query = "notes",
            RootPaths = ["/home/alice/notes"],
            MatchMode = PatternMatchMode.Substring,
            RespectIgnoreFiles = false,
        }))
        {
            matched.AddRange(batch.Hits.Select(h => h.Entry.FullPath));
        }

        Assert.Equal(["/home/alice/notes/meeting-notes.md"], matched);
    }

    [Fact]
    public async Task PlocateAdapter_MixedGlobAndNonGlobTerms_PostFiltersBasename()
    {
        var runner = new FakeProcessRunner
        {
            OnStream = (_, _, _) =>
            (
                [
                    "/home/alice/notes/other.cs",
                    "/home/alice/notes/my_notes.cs",
                    "/home/alice/notes/my_notes.txt",
                ],
                new NullDelimitedStreamOutcome(0, string.Empty, false, false)
            ),
        };
        var adapter = new PlocateAdapter(runner, readUpdatedbConf: () => string.Empty, statEntry: StatStub, directoryExists: _ => true);

        var matched = new List<string>();
        await foreach (var batch in adapter.SearchAsync(new SearchFilesQuery
        {
            RootPaths = ["/home/alice/notes"],
            MatchMode = PatternMatchMode.Glob,
            NameTermGroups = [["*.cs"], ["notes"]],
            RespectIgnoreFiles = false,
        }))
        {
            matched.AddRange(batch.Hits.Select(h => h.Entry.FullPath));
        }

        Assert.Equal(["/home/alice/notes/my_notes.cs"], matched);
    }

    [Fact]
    public async Task EverythingSdk3Adapter_EvictsStaleCachedDefaultInstanceAndFallsBack()
    {
        await using var alphaServer = new FakeEverythingServer(_ =>
            new Everything3ResultList(
                0,
                1,
                0,
                1,
                [
                    new Everything3ResultItem(
                        isFolder: false,
                        new Dictionary<Everything3PropertyId, object?>
                        {
                            [Everything3PropertyId.Name] = "found.cs",
                            [Everything3PropertyId.Path] = @"C:\Repo",
                            [Everything3PropertyId.FullPathAndName] = @"C:\Repo\found.cs",
                            [Everything3PropertyId.Size] = 42UL,
                        }),
                ]));

        var failDefault = false;
        var attemptedInstances = new List<string>();
        var factory = new FakeEverythingTransportFactory(instance =>
        {
            attemptedInstances.Add(instance ?? "(default)");
            if (instance is null && failDefault)
            {
                return new MissingPipeTransport();
            }

            if (instance is null || instance == "1.5a")
            {
                return alphaServer.CreateTransport();
            }

            return new MissingPipeTransport();
        });

        var adapter = new EverythingSdk3Adapter(factory, directoryExists: _ => true);
        var probe = await adapter.ProbeAsync(new SearchProbeOptions());
        Assert.True(probe.IsAvailable);

        // Simulate default instance dying after probe; SearchAsync must evict it and fall back to "1.5a".
        failDefault = true;
        attemptedInstances.Clear();
        var hits = new List<string>();
        await foreach (var batch in adapter.SearchAsync(new SearchFilesQuery
        {
            Query = "found",
            RootPaths = [@"C:\Repo"],
            RespectIgnoreFiles = false,
        }))
        {
            hits.AddRange(batch.Hits.Select(h => h.Entry.Name));
        }

        Assert.Equal(["found.cs"], hits);
        Assert.Contains("(default)", attemptedInstances);
        Assert.Contains("1.5a", attemptedInstances);
    }

    [Fact]
    public void SpotlightAdapter_NormalizesRelativeRoots_AndAdapterPathFilterRespectsSmartCase()
    {
        var normalizedRel = AdapterPathFilter.NormalizeRootPath("subdir/docs");
        Assert.True(Path.IsPathRooted(normalizedRel));
        Assert.EndsWith(Path.Combine("subdir", "docs"), normalizedRel, StringComparison.Ordinal);

        var adapter = new SpotlightAdapter(new FakeProcessRunner(), statEntry: StatStub, directoryExists: _ => true);
        var cwdIsBlindSpot = SpotlightAdapter.IsBlindSpotPath(AdapterPathFilter.NormalizeRootPath("."));
        var canHandle = adapter.CanHandle(new SearchFilesQuery
        {
            Query = "report",
            RootPaths = ["."],
            RespectIgnoreFiles = false,
        }, out var reason);
        if (cwdIsBlindSpot)
        {
            Assert.False(canHandle);
            Assert.Equal("spotlight_blind_spot", reason);
        }
        else
        {
            Assert.True(canHandle);
            Assert.Null(reason);
        }

        // Pure extension globs stay case-insensitive even in Sensitive mode.
        Assert.True(AdapterPathFilter.MatchesAnyGlob("Program.CS", ["*.cs"], CaseSensitivityMode.Sensitive));
        // Non-extension globs respect Sensitive and Smart case.
        Assert.False(AdapterPathFilter.MatchesAnyGlob("report.txt", ["Report*"], CaseSensitivityMode.Sensitive));
        Assert.False(AdapterPathFilter.MatchesAnyGlob("report.txt", ["Report*"], CaseSensitivityMode.Smart));
        Assert.True(AdapterPathFilter.MatchesAnyGlob("Report.txt", ["Report*"], CaseSensitivityMode.Smart));
        Assert.True(AdapterPathFilter.MatchesAnyGlob("REPORT.txt", ["report*"], CaseSensitivityMode.Smart));
    }

    [Fact]
    public async Task EverythingSdk3Adapter_ProbeAsync_InvalidCustomInstance_ReturnsInvalidInstanceStatus()
    {
        var adapter = new EverythingSdk3Adapter(NamedPipeEverything3TransportFactory.Shared, directoryExists: _ => true);

        var status = await adapter.ProbeAsync(new SearchProbeOptions(CustomEverythingInstance: @"bad\name"));

        Assert.False(status.IsAvailable);
        Assert.Equal("invalid_instance", status.StatusCode);
        Assert.Equal(@"bad\name", status.ResolvedPath);
        Assert.NotEmpty(status.DiagnosticMessage);
    }

    [Fact]
    public async Task EverythingSdk3Adapter_SearchAsync_InvalidCustomInstance_ThrowsIndexUnavailable()
    {
        var adapter = new EverythingSdk3Adapter(NamedPipeEverything3TransportFactory.Shared, directoryExists: _ => true);
        var query = new SearchFilesQuery
        {
            RootPaths = [@"C:\workspace"],
            Query = "App",
            CustomEverythingInstance = @"bad\name",
        };

        var ex = await Assert.ThrowsAsync<IndexUnavailableException>(async () =>
        {
            await foreach (var _ in adapter.SearchAsync(query))
            {
            }
        });

        Assert.Equal("everything_invalid_instance", ex.ReasonCode);
    }

    [Fact]
    public async Task EverythingSdk3Adapter_SearchAsync_ConnectTimeout_ThrowsIndexUnavailable()
    {
        var factory = new FakeEverythingTransportFactory(_ => new DelayingConnectTransport());
        var adapter = new EverythingSdk3Adapter(factory, directoryExists: _ => true);
        var query = new SearchFilesQuery
        {
            RootPaths = [@"C:\workspace"],
            Query = "App",
            TimeoutMs = 50,
        };

        var ex = await Assert.ThrowsAsync<IndexUnavailableException>(async () =>
        {
            await foreach (var _ in adapter.SearchAsync(query))
            {
            }
        });

        Assert.Equal("everything_timeout", ex.ReasonCode);

        using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in adapter.SearchAsync(query with { TimeoutMs = 5000 }, callerCts.Token))
            {
            }
        });
    }

    [Fact]
    public async Task EverythingSdk3Adapter_SearchAsync_NonPipeNotFoundConnectFailure_ThrowsIndexUnavailable()
    {
        var factory = new FakeEverythingTransportFactory(_ =>
            new ThrowingConnectTransport(new Everything3Exception(Everything3ErrorCode.Server, "Access denied.")));
        var adapter = new EverythingSdk3Adapter(factory, directoryExists: _ => true);
        var query = new SearchFilesQuery
        {
            RootPaths = [@"C:\workspace"],
            Query = "App",
        };

        var ex = await Assert.ThrowsAsync<IndexUnavailableException>(async () =>
        {
            await foreach (var _ in adapter.SearchAsync(query))
            {
            }
        });

        Assert.Equal("everything_connect_failed", ex.ReasonCode);
        Assert.Contains("Access denied.", ex.Message);
    }

    [Fact]
    public async Task EverythingSdk3Adapter_PreservesElevationAccessDenied_AndGuardsCustomInstanceLegacy14()
    {
        var deniedFactory = new FakeEverythingTransportFactory(_ =>
            new ThrowingConnectTransport(new Everything3Exception(
                Everything3ErrorCode.IpcPipeNotFound,
                "Access denied connecting to Everything 1.5 named pipe. Check administrator/elevation parity.",
                new UnauthorizedAccessException("elevated"))));
        var deniedAdapter = new EverythingSdk3Adapter(deniedFactory, isLegacy14Detected: () => true, directoryExists: _ => true);

        var deniedStatus = await deniedAdapter.ProbeAsync(new SearchProbeOptions());
        Assert.False(deniedStatus.IsAvailable);
        Assert.Equal("ipc_access_denied", deniedStatus.StatusCode);
        Assert.Contains("elevation", deniedStatus.DiagnosticMessage, StringComparison.OrdinalIgnoreCase);

        var deniedEx = await Assert.ThrowsAsync<IndexUnavailableException>(async () =>
        {
            await foreach (var _ in deniedAdapter.SearchAsync(new SearchFilesQuery
            {
                RootPaths = [@"C:\workspace"],
                Query = "App",
                RespectIgnoreFiles = false,
            }))
            {
            }
        });
        Assert.Equal("everything_ipc_access_denied", deniedEx.ReasonCode);

        var missingFactory = new FakeEverythingTransportFactory(_ => new MissingPipeTransport());
        var legacyAdapter = new EverythingSdk3Adapter(missingFactory, isLegacy14Detected: () => true, directoryExists: _ => true);

        var customStatus = await legacyAdapter.ProbeAsync(new SearchProbeOptions(CustomEverythingInstance: "missing-inst"));
        Assert.False(customStatus.IsAvailable);
        Assert.Equal("ipc_unavailable", customStatus.StatusCode);

        var defaultStatus = await legacyAdapter.ProbeAsync(new SearchProbeOptions());
        Assert.False(defaultStatus.IsAvailable);
        Assert.Equal("legacy_1_4", defaultStatus.StatusCode);
    }

    [WindowsLiveEverythingFact]
    public async Task EverythingSdk3Adapter_LiveHostSmokeTest_WhenAvailable()
    {
        var adapter = new EverythingSdk3Adapter();
        var status = await adapter.ProbeAsync(new SearchProbeOptions());
        Assert.True(
            status.IsAvailable,
            $"Expected live Everything 1.5 to be available, got {status.StatusCode}: {status.DiagnosticMessage}");

        var router = new SearchRouter(
            new CrabCommander.Common.Search.Internal.InternalFileWalker(),
            new CrabCommander.Common.Search.Internal.InternalContentSearcher(),
            new SearchCapabilityProbe(adapter, hostOs: "windows"));

        var sysDir = Environment.SystemDirectory;

        var autoBatches = new List<SearchFilesBatch>();
        await foreach (var batch in router.SearchFiles(new SearchFilesQuery
        {
            RootPaths = [sysDir],
            Query = "notepad.exe",
            BackendMode = SearchBackendMode.Auto,
            RespectIgnoreFiles = false,
            MaxResults = 20,
        }))
        {
            autoBatches.Add(batch);
        }

        Assert.True(autoBatches[^1].IsFinal);
        Assert.Equal("everything3", autoBatches[^1].Progress.EngineUsed);
        Assert.Contains(
            autoBatches.SelectMany(b => b.Hits),
            h => string.Equals(h.Entry.Name, "notepad.exe", StringComparison.OrdinalIgnoreCase));

        var ignoreBatches = new List<SearchFilesBatch>();
        await foreach (var batch in router.SearchFiles(new SearchFilesQuery
        {
            RootPaths = [sysDir],
            Query = "notepad.exe",
            BackendMode = SearchBackendMode.Auto,
            RespectIgnoreFiles = true,
            MaxResults = 20,
        }))
        {
            ignoreBatches.Add(batch);
        }

        Assert.Equal("internal", ignoreBatches[^1].Progress.EngineUsed);
        Assert.Equal("gitignore_requires_internal_walker", ignoreBatches[^1].Progress.FallbackReason);

        var missingInstBatches = new List<SearchFilesBatch>();
        await foreach (var batch in router.SearchFiles(new SearchFilesQuery
        {
            RootPaths = [sysDir],
            Query = "notepad.exe",
            BackendMode = SearchBackendMode.Auto,
            RespectIgnoreFiles = false,
            CustomEverythingInstance = "cc-nonexistent-live-test-instance",
            MaxResults = 20,
        }))
        {
            missingInstBatches.Add(batch);
        }

        Assert.Equal("internal", missingInstBatches[^1].Progress.EngineUsed);
        Assert.Contains(
            missingInstBatches.SelectMany(b => b.Hits),
            h => string.Equals(h.Entry.Name, "notepad.exe", StringComparison.OrdinalIgnoreCase));
    }

    private static FileOrDirectory? StatStub(string path) =>
        new()
        {
            Name = Path.GetFileName(path),
            FullPath = path,
            File = new PlainFile { SizeBytes = 123 },
        };

    private sealed class FakeProcessRunner : IExternalProcessRunner
    {
        public Func<string, IReadOnlyList<string>, ExternalProcessResult>? OnCapture { get; init; }
        public Func<string, IReadOnlyList<string>, int, (IReadOnlyList<string> Items, NullDelimitedStreamOutcome Outcome)>? OnStream { get; init; }

        public Task<ExternalProcessResult> RunCaptureAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(OnCapture?.Invoke(executable, arguments) ?? new ExternalProcessResult(-1, string.Empty, string.Empty, StartFailed: true));

        public async IAsyncEnumerable<NullDelimitedStreamItem> StreamNullDelimitedAsync(
            string executable,
            IReadOnlyList<string> arguments,
            int maxItems,
            TimeSpan timeout,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var (items, outcome) = OnStream?.Invoke(executable, arguments, maxItems)
                ?? (Array.Empty<string>(), new NullDelimitedStreamOutcome(0, string.Empty, false, false));

            foreach (var item in items)
            {
                yield return new NullDelimitedStreamItem(item, null);
            }

            yield return new NullDelimitedStreamItem(null, outcome);
        }
    }

    private sealed class FakeEverythingTransportFactory(Func<string?, IEverything3Transport> factory) : IEverything3TransportFactory
    {
        public IEverything3Transport Create(string? instanceName = null) => factory(instanceName);
    }

    private sealed class MissingPipeTransport : IEverything3Transport
    {
        public Stream Stream => throw new Everything3Exception(Everything3ErrorCode.Disconnected, "Not connected.");
        public bool IsConnected => false;
        public string EndpointDescription => "missing://pipe";
        public ValueTask ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            throw new Everything3Exception(Everything3ErrorCode.IpcPipeNotFound, "Pipe not found.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelayingConnectTransport : IEverything3Transport
    {
        public Stream Stream => throw new Everything3Exception(Everything3ErrorCode.Disconnected, "Not connected.");
        public bool IsConnected => false;
        public string EndpointDescription => "delay://pipe";
        public async ValueTask ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingConnectTransport(Exception error) : IEverything3Transport
    {
        public Stream Stream => throw new Everything3Exception(Everything3ErrorCode.Disconnected, "Not connected.");
        public bool IsConnected => false;
        public string EndpointDescription => "throw://pipe";
        public ValueTask ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            throw error;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeEverythingServer : IAsyncDisposable
    {
        private readonly Func<Everything3SearchState, Everything3ResultList> _onSearch;
        private readonly Func<bool> _isDbLoaded;
        private readonly List<Task> _loops = [];
        private readonly CancellationTokenSource _cts = new();

        public FakeEverythingServer(
            Func<Everything3SearchState, Everything3ResultList> onSearch,
            Func<bool>? isDbLoaded = null)
        {
            _onSearch = onSearch;
            _isDbLoaded = isDbLoaded ?? (() => true);
        }

        public IEverything3Transport CreateTransport()
        {
            var (client, server) = TestDuplexStream.CreatePair();
            var loop = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.Token.IsCancellationRequested)
                    {
                        var (header, payload) = await IpcWireCodec.ReadFrameAsync(server, _cts.Token);
                        var resp = (IpcCommandCode)header.Code switch
                        {
                            IpcCommandCode.GetIpcPipeVersion => IpcWireCodec.EncodeUInt32(1),
                            IpcCommandCode.GetMajorVersion => IpcWireCodec.EncodeUInt32(1),
                            IpcCommandCode.GetMinorVersion => IpcWireCodec.EncodeUInt32(5),
                            IpcCommandCode.GetRevision => IpcWireCodec.EncodeUInt32(0),
                            IpcCommandCode.GetBuildNumber => IpcWireCodec.EncodeUInt32(1383),
                            IpcCommandCode.IsDbLoaded => IpcWireCodec.EncodeBool(_isDbLoaded()),
                            IpcCommandCode.Search => IpcWireCodec.EncodeSearchResponse(_onSearch(IpcWireCodec.DecodeSearchRequest(payload))),
                            _ => throw new InvalidOperationException(),
                        };
                        await IpcWireCodec.WriteFrameAsync(server, (uint)IpcResponseCode.Ok, resp, _cts.Token);
                    }
                }
                catch
                {
                }
            });
            _loops.Add(loop);
            return new TestTransport(client);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            await Task.WhenAll(_loops.Select(t => t.WaitAsync(TimeSpan.FromSeconds(1)).ContinueWith(_ => { })));
            _cts.Dispose();
        }
    }

    private sealed class TestTransport(TestDuplexStream stream) : IEverything3Transport
    {
        public Stream Stream => stream;
        public bool IsConnected { get; private set; } = true;
        public string EndpointDescription => "memory://everything-1.5a";
        public ValueTask ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            stream.Complete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestDuplexStream : Stream
    {
        private readonly QueuePipe _in;
        private readonly QueuePipe _out;
        private TestDuplexStream(QueuePipe input, QueuePipe output) { _in = input; _out = output; }
        public static (TestDuplexStream A, TestDuplexStream B) CreatePair()
        {
            var a = new QueuePipe();
            var b = new QueuePipe();
            return (new TestDuplexStream(b, a), new TestDuplexStream(a, b));
        }
        public void Complete() => _out.Complete();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _in.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => _out.Write(buffer.AsSpan(offset, count));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { _out.Write(buffer.Span); return ValueTask.CompletedTask; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private sealed class QueuePipe
        {
            private readonly ConcurrentQueue<byte> _q = new();
            private readonly SemaphoreSlim _sem = new(0);
            private volatile bool _done;
            public void Write(ReadOnlySpan<byte> data)
            {
                foreach (var b in data) _q.Enqueue(b);
                if (data.Length > 0) _sem.Release(data.Length);
            }
            public void Complete() { _done = true; _sem.Release(); }
            public async ValueTask<int> ReadAsync(Memory<byte> dst, CancellationToken ct)
            {
                while (true)
                {
                    if (_q.TryDequeue(out var first))
                    {
                        var span = dst.Span;
                        span[0] = first;
                        var n = 1;
                        while (n < span.Length && _q.TryDequeue(out var next)) span[n++] = next;
                        return n;
                    }
                    if (_done) return 0;
                    await _sem.WaitAsync(ct);
                }
            }
        }
    }

    [Fact]
    public async Task PlocateAdapter_SearchAsync_DirectCustomToolPath_ValidatesFlavorViaIdentifyFlavor()
    {
        var captureCalls = new List<string>();
        var runner = new FakeProcessRunner
        {
            OnCapture = (exe, args) =>
            {
                captureCalls.Add($"{exe}:{string.Join(' ', args)}");
                return exe switch
                {
                    "/opt/gnu-locate" => new ExternalProcessResult(0, "locate (GNU findutils) 4.9.0", string.Empty),
                    "/opt/custom-plocate" => new ExternalProcessResult(0, "plocate 1.1.23", string.Empty),
                    _ => new ExternalProcessResult(-1, string.Empty, string.Empty, StartFailed: true),
                };
            },
            OnStream = (_, _, _) =>
                (["/home/alice/repo/App.cs"], new NullDelimitedStreamOutcome(0, string.Empty, false, false)),
        };

        var adapter = new PlocateAdapter(runner, () => string.Empty, StatStub, directoryExists: _ => true);

        var gnuEx = await Assert.ThrowsAsync<IndexUnavailableException>(async () =>
        {
            await foreach (var _ in adapter.SearchAsync(new SearchFilesQuery
            {
                Query = "App",
                RootPaths = ["/home/alice/repo"],
                CustomToolPath = "/opt/gnu-locate",
                RespectIgnoreFiles = false,
            }))
            {
            }
        });
        Assert.Equal("unsupported_tool", gnuEx.ReasonCode);

        var hits = new List<string>();
        await foreach (var batch in adapter.SearchAsync(new SearchFilesQuery
        {
            Query = "App",
            RootPaths = ["/home/alice/repo"],
            CustomToolPath = "/opt/custom-plocate",
            RespectIgnoreFiles = false,
        }))
        {
            hits.AddRange(batch.Hits.Select(h => h.Entry.Name));
        }

        Assert.Equal(["App.cs"], hits);
        Assert.Contains("/opt/gnu-locate:--version", captureCalls);
        Assert.Contains("/opt/custom-plocate:--version", captureCalls);
        Assert.Single(captureCalls, c => c == "/opt/custom-plocate:--version");

        // Second call uses cached custom path without re-running --version.
        await foreach (var _ in adapter.SearchAsync(new SearchFilesQuery
        {
            Query = "App",
            RootPaths = ["/home/alice/repo"],
            CustomToolPath = "/opt/custom-plocate",
            RespectIgnoreFiles = false,
        }))
        {
        }

        Assert.Single(captureCalls, c => c == "/opt/custom-plocate:--version");
    }

    [Fact]
    public async Task PlocateAndEverything_SmartCase_EvaluatesGloballyAcrossMixedCaseTerms()
    {
        IReadOnlyList<string>? plocateArgs = null;
        var runner = new FakeProcessRunner
        {
            OnStream = (_, args, _) =>
            {
                plocateArgs = args;
                return (["/home/alice/repo/Foobar.cs", "/home/alice/repo/FooBar.cs", "/home/alice/repo/foobar.cs"], new NullDelimitedStreamOutcome(0, string.Empty, false, false));
            },
        };
        var plocate = new PlocateAdapter(runner, () => string.Empty, StatStub, directoryExists: _ => true);
        var plocateHits = new List<string>();
        await foreach (var batch in plocate.SearchAsync(new SearchFilesQuery
        {
            RootPaths = ["/home/alice/repo"],
            NameTermGroups = [["Foo"], ["bar"]],
            CaseSensitivity = CaseSensitivityMode.Smart,
            RespectIgnoreFiles = false,
        }))
        {
            plocateHits.AddRange(batch.Hits.Select(h => h.Entry.Name));
        }

        Assert.NotNull(plocateArgs);
        Assert.DoesNotContain("-i", plocateArgs!);
        // Global Smart case makes both "Foo" and "bar" case-sensitive: only "Foobar.cs" matches.
        Assert.Equal(["Foobar.cs"], plocateHits);

        var state = EverythingSdk3Adapter.BuildSearchState(new SearchFilesQuery
        {
            RootPaths = [@"C:\Repo"],
            NameTermGroups = [["Foo"], ["bar"]],
            CaseSensitivity = CaseSensitivityMode.Smart,
            RespectIgnoreFiles = false,
        }, limit: 100);
        Assert.True(state.MatchCase);

        var everythingAdapter = new EverythingSdk3Adapter(new FakeEverythingTransportFactory(_ => new MissingPipeTransport()), directoryExists: _ => true);
        Assert.False(everythingAdapter.CanHandle(new SearchFilesQuery
        {
            RootPaths = [@"C:\Repo"],
            Query = "foo*.cs",
            MatchMode = PatternMatchMode.Substring,
            RespectIgnoreFiles = false,
        }, out var wildcardReason));
        Assert.Equal("substring_wildcard_requires_internal_walker", wildcardReason);
        Assert.False(everythingAdapter.CanHandle(new SearchFilesQuery
        {
            RootPaths = [@"C:\Repo"],
            NameTermGroups = [["foo?.cs"]],
            MatchMode = PatternMatchMode.Substring,
            RespectIgnoreFiles = false,
        }, out var qmarkReason));
        Assert.Equal("substring_wildcard_requires_internal_walker", qmarkReason);
    }

    [Fact]
    public async Task AdapterPathFilter_AndNonWindowsAdapters_ParityChecks()
    {
        string[] repoRoot = ["/home/alice/repo"];
        Assert.True(AdapterPathFilter.IsExcludedByGlobs("/home/alice/repo/src/generated/file.cs", ["src/generated"], repoRoot));
        Assert.False(AdapterPathFilter.IsExcludedByGlobs("/home/alice/repo/packages/app/src/generated/file.cs", ["src/generated"], repoRoot));
        // Without a root, slash excludes still match anywhere in the full path.
        Assert.True(AdapterPathFilter.IsExcludedByGlobs("/home/alice/repo/packages/app/src/generated/file.cs", ["src/generated"], roots: null));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal("/home/alice/repo", AdapterPathFilter.NormalizeRootPath("/home/alice/tmp/.././repo"));
            Assert.Equal(@"C:\Repo", AdapterPathFilter.NormalizeRootPath(@"C:\Repo"));

            var plocate = new PlocateAdapter(new FakeProcessRunner(), () => string.Empty, StatStub, directoryExists: _ => true);
            Assert.False(plocate.CanHandle(new SearchFilesQuery { Query = "app", RootPaths = [FileSystemPath.ComputerRootPath], RespectIgnoreFiles = false }, out var pReason));
            Assert.Equal("computer_root_unsupported", pReason);
            Assert.False(plocate.CanHandle(new SearchFilesQuery { Query = "src/*.cs", RootPaths = ["/home/alice/repo"], MatchMode = PatternMatchMode.Glob, RespectIgnoreFiles = false }, out var slashGlobReason));
            Assert.Equal("path_glob_requires_internal_walker", slashGlobReason);

            await Assert.ThrowsAsync<DirectoryNotFoundException>(async () =>
            {
                await foreach (var _ in plocate.SearchAsync(new SearchFilesQuery { Query = "app", RootPaths = [FileSystemPath.ComputerRootPath], RespectIgnoreFiles = false }))
                {
                }
            });

            var spotlight = new SpotlightAdapter(new FakeProcessRunner(), StatStub, directoryExists: _ => true);
            Assert.False(spotlight.CanHandle(new SearchFilesQuery { Query = "app", RootPaths = [FileSystemPath.ComputerRootPath], RespectIgnoreFiles = false }, out var sReason));
            Assert.Equal("computer_root_unsupported", sReason);
            await Assert.ThrowsAsync<DirectoryNotFoundException>(async () =>
            {
                await foreach (var _ in spotlight.SearchAsync(new SearchFilesQuery { Query = "app", RootPaths = [FileSystemPath.ComputerRootPath], RespectIgnoreFiles = false }))
                {
                }
            });
        }
    }

    [Fact]
    public async Task SpotlightAdapter_PositiveVolumeCache_ExpiresAfterBoundedTtl()
    {
        var mdutilCalls = 0;
        var indexingEnabled = true;
        var fakeTicks = 1_000_000L;

        var runner = new FakeProcessRunner
        {
            OnCapture = (exe, args) =>
            {
                if (exe == "mdutil" && args is ["-s", "/Volumes/ExtDrive"])
                {
                    mdutilCalls++;
                    return indexingEnabled
                        ? new ExternalProcessResult(0, "/Volumes/ExtDrive:\n\tIndexing enabled.", string.Empty)
                        : new ExternalProcessResult(0, "/Volumes/ExtDrive:\n\tIndexing disabled.", string.Empty);
                }

                return new ExternalProcessResult(0, string.Empty, string.Empty);
            },
            OnStream = (_, _, _) => ([], new NullDelimitedStreamOutcome(0, string.Empty, false, false)),
        };

        var adapter = new SpotlightAdapter(runner, StatStub, directoryExists: _ => true)
        {
            GetTimestampTicks = () => fakeTicks,
        };

        var query = new SearchFilesQuery
        {
            Query = "report",
            RootPaths = ["/Volumes/ExtDrive/docs"],
            RespectIgnoreFiles = false,
        };

        await foreach (var _ in adapter.SearchAsync(query)) { }
        Assert.Equal(1, mdutilCalls);

        // Before TTL expires (59s), cached positive entry is reused without re-probing mdutil.
        fakeTicks += 59L * System.Diagnostics.Stopwatch.Frequency;
        await foreach (var _ in adapter.SearchAsync(query)) { }
        Assert.Equal(1, mdutilCalls);

        // After 60s TTL expires (total 61s), remounted/disabled volume is re-probed and fails fast.
        indexingEnabled = false;
        fakeTicks += 2L * System.Diagnostics.Stopwatch.Frequency;
        var ex = await Assert.ThrowsAsync<IndexUnavailableException>(async () =>
        {
            await foreach (var _ in adapter.SearchAsync(query)) { }
        });
        Assert.Equal("spotlight_volume_unindexed", ex.ReasonCode);
        Assert.Equal(2, mdutilCalls);
    }
}
