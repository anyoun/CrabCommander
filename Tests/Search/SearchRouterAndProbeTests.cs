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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Adapters;
using CrabCommander.Common.Search.Internal;
using CrabCommander.Common.gRpc;
using Grpc.Core;
using DomainSearchToolStatus = CrabCommander.Common.Search.SearchToolStatus;
using DomainSearchProgressStats = CrabCommander.Common.Search.SearchProgressStats;
using DomainSearchFileHit = CrabCommander.Common.Search.SearchFileHit;

namespace CrabCommander.Tests.Search;

using Directory = System.IO.Directory;

public sealed class SearchRouterAndProbeTests
{
    [Fact]
    public async Task SearchCapabilityProbe_CachesPerOverride_AndRefreshesWhenForced()
    {
        var adapter = new StubAdapter(isAvailable: true);
        var probe = new SearchCapabilityProbe(adapter, hostOs: "linux");

        var first = await probe.ProbeAsync();
        var second = await probe.ProbeAsync();
        Assert.Equal(1, adapter.ProbeCalls);
        Assert.True(first.FullTextSearch.IsAvailable);
        Assert.Equal(".NET 10 SIMD", second.FullTextSearch.Version);

        await probe.ProbeAsync(new SearchProbeOptions(CustomPlocatePath: "/opt/plocate"));
        Assert.Equal(2, adapter.ProbeCalls);

        await probe.ProbeAsync(new SearchProbeOptions(ForceRefresh: true));
        Assert.Equal(3, adapter.ProbeCalls);
    }

    [Fact]
    public async Task SearchRouter_RoutesAutoExternalOnlyInternalOnly_AndFallsBackOnRuntimeError()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-router-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        File.WriteAllText(Path.Combine(tempRoot, "alpha.txt"), "hello");

        try
        {
            var stub = new StubAdapter(isAvailable: true, throwOnSearch: false);
            var router = new SearchRouter(
                new InternalFileWalker(),
                new InternalContentSearcher(),
                new SearchCapabilityProbe(stub, hostOs: "linux"));

            // Auto uses external when available & compatible.
            var autoBatches = await CollectAsync(router.SearchFiles(new SearchFilesQuery
            {
                RootPaths = [tempRoot],
                Query = "alpha",
                BackendMode = SearchBackendMode.Auto,
            }));
            Assert.Equal("stub-index", autoBatches[^1].Progress.EngineUsed);

            // InternalOnly bypasses external adapter.
            var internalBatches = await CollectAsync(router.SearchFiles(new SearchFilesQuery
            {
                RootPaths = [tempRoot],
                Query = "alpha",
                BackendMode = SearchBackendMode.InternalOnly,
            }));
            Assert.Equal("internal", internalBatches[^1].Progress.EngineUsed);

            // Runtime failure in Auto falls back to internal walker with FallbackReason.
            var failingStub = new StubAdapter(isAvailable: true, throwOnSearch: true);
            var fallbackRouter = new SearchRouter(
                new InternalFileWalker(),
                new InternalContentSearcher(),
                new SearchCapabilityProbe(failingStub, hostOs: "linux"));

            var fallbackBatches = await CollectAsync(fallbackRouter.SearchFiles(new SearchFilesQuery
            {
                RootPaths = [tempRoot],
                Query = "alpha",
                BackendMode = SearchBackendMode.Auto,
            }));
            Assert.Equal("internal", fallbackBatches[^1].Progress.EngineUsed);
            Assert.Equal("stub_runtime_error", fallbackBatches[^1].Progress.FallbackReason);

            // ExternalOnly returns empty final batch with warning when unavailable.
            var unavailableStub = new StubAdapter(isAvailable: false);
            var externalOnlyRouter = new SearchRouter(
                new InternalFileWalker(),
                new InternalContentSearcher(),
                new SearchCapabilityProbe(unavailableStub, hostOs: "linux"));

            var externalOnlyBatches = await CollectAsync(externalOnlyRouter.SearchFiles(new SearchFilesQuery
            {
                RootPaths = [tempRoot],
                Query = "alpha",
                BackendMode = SearchBackendMode.ExternalOnly,
            }));
            Assert.Equal("none", externalOnlyBatches[^1].Progress.EngineUsed);
            Assert.NotEmpty(externalOnlyBatches[^1].Progress.Warnings);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task SearchRouter_FallsBackToInternalWalker_WhenRespectIgnoreFilesIsTrue()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-router-ignore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        File.WriteAllText(Path.Combine(tempRoot, "alpha.txt"), "hello");
        try
        {
            var router = new SearchRouter(
                new InternalFileWalker(),
                new InternalContentSearcher(),
                new SearchCapabilityProbe(new StubAdapter(isAvailable: true, forceGitignoreReject: true), hostOs: "linux"));

            var batches = await CollectAsync(router.SearchFiles(new SearchFilesQuery
            {
                RootPaths = [tempRoot],
                Query = "alpha",
                BackendMode = SearchBackendMode.Auto,
                RespectIgnoreFiles = true,
            }));

            Assert.Equal("internal", batches[^1].Progress.EngineUsed);
            Assert.Equal("gitignore_requires_internal_walker", batches[^1].Progress.FallbackReason);
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task FileGrpcServer_GetSearchCapabilities_ForwardsProbeOptions()
    {
        SearchProbeOptions? captured = null;
        var provider = new ProbeCapturingProvider(opts =>
        {
            captured = opts;
            return new SearchCapabilities(
                "linux",
                new DomainSearchToolStatus("plocate", opts.CustomPlocatePath, "1.1.22", true, "ready", "ok"),
                SearchCapabilityProbe.BuiltInFullTextStatus);
        });

        var server = new FileGrpcServer(provider);
        var reply = await server.GetSearchCapabilities(
            new GetSearchCapabilitiesRequest
            {
                ForceRefresh = true,
                CustomPlocatePath = "/opt/bin/plocate",
                CustomEverythingInstance = "1.5a",
            },
            new StubCallContext());

        Assert.NotNull(captured);
        Assert.True(captured!.ForceRefresh);
        Assert.Equal("/opt/bin/plocate", captured.CustomPlocatePath);
        Assert.Equal("1.5a", captured.CustomEverythingInstance);
        Assert.Equal("/opt/bin/plocate", reply.IndexedSearch.ResolvedPath);
        Assert.True(reply.FullTextSearch.IsAvailable);
    }

    [Fact]
    public async Task LiveHostProbe_CompletesCleanlyOnCurrentOs()
    {
        var probe = new SearchCapabilityProbe();
        var caps = await probe.ProbeAsync(new SearchProbeOptions(ForceRefresh: true));
        Assert.NotNull(caps);
        Assert.True(caps.FullTextSearch.IsAvailable);
        Assert.Equal("ready", caps.FullTextSearch.StatusCode);
    }

    [Fact]
    public async Task SearchCapabilityProbe_ExpiresNegativeCacheAfterTtl()
    {
        long nowTicks = 1_000;
        var adapter = new StubAdapter(isAvailable: false);
        var probe = new SearchCapabilityProbe(
            adapter,
            hostOs: "linux",
            negativeCacheTtl: TimeSpan.FromSeconds(5),
            clockTicks: () => nowTicks);

        var first = await probe.ProbeAsync();
        Assert.False(first.IndexedSearch.IsAvailable);
        Assert.Equal(1, adapter.ProbeCalls);

        // Within TTL => cached.
        await probe.ProbeAsync();
        Assert.Equal(1, adapter.ProbeCalls);

        // Past TTL => re-probes automatically.
        nowTicks += System.Diagnostics.Stopwatch.Frequency * 6;
        await probe.ProbeAsync();
        Assert.Equal(2, adapter.ProbeCalls);
    }

    [Fact]
    public async Task SearchRouter_ExternalOnlyCanHandleReject_UsesFallbackReasonWarning_AndEarlyStopPreservesProgress()
    {
        var rejectRouter = new SearchRouter(
            new InternalFileWalker(),
            new InternalContentSearcher(),
            new SearchCapabilityProbe(new StubAdapter(isAvailable: true, forceGitignoreReject: true), hostOs: "linux"));

        var rejectBatches = await CollectAsync(rejectRouter.SearchFiles(new SearchFilesQuery
        {
            RootPaths = ["/tmp"],
            Query = "alpha",
            BackendMode = SearchBackendMode.ExternalOnly,
            RespectIgnoreFiles = true,
        }));
        Assert.Contains("gitignore_requires_internal_walker", rejectBatches[^1].Progress.Warnings[0]);
        Assert.DoesNotContain("Ready", rejectBatches[^1].Progress.Warnings[0]);

        var partialFailRouter = new SearchRouter(
            new InternalFileWalker(),
            new InternalContentSearcher(),
            new SearchCapabilityProbe(new StubAdapter(isAvailable: true, throwAfterFirstBatch: true), hostOs: "linux"));

        var partialBatches = await CollectAsync(partialFailRouter.SearchFiles(new SearchFilesQuery
        {
            RootPaths = ["/tmp"],
            Query = "alpha",
            BackendMode = SearchBackendMode.Auto,
        }));
        Assert.Equal(2, partialBatches.Count);
        Assert.Equal(42, partialBatches[^1].Progress.EntriesScanned);
        Assert.Equal(1, partialBatches[^1].Progress.MatchesFound);
        Assert.Equal("stub_partial_error", partialBatches[^1].Progress.FallbackReason);
    }

    [Fact]
    public async Task PlocateAdapter_LiveHostSmokeTest_WhenAvailable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        if (string.Equals(Environment.GetEnvironmentVariable("CRABCOMMANDER_SKIP_LIVE_INDEXERS"), "1", StringComparison.Ordinal)
            && !string.Equals(Environment.GetEnvironmentVariable("CRABCOMMANDER_LIVE_PLOCATE"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var adapter = new PlocateAdapter();
        var status = await adapter.ProbeAsync(new SearchProbeOptions());
        if (!status.IsAvailable)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CRABCOMMANDER_LIVE_PLOCATE"), "1", StringComparison.Ordinal))
            {
                Assert.Fail($"Expected live plocate to be available, got {status.StatusCode}: {status.DiagnosticMessage}");
            }

            // E.g. inside restricted sandbox where setgid plocate cannot read /var/lib/plocate/plocate.db.
            return;
        }

        var batches = await CollectAsync(adapter.SearchAsync(new SearchFilesQuery
        {
            RootPaths = ["/etc"],
            Query = "hosts",
            RespectIgnoreFiles = false,
            MaxResults = 20,
        }));
        Assert.True(batches[^1].IsFinal);
        Assert.Equal("plocate", batches[^1].Progress.EngineUsed);
        Assert.Contains(batches.SelectMany(b => b.Hits), h => h.Entry.FullPath == "/etc/hosts");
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

    private sealed class StubAdapter(
        bool isAvailable,
        bool throwOnSearch = false,
        bool forceGitignoreReject = false,
        bool throwAfterFirstBatch = false) : IIndexedSearchAdapter
    {
        public int ProbeCalls { get; private set; }
        public string EngineName => "stub-index";

        public Task<DomainSearchToolStatus> ProbeAsync(SearchProbeOptions options, CancellationToken cancellationToken = default)
        {
            ProbeCalls++;
            return Task.FromResult(new DomainSearchToolStatus(
                EngineName,
                "/usr/bin/stub",
                "1.0",
                isAvailable,
                isAvailable ? "ready" : "index_unavailable",
                isAvailable ? "Ready" : "Unavailable"));
        }

        public bool CanHandle(SearchFilesQuery query, out string? fallbackReason)
        {
            if (forceGitignoreReject && query.RespectIgnoreFiles)
            {
                fallbackReason = "gitignore_requires_internal_walker";
                return false;
            }

            fallbackReason = null;
            return true;
        }

        public async IAsyncEnumerable<SearchFilesBatch> SearchAsync(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (throwOnSearch)
            {
                throw new IndexUnavailableException("stub_runtime_error", "Simulated indexer failure.");
            }

            yield return new SearchFilesBatch(
                [new DomainSearchFileHit(new FileOrDirectory { Name = "alpha.txt", FullPath = "/stub/alpha.txt", File = new PlainFile() }, 100, [0, 1])],
                new DomainSearchProgressStats(throwAfterFirstBatch ? 42 : 1, 1, 0, 0, 0, 0, 1, EngineName, string.Empty, false, string.Empty, Array.Empty<string>()),
                IsFinal: !throwAfterFirstBatch);

            if (throwAfterFirstBatch)
            {
                throw new IndexUnavailableException("stub_partial_error", "Simulated mid-stream failure.");
            }
        }
    }

    private sealed class ProbeCapturingProvider(Func<SearchProbeOptions, SearchCapabilities> handler) : IFileProvider
    {
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => Task.FromResult<IEnumerable<FileOrDirectory>>([]);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public string GetDefaultPathSync() => "/";
        public Task<string> GetDefaultPath() => Task.FromResult("/");
        public Task Connect() => Task.CompletedTask;
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SearchCapabilities> GetSearchCapabilities(SearchProbeOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(options));
    }

    private sealed class StubCallContext : ServerCallContext
    {
        protected override string MethodCore => "GetSearchCapabilities";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
        protected override Metadata RequestHeadersCore { get; } = [];
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new("test", new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
