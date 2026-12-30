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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Internal;
using CrabCommander.Common.Security;
using CrabCommander.Common.Server;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.Benchmarks;

public sealed record SearchBenchmarkMeasurement(
    string Stage,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double TimeToFirstResultMs,
    long EntriesOrBytesProcessed,
    double ThroughputPerSecond,
    long AllocatedBytes,
    string Notes = "");

public sealed record SearchCorpusInfo(
    string RootPath,
    int FileCount,
    long TotalTextBytes);

public static class SearchBenchmarkHarness
{
    public const string LiteralNeedle = "CRAB_BENCH_NEEDLE_TOKEN";
    public const string RegexPattern = @"CRAB_BENCH_[A-Z]+_TOKEN";

    public static SearchCorpusInfo GenerateCorpus(string parentDirectory, int fileCount)
    {
        var root = Path.Combine(parentDirectory, $"search-corpus-{fileCount}");
        System.IO.Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, ".gitignore"), "bin/\nobj/\nnode_modules/\n");

        long totalBytes = 0;
        var dirs = new[] { "src", "src/core", "src/ui", "docs", "tests", "bin" };
        foreach (var d in dirs)
        {
            System.IO.Directory.CreateDirectory(Path.Combine(root, d));
        }

        var extensions = new[] { ".cs", ".cs", ".md", ".json", ".txt" };
        var sb = new StringBuilder(1024);

        for (var i = 0; i < fileCount; i++)
        {
            var relDir = dirs[i % dirs.Length];
            var ext = extensions[i % extensions.Length];
            var name = $"Item_{i:D6}{ext}";
            var path = Path.Combine(root, relDir, name);

            sb.Clear();
            for (var line = 0; line < 12; line++)
            {
                if (i % 25 == 0 && line == 6)
                {
                    sb.Append("public const string Marker = \"").Append(LiteralNeedle).Append("\"; // ").Append(i).Append('\n');
                }
                else
                {
                    sb.Append("// Synthetic benchmark content line ").Append(line).Append(" for file ").Append(i).Append('\n');
                }
            }

            var content = sb.ToString();
            File.WriteAllText(path, content);
            if (!relDir.Equals("bin", StringComparison.Ordinal))
            {
                totalBytes += Encoding.UTF8.GetByteCount(content);
            }
        }

        return new SearchCorpusInfo(root, fileCount, totalBytes);
    }

    public static async Task<IReadOnlyList<SearchBenchmarkMeasurement>> RunSuiteAsync(
        string workRoot,
        int fileCount = 10_000,
        int iterations = 3,
        int warmupIterations = 1,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveWarmup = Math.Max(0, warmupIterations);
        log?.Invoke($"Generating synthetic search corpus ({fileCount:N0} files)...");
        var corpus = GenerateCorpus(workRoot, fileCount);
        var results = new List<SearchBenchmarkMeasurement>();
        var walker = new InternalFileWalker();
        var contentSearcher = new InternalContentSearcher();

        results.Add(await MeasureAsync("file.glob.internal", iterations, effectiveWarmup, async () =>
        {
            var query = new SearchFilesQuery
            {
                RootPaths = [corpus.RootPath],
                Query = "*005*.cs",
                MatchMode = PatternMatchMode.Glob,
                RespectIgnoreFiles = true,
                MaxResults = 2000,
            };
            double ttfr = -1;
            long scanned = 0;
            var sw = Stopwatch.StartNew();
            await foreach (var batch in walker.SearchAsync(query, cancellationToken).ConfigureAwait(false))
            {
                if (ttfr < 0 && batch.Hits.Count > 0) ttfr = sw.Elapsed.TotalMilliseconds;
                scanned = batch.Progress.EntriesScanned;
            }

            return (Math.Max(0, ttfr), scanned);
        }).ConfigureAwait(false));

        if (RuntimeCapabilities.ProbeLocal().CanRunServerMtls)
        {
            using var udsServer = ServerHandle.CreateLocalServer();
            using var grpcClient = FileGrpcClient.CreateLocalClient(udsServer.Certificates, udsServer);
            await grpcClient.Connect().ConfigureAwait(false);
            results.Add(await MeasureAsync("file.glob.grpc_uds", iterations, effectiveWarmup, async () =>
            {
                var query = new SearchFilesQuery
                {
                    RootPaths = [corpus.RootPath],
                    Query = "*005*.cs",
                    MatchMode = PatternMatchMode.Glob,
                    RespectIgnoreFiles = true,
                    MaxResults = 2000,
                };
                double ttfr = -1;
                long scanned = 0;
                var sw = Stopwatch.StartNew();
                await foreach (var batch in grpcClient.SearchFiles(query, cancellationToken).ConfigureAwait(false))
                {
                    if (ttfr < 0 && batch.Hits.Count > 0) ttfr = sw.Elapsed.TotalMilliseconds;
                    scanned = batch.Progress.EntriesScanned;
                }

                return (Math.Max(0, ttfr), scanned);
            }, notes: "local UDS mTLS").ConfigureAwait(false));
        }

        results.Add(await MeasureAsync("content.literal.simd", iterations, effectiveWarmup, async () =>
        {
            var query = new SearchContentQuery
            {
                RootPaths = [corpus.RootPath],
                Query = LiteralNeedle,
                IsRegex = false,
                RespectIgnoreFiles = true,
                MaxTotalMatches = 10_000,
                MaxFiles = 2_000,
            };
            double ttfr = -1;
            var sw = Stopwatch.StartNew();
            await foreach (var batch in contentSearcher.SearchAsync(query, cancellationToken).ConfigureAwait(false))
            {
                if (ttfr < 0 && batch.Files.Count > 0) ttfr = sw.Elapsed.TotalMilliseconds;
            }

            return (Math.Max(0, ttfr), corpus.TotalTextBytes);
        }, "MB/s").ConfigureAwait(false));

        results.Add(await MeasureAsync("content.regex.nonbacktracking", iterations, effectiveWarmup, async () =>
        {
            var query = new SearchContentQuery
            {
                RootPaths = [corpus.RootPath],
                Query = RegexPattern,
                IsRegex = true,
                RespectIgnoreFiles = true,
                MaxTotalMatches = 10_000,
                MaxFiles = 2_000,
            };
            double ttfr = -1;
            var sw = Stopwatch.StartNew();
            await foreach (var batch in contentSearcher.SearchAsync(query, cancellationToken).ConfigureAwait(false))
            {
                if (ttfr < 0 && batch.Files.Count > 0) ttfr = sw.Elapsed.TotalMilliseconds;
            }

            return (Math.Max(0, ttfr), corpus.TotalTextBytes);
        }, "MB/s").ConfigureAwait(false));

        // Optional reference ripgrep comparison when rg is installed on the host.
        var rgProbe = await ExternalProcessRunner.Shared.RunCaptureAsync("rg", ["--version"], TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        if (!rgProbe.StartFailed && rgProbe.ExitCode == 0)
        {
            results.Add(await MeasureAsync("content.literal.rg_reference", iterations, effectiveWarmup, async () =>
            {
                var sw = Stopwatch.StartNew();
                await ExternalProcessRunner.Shared.RunCaptureAsync(
                    "rg",
                    ["--no-heading", "--line-number", LiteralNeedle, corpus.RootPath],
                    TimeSpan.FromSeconds(30),
                    cancellationToken).ConfigureAwait(false);
                return (sw.Elapsed.TotalMilliseconds, corpus.TotalTextBytes);
            }, "MB/s", "reference baseline").ConfigureAwait(false));
        }

        // Measure mid-stream cancellation latency.
        results.Add(await MeasureCancellationLatencyAsync(corpus.RootPath, walker).ConfigureAwait(false));

        // Measure UI ViewModel creation & sort for a typical 2,000-hit batch.
        results.Add(MeasureUiBatchIngestion(corpus.RootPath, count: Math.Min(2000, fileCount)));

        return results;
    }

    public static string Describe(IReadOnlyList<SearchBenchmarkMeasurement> measurements)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Stage                           | p50 ms  | p95 ms  | p99 ms  | TTFR ms | Throughput    | Alloc KB  | Notes");
        sb.AppendLine("--------------------------------|---------|---------|---------|---------|---------------|-----------|------");
        foreach (var m in measurements)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{m.Stage,-31} | {m.P50Ms,7:F2} | {m.P95Ms,7:F2} | {m.P99Ms,7:F2} | {m.TimeToFirstResultMs,7:F2} | {m.ThroughputPerSecond,13:F1} | {m.AllocatedBytes / 1024.0,9:F1} | {m.Notes}"));
        }

        return sb.ToString();
    }

    private static async Task<SearchBenchmarkMeasurement> MeasureAsync(
        string stage,
        int iterations,
        int warmupIterations,
        Func<Task<(double TtfrMs, long Processed)>> action,
        string unit = "entries/s",
        string notes = "")
    {
        var effectiveIterations = Math.Max(1, iterations);
        var durations = new List<double>(effectiveIterations);
        var ttfrs = new List<double>(effectiveIterations);
        long lastProcessed = 0;
        long totalAlloc = 0;

        // Warm up JIT/caches before measuring.
        for (var w = 0; w < Math.Max(0, warmupIterations); w++)
        {
            _ = await action().ConfigureAwait(false);
        }

        for (var i = 0; i < effectiveIterations; i++)
        {
            var allocBefore = GC.GetTotalAllocatedBytes(precise: false);
            var sw = Stopwatch.StartNew();
            var (ttfr, processed) = await action().ConfigureAwait(false);
            sw.Stop();
            totalAlloc += Math.Max(0, GC.GetTotalAllocatedBytes(precise: false) - allocBefore);
            durations.Add(sw.Elapsed.TotalMilliseconds);
            ttfrs.Add(ttfr);
            lastProcessed = processed;
        }

        durations.Sort();
        var p50 = Percentile(durations, 0.50);
        var p95 = Percentile(durations, 0.95);
        var p99 = Percentile(durations, 0.99);
        var avgSeconds = Math.Max(0.0001, p50 / 1000.0);
        var throughput = unit == "MB/s"
            ? (lastProcessed / (1024.0 * 1024.0)) / avgSeconds
            : lastProcessed / avgSeconds;

        return new SearchBenchmarkMeasurement(
            stage,
            p50,
            p95,
            p99,
            ttfrs.Average(),
            lastProcessed,
            throughput,
            totalAlloc / effectiveIterations,
            string.IsNullOrEmpty(notes) ? unit : $"{unit}; {notes}");
    }

    private static async Task<SearchBenchmarkMeasurement> MeasureCancellationLatencyAsync(string rootPath, InternalFileWalker walker)
    {
        using var cts = new CancellationTokenSource();
        var query = new SearchFilesQuery
        {
            RootPaths = [rootPath],
            Query = "Item",
            MatchMode = PatternMatchMode.Substring,
            MaxResults = 100_000,
        };

        var cancelWatch = new Stopwatch();
        try
        {
            await foreach (var batch in walker.SearchAsync(query, cts.Token).ConfigureAwait(false))
            {
                if (!cts.IsCancellationRequested && batch.Hits.Count > 0)
                {
                    cancelWatch.Start();
                    cts.Cancel();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancelWatch.Stop();
        }

        var ms = cancelWatch.Elapsed.TotalMilliseconds;
        return new SearchBenchmarkMeasurement(
            "file.cancel_latency",
            ms,
            ms,
            ms,
            ms,
            1,
            0,
            0,
            "ms to stop");
    }

    private static SearchBenchmarkMeasurement MeasureUiBatchIngestion(string rootPath, int count)
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        var list = new List<SearchResultFileViewModel>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = new FileOrDirectory
            {
                Name = $"File_{i:D5}.cs",
                FullPath = Path.Combine(rootPath, "src", $"File_{i:D5}.cs"),
                File = new PlainFile { SizeBytes = 1024 + i },
            };
            list.Add(new SearchResultFileViewModel(entry, "src/", hitCount: 0, isGroupedContentRow: false, isExpanded: false));
        }

        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        sw.Stop();
        var alloc = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        return new SearchBenchmarkMeasurement(
            "ui.search_vm_ingest_sort",
            sw.Elapsed.TotalMilliseconds,
            sw.Elapsed.TotalMilliseconds,
            sw.Elapsed.TotalMilliseconds,
            sw.Elapsed.TotalMilliseconds,
            count,
            count / Math.Max(0.0001, sw.Elapsed.TotalSeconds),
            alloc,
            "items/s");
    }

    private static double Percentile(List<double> sorted, double percentile)
    {
        if (sorted.Count == 0)
        {
            return 0;
        }

        var idx = (int)Math.Clamp(Math.Ceiling(percentile * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }
}
