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
using System.Threading.Tasks;
using CrabCommander.Benchmarks;

namespace CrabCommander.Tests.Benchmarks;

using Directory = System.IO.Directory;

public sealed class SearchBenchmarks
{
    [BenchmarkFact]
    public async Task SearchBenchmarkSuite_10k_ProducesAllCoreMetrics()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"cc-search-bench-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var results = await SearchBenchmarkHarness.RunSuiteAsync(tempRoot, fileCount: 10_000, iterations: 2);
            Assert.NotEmpty(results);
            Assert.Contains(results, r => r.Stage == "file.glob.internal");
            Assert.Contains(results, r => r.Stage == "content.literal.simd");
            Assert.Contains(results, r => r.Stage == "content.regex.nonbacktracking");
            Assert.Contains(results, r => r.Stage == "file.cancel_latency");
            Assert.Contains(results, r => r.Stage == "ui.search_vm_ingest_sort");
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
}
