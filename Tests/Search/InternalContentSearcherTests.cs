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
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Search;
using CrabCommander.Common.Search.Internal;
using Google.Protobuf.WellKnownTypes;
using Xunit;

namespace CrabCommander.Tests.Search;

using Directory = System.IO.Directory;

public class InternalContentSearcherTests : IDisposable
{
    private readonly string _root;

    public InternalContentSearcherTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.ContentSearch.{Guid.NewGuid():N}");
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

    private static FileOrDirectory MakeFileEntry(string name = "sample.txt", long size = 0) => new()
    {
        Name = name,
        FullPath = $"/test/{name}",
        LastWriteTime = Timestamp.FromDateTime(DateTime.UnixEpoch),
        File = new PlainFile { SizeBytes = size },
    };

    private static async Task<InternalContentSearcher.StreamSearchResult> SearchBytesAsync(
        byte[] bytes,
        SearchContentQuery query,
        CancellationToken ct = default)
    {
        var searcher = new InternalContentSearcher { IsWindowsHost = false };
        await using var ms = new MemoryStream(bytes, writable: false);
        return await searcher.SearchStreamAsync(ms, MakeFileEntry(size: bytes.LongLength), query, ct);
    }

    [Fact]
    public async Task LiteralSearch_SupportsSmartCaseInsensitiveSensitiveAndWholeWord()
    {
        var bytes = Encoding.UTF8.GetBytes("alpha Needle\nneedle_part\nNEEDLE\nneedle\n");

        // Smart case: lowercase pattern -> case-insensitive
        var smartLower = await SearchBytesAsync(bytes, new SearchContentQuery
        {
            Query = "needle",
            CaseSensitivity = CaseSensitivityMode.Smart,
        });
        Assert.NotNull(smartLower.FileResult);
        Assert.Equal(4, smartLower.FileResult!.TotalMatchesInFile);

        // Smart case: uppercase letter in pattern -> case-sensitive
        var smartUpper = await SearchBytesAsync(bytes, new SearchContentQuery
        {
            Query = "Needle",
            CaseSensitivity = CaseSensitivityMode.Smart,
        });
        Assert.Single(smartUpper.FileResult!.Lines);
        Assert.Equal(1, smartUpper.FileResult.Lines[0].LineNumber);

        // CaseSensitivityMode.Insensitive
        var insensitive = await SearchBytesAsync(bytes, new SearchContentQuery
        {
            Query = "Needle",
            CaseSensitivity = CaseSensitivityMode.Insensitive,
        });
        Assert.Equal(4, insensitive.FileResult!.TotalMatchesInFile);

        // WholeWord skips "needle_part"
        var wholeWord = await SearchBytesAsync(bytes, new SearchContentQuery
        {
            Query = "needle",
            CaseSensitivity = CaseSensitivityMode.Insensitive,
            WholeWord = true,
        });
        Assert.Equal([1, 3, 4], wholeWord.FileResult!.Lines.Select(l => l.LineNumber).ToArray());
    }

    [Fact]
    public async Task RegexSearch_UsesNonBacktrackingReDoSDefense()
    {
        // Classic catastrophic backtracking pattern (a+)+b against 3,000 'a' chars + 'c'
        var evilLine = new string('a', 3000) + "c\nmatch: aab\n";
        var bytes = Encoding.UTF8.GetBytes(evilLine);

        var sw = Stopwatch.StartNew();
        var outcome = await SearchBytesAsync(bytes, new SearchContentQuery
        {
            Query = "(a+)+b",
            IsRegex = true,
            CaseSensitivity = CaseSensitivityMode.Sensitive,
        });
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"NonBacktracking took unexpectedly long: {sw.Elapsed}.");
        Assert.NotNull(outcome.FileResult);
        var line = Assert.Single(outcome.FileResult!.Lines);
        Assert.Equal(2, line.LineNumber);
        Assert.Equal("aab", line.LineText.Substring(line.Submatches[0].CharStart, line.Submatches[0].CharLength));
    }

    [Fact]
    public async Task ChunkBoundarySplit_Across64KiBBuffer_FindsMatchWithExactOffset()
    {
        var sb = new StringBuilder();
        var line1 = new string('x', InternalContentSearcher.ReadChunkSizeBytes - 20) + "\n";
        sb.Append(line1);
        // Line 2 starts 19 bytes before the 64 KiB boundary and places the needle straddling byte 65_536
        var prefix = new string('p', 17);
        var line2 = prefix + "BOUNDARY_NEEDLE" + "\n";
        sb.Append(line2);

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        var expectedLine2Offset = Encoding.UTF8.GetByteCount(line1);

        var outcome = await SearchBytesAsync(bytes, new SearchContentQuery
        {
            Query = "BOUNDARY_NEEDLE",
            CaseSensitivity = CaseSensitivityMode.Sensitive,
        });

        Assert.NotNull(outcome.FileResult);
        var hit = Assert.Single(outcome.FileResult!.Lines);
        Assert.Equal(2, hit.LineNumber);
        Assert.Equal(expectedLine2Offset, hit.AbsoluteByteOffset);
        var sub = Assert.Single(hit.Submatches);
        Assert.Equal(17, sub.CharStart);
        Assert.Equal("BOUNDARY_NEEDLE".Length, sub.CharLength);
    }

    [Fact]
    public async Task Utf8MultiByteCjkAndEmoji_ComputesExactUtf16SubmatchSpans()
    {
        // "🦀" is 4 UTF-8 bytes / 2 UTF-16 chars; "日本語" is 9 UTF-8 bytes / 3 UTF-16 chars.
        const string line1 = "🦀日本語 needle 🚀 needle2\n";
        const string line2 = "alpha 🎯 beta\n";
        var bytes = Encoding.UTF8.GetBytes(line1 + line2);

        var outcome = await SearchBytesAsync(bytes, new SearchContentQuery
        {
            Query = "needle",
            CaseSensitivity = CaseSensitivityMode.Sensitive,
        });

        Assert.NotNull(outcome.FileResult);
        var match = Assert.Single(outcome.FileResult!.Lines);
        Assert.Equal(1, match.LineNumber);
        Assert.Equal(0L, match.AbsoluteByteOffset);
        Assert.Equal(2, match.Submatches.Count);

        foreach (var span in match.Submatches)
        {
            Assert.Equal("needle", match.LineText.Substring(span.CharStart, span.CharLength));
        }

        Assert.Equal(6, match.Submatches[0].CharStart);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Utf16Bom_TracksExactByteOffsetsFromByteTwoEvenAcrossOddReadChunks(bool littleEndian)
    {
        var encoding = littleEndian ? Encoding.Unicode : Encoding.BigEndianUnicode;
        var preamble = encoding.GetPreamble();
        Assert.Equal(2, preamble.Length);

        const string l1 = "first line\r\n";
        const string l2 = "second 🦀 target line\n";
        const string l3 = "third target";

        var body = encoding.GetBytes(l1 + l2 + l3);
        var allBytes = new byte[preamble.Length + body.Length];
        preamble.CopyTo(allBytes, 0);
        body.CopyTo(allBytes, preamble.Length);

        var expectedL2Offset = 2L + encoding.GetByteCount(l1);
        var expectedL3Offset = expectedL2Offset + encoding.GetByteCount(l2);

        // Use a custom stream returning odd 7-byte chunks to exercise UTF-16 odd-byte carry
        var searcher = new InternalContentSearcher { IsWindowsHost = false };
        await using var stream = new OddChunkReadStream(allBytes, chunkSize: 7);
        var outcome = await searcher.SearchStreamAsync(
            stream,
            MakeFileEntry(size: allBytes.LongLength),
            new SearchContentQuery
            {
                Query = "target",
                CaseSensitivity = CaseSensitivityMode.Sensitive,
            });

        Assert.False(outcome.SkippedBinary);
        Assert.NotNull(outcome.FileResult);
        Assert.Equal(2, outcome.FileResult!.Lines.Count);

        Assert.Equal(2, outcome.FileResult.Lines[0].LineNumber);
        Assert.Equal(expectedL2Offset, outcome.FileResult.Lines[0].AbsoluteByteOffset);
        var sub2 = Assert.Single(outcome.FileResult.Lines[0].Submatches);
        Assert.Equal("target", outcome.FileResult.Lines[0].LineText.Substring(sub2.CharStart, sub2.CharLength));

        Assert.Equal(3, outcome.FileResult.Lines[1].LineNumber);
        Assert.Equal(expectedL3Offset, outcome.FileResult.Lines[1].AbsoluteByteOffset);
    }

    [Fact]
    public async Task InvalidUtf8Bytes_UseReplacementFallbackWithoutThrowing()
    {
        // Bytes: valid prefix + invalid UTF-8 bytes (0xFF, 0xFE, truncated 0xC3) + " needle\n"
        var bytes = new byte[] { (byte)'o', (byte)'k', 0xFF, 0xFE, 0xC3, (byte)' ', (byte)'n', (byte)'e', (byte)'e', (byte)'d', (byte)'l', (byte)'e', (byte)'\n' };

        var outcome = await SearchBytesAsync(bytes, new SearchContentQuery
        {
            Query = "needle",
            CaseSensitivity = CaseSensitivityMode.Sensitive,
        });

        Assert.NotNull(outcome.FileResult);
        var line = Assert.Single(outcome.FileResult!.Lines);
        Assert.True(
            line.LineText.Contains('\uFFFD') || line.LineText.Contains('?'),
            $"Expected replacement character in decoded line '{line.LineText}'.");
        var sub = Assert.Single(line.Submatches);
        Assert.Equal("needle", line.LineText.Substring(sub.CharStart, sub.CharLength));
    }

    [Fact]
    public async Task BinarySniff8KiB_SkipsByDefaultAndIncludesWhenRequested()
    {
        // NUL byte inside the first 8 KiB
        var binaryBytes = Encoding.UTF8.GetBytes("header\0payload needle\n").ToArray();

        var skipped = await SearchBytesAsync(binaryBytes, new SearchContentQuery
        {
            Query = "needle",
            IncludeBinary = false,
        });
        Assert.True(skipped.SkippedBinary);
        Assert.Null(skipped.FileResult);

        var included = await SearchBytesAsync(binaryBytes, new SearchContentQuery
        {
            Query = "needle",
            IncludeBinary = true,
        });
        Assert.False(included.SkippedBinary);
        Assert.NotNull(included.FileResult);
        Assert.Equal(6L, included.FileResult!.BinaryOffset);
        Assert.Equal(1, included.FileResult.TotalMatchesInFile);

        // NUL byte AFTER 8 KiB is outside the initial sniff window -> treated as text
        var lateNulBytes = new byte[InternalContentSearcher.BinarySniffWindowBytes + 64];
        Array.Fill(lateNulBytes, (byte)'a');
        lateNulBytes[InternalContentSearcher.BinarySniffWindowBytes - 1] = (byte)'\n';
        lateNulBytes[InternalContentSearcher.BinarySniffWindowBytes + 10] = 0;
        Encoding.ASCII.GetBytes("needle\n").CopyTo(lateNulBytes, InternalContentSearcher.BinarySniffWindowBytes + 12);

        var lateOutcome = await SearchBytesAsync(lateNulBytes, new SearchContentQuery
        {
            Query = "needle",
            IncludeBinary = false,
        });
        Assert.False(lateOutcome.SkippedBinary);
        Assert.NotNull(lateOutcome.FileResult);
    }

    [Fact]
    public async Task FiveMiBMinifiedLine_ScansWithin4KiBStagingWindowWithoutLohSpike()
    {
        const int fiveMiB = 5 * 1024 * 1024;
        var bigBuffer = new byte[fiveMiB];
        Array.Fill(bigBuffer, (byte)'x');
        // Place a match at byte 100 (within 4 KiB staging window) on line 1, and a second oversized line with match past 4 KiB
        Encoding.ASCII.GetBytes("HEAD_MATCH").CopyTo(bigBuffer, 100);
        bigBuffer[fiveMiB / 2] = (byte)'\n';
        Encoding.ASCII.GetBytes("LATE_MATCH_IGNORED").CopyTo(bigBuffer, (fiveMiB / 2) + 8_192);

        var searcher = new InternalContentSearcher { IsWindowsHost = false };
        var entry = MakeFileEntry("bundle.min.js", fiveMiB);

        // Warm up JIT/ArrayPool once before measuring allocations
        await using (var warmup = new MemoryStream("HEAD_MATCH\n"u8.ToArray(), writable: false))
        {
            _ = await searcher.SearchStreamAsync(warmup, entry, new SearchContentQuery { Query = "HEAD_MATCH" });
        }

        await using var ms = new MemoryStream(bigBuffer, writable: false);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var outcome = await searcher.SearchStreamAsync(ms, entry, new SearchContentQuery
        {
            Query = "HEAD_MATCH",
            CaseSensitivity = CaseSensitivityMode.Sensitive,
        });
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        var allocated = allocAfter - allocBefore;

        Assert.True(allocated < 85_000, $"Expected zero LOH allocations (< 85 KB), allocated {allocated} bytes.");
        Assert.Equal(1L, outcome.OversizedLinesSkipped);
        Assert.NotNull(outcome.FileResult);
        var hit = Assert.Single(outcome.FileResult!.Lines);
        Assert.Equal(1, hit.LineNumber);
        Assert.Equal(0L, hit.AbsoluteByteOffset);
        Assert.True(hit.LineTruncated);
        Assert.Equal(InternalContentSearcher.MaxLineDisplayChars, hit.LineText.Length);

        // Match located strictly past the 4 KiB staging window on a 5 MiB line is skipped without LOH allocation
        await using var msNoHead = new MemoryStream(bigBuffer, writable: false);
        var allocBefore2 = GC.GetAllocatedBytesForCurrentThread();
        var skippedLate = await searcher.SearchStreamAsync(msNoHead, entry, new SearchContentQuery
        {
            Query = "LATE_MATCH_IGNORED",
            CaseSensitivity = CaseSensitivityMode.Sensitive,
        });
        var allocAfter2 = GC.GetAllocatedBytesForCurrentThread();

        Assert.True(allocAfter2 - allocBefore2 < 85_000, $"Expected zero LOH allocations on non-matching 5 MiB line, allocated {allocAfter2 - allocBefore2} bytes.");
        Assert.Equal(2L, skippedLate.OversizedLinesSkipped);
        Assert.Null(skippedLate.FileResult);
    }

    [Fact]
    public async Task ContextLines_IncludesBeforeAndAfterContextWithoutDuplicates()
    {
        var text = string.Join('\n',
            "line 1",
            "line 2 before",
            "line 3 HIT",
            "line 4 between",
            "line 5 HIT",
            "line 6 after",
            "line 7");

        var outcome = await SearchBytesAsync(Encoding.UTF8.GetBytes(text), new SearchContentQuery
        {
            Query = "HIT",
            CaseSensitivity = CaseSensitivityMode.Sensitive,
            ContextLines = 1,
        });

        Assert.NotNull(outcome.FileResult);
        var lines = outcome.FileResult!.Lines;
        Assert.Equal([2, 3, 4, 5, 6], lines.Select(l => l.LineNumber).ToArray());
        Assert.Equal([true, false, true, false, true], lines.Select(l => l.IsContext).ToArray());
        Assert.Equal(2, outcome.FileResult.TotalMatchesInFile);
    }

    [Fact]
    public async Task Caps_MaxMatchesPerFileMaxTotalMatchesMaxFilesAndMaxFileSizeBytes_Enforced()
    {
        var perFileLines = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"row {i} needle"));
        var perFileResult = await SearchBytesAsync(Encoding.UTF8.GetBytes(perFileLines), new SearchContentQuery
        {
            Query = "needle",
            MaxMatchesPerFile = 3,
        });
        Assert.True(perFileResult.FileResult!.PerFileCapReached);
        Assert.Equal(3, perFileResult.FileResult.TotalMatchesInFile);
        Assert.Equal(3, perFileResult.FileResult.Lines.Count);

        // Directory-level caps: MaxFiles, MaxTotalMatches, MaxFileSizeBytes
        for (var i = 0; i < 6; i++)
        {
            File.WriteAllText(Path.Combine(_root, $"file_{i}.txt"), "hit one\nhit two\nhit three\n");
        }
        File.WriteAllText(Path.Combine(_root, "oversize.txt"), new string('z', 500) + "\nhit\n");

        var searcher = new InternalContentSearcher { IsWindowsHost = false };

        var maxFilesBatches = await CollectAllAsync(searcher.SearchAsync(new SearchContentQuery
        {
            RootPaths = [_root],
            Query = "hit",
            MaxFiles = 2,
            MaxFileSizeBytes = 200,
        }));
        var maxFilesStats = maxFilesBatches[^1].Progress;
        Assert.True(maxFilesStats.Truncated);
        Assert.Equal("max_files", maxFilesStats.TruncationReason);
        Assert.True(maxFilesBatches.SelectMany(b => b.Files).Count() <= 2);

        var maxSizeBatches = await CollectAllAsync(searcher.SearchAsync(new SearchContentQuery
        {
            RootPaths = [_root],
            Query = "hit",
            MaxFiles = 100,
            MaxFileSizeBytes = 200,
        }));
        var maxSizeStats = maxSizeBatches[^1].Progress;
        Assert.False(maxSizeStats.Truncated);
        Assert.Equal(1L, maxSizeStats.SkippedLargeFileCount);
        Assert.Equal(6, maxSizeBatches.SelectMany(b => b.Files).Count());

        var maxTotalBatches = await CollectAllAsync(searcher.SearchAsync(new SearchContentQuery
        {
            RootPaths = [_root],
            Query = "hit",
            MaxTotalMatches = 4,
            MaxFileSizeBytes = 200,
        }));
        var maxTotalStats = maxTotalBatches[^1].Progress;
        Assert.True(maxTotalStats.Truncated);
        Assert.Equal("max_total_matches", maxTotalStats.TruncationReason);
        var emittedMatches = maxTotalBatches.SelectMany(b => b.Files).Sum(f => f.TotalMatchesInFile);
        Assert.Equal(4, emittedMatches);
        Assert.Equal(4L, maxTotalStats.MatchesFound);
    }

    [Fact]
    public async Task Cancellation_PreCancelledAndInFlight_ThrowsOperationCanceledException()
    {
        var searcher = new InternalContentSearcher { IsWindowsHost = false };
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in searcher.SearchAsync(new SearchContentQuery { RootPaths = [_root], Query = "x" }, preCancelled.Token))
            {
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            searcher.SearchStreamAsync(new MemoryStream("abc"u8.ToArray()), MakeFileEntry(), new SearchContentQuery { Query = "a" }, preCancelled.Token));

        // In-flight cancellation across many files
        for (var i = 0; i < 80; i++)
        {
            File.WriteAllText(Path.Combine(_root, $"item_{i:D3}.txt"), "needle\n");
        }

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in searcher.SearchAsync(new SearchContentQuery { RootPaths = [_root], Query = "needle" }, cts.Token))
            {
                cts.Cancel();
            }
        });
    }

    [Fact]
    public async Task ComposedContentAndMetadataFilters_OnlySearchMatchingFiles()
    {
        var srcDir = Path.Combine(_root, "src");
        var binDir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(binDir);

        File.WriteAllText(Path.Combine(srcDir, "match.cs"), "// TODO: implement\n");
        File.WriteAllText(Path.Combine(srcDir, "small.cs"), "// TODO: s\n");
        File.WriteAllText(Path.Combine(srcDir, "other.txt"), "// TODO: wrong ext\n");
        File.WriteAllText(Path.Combine(srcDir, "ignored.g.cs"), "// TODO: excluded name\n");
        File.WriteAllText(Path.Combine(binDir, "compiled.cs"), "// TODO: excluded path\n");

        var parsed = SearchQueryParser.Parse("ext:cs path:src -path:bin -name:*.g.cs size:>15 content:TODO");
        Assert.True(parsed.IsValid);
        var query = parsed.ToSearchContentQuery([_root]);

        var searcher = new InternalContentSearcher { IsWindowsHost = false };
        var batches = await CollectAllAsync(searcher.SearchAsync(query));
        var files = batches.SelectMany(b => b.Files).ToList();

        var single = Assert.Single(files);
        Assert.Equal("match.cs", single.File.Name);
        Assert.Equal(1, single.TotalMatchesInFile);
    }

    [Fact]
    public async Task EarlyDisposeAndChannelDrain_WithOver300Files_DoesNotDeadlock()
    {
        for (var i = 0; i < 320; i++)
        {
            File.WriteAllText(Path.Combine(_root, $"bulk_{i:D3}.txt"), $"line {i} needle\n");
        }

        var searcher = new InternalContentSearcher { IsWindowsHost = false };

        // 1. Early break / DisposeAsync without cancelling CancellationToken
        await Task.Run(async () =>
        {
            await using var enumerator = searcher.SearchAsync(new SearchContentQuery
            {
                RootPaths = [_root],
                Query = "needle",
            }).GetAsyncEnumerator();

            Assert.True(await enumerator.MoveNextAsync());
        }).WaitAsync(TimeSpan.FromSeconds(10));

        // 2. Simultaneous MaxFiles + MaxTotalMatches saturation over > 300 files
        var cappedBatches = await Task.Run(() => CollectAllAsync(searcher.SearchAsync(new SearchContentQuery
        {
            RootPaths = [_root],
            Query = "needle",
            MaxFiles = 2,
            MaxTotalMatches = 4,
        }))).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(cappedBatches[^1].IsFinal);
        Assert.True(cappedBatches[^1].Progress.Truncated);
    }

    [Fact]
    public async Task MaxTotalMatches_ConcurrentWorkers_MatchesFoundEqualsStreamedTotal()
    {
        for (var i = 0; i < 40; i++)
        {
            File.WriteAllText(Path.Combine(_root, $"conc_{i:D2}.txt"), "hit 1\nhit 2\nhit 3\nhit 4\nhit 5\n");
        }

        var searcher = new InternalContentSearcher { IsWindowsHost = false };
        var batches = await CollectAllAsync(searcher.SearchAsync(new SearchContentQuery
        {
            RootPaths = [_root],
            Query = "hit",
            MaxTotalMatches = 4,
        }));

        var streamedSum = batches.SelectMany(b => b.Files).Sum(f => f.TotalMatchesInFile);
        var finalStats = batches[^1].Progress;
        Assert.True(finalStats.Truncated);
        Assert.Equal("max_total_matches", finalStats.TruncationReason);
        Assert.Equal(streamedSum, finalStats.MatchesFound);
    }

    [Fact]
    public async Task MaxMatchesPerFile_WithContextLines_EmitsTrailingAfterContext()
    {
        var text = string.Join('\n',
            "before 1",
            "match 1",
            "between",
            "match 2",
            "after 2",
            "match 3 ignored",
            "tail");

        var outcome = await SearchBytesAsync(Encoding.UTF8.GetBytes(text), new SearchContentQuery
        {
            Query = "match",
            MaxMatchesPerFile = 2,
            ContextLines = 1,
        });

        Assert.NotNull(outcome.FileResult);
        Assert.True(outcome.FileResult!.PerFileCapReached);
        Assert.Equal(2, outcome.FileResult.TotalMatchesInFile);
        Assert.Equal([1, 2, 3, 4, 5], outcome.FileResult.Lines.Select(l => l.LineNumber).ToArray());
        Assert.Equal([true, false, true, false, true], outcome.FileResult.Lines.Select(l => l.IsContext).ToArray());
    }

    [Fact]
    public async Task LinuxNamedPipeFifo_IsSkippedPromptlyWithoutBlocking()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var regularPath = Path.Combine(_root, "regular.txt");
        File.WriteAllText(regularPath, "needle inside regular file\n");

        var fifoPath = Path.Combine(_root, "unbuffered.fifo");
        using var mkfifo = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "mkfifo",
            ArgumentList = { fifoPath },
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        await mkfifo.WaitForExitAsync();
        Assert.Equal(0, mkfifo.ExitCode);

        var walker = new InternalFileWalker { IsWindowsHost = false };
        var walked = await CollectAllAsync(walker.SearchAsync(new SearchFilesQuery { RootPaths = [_root] }))
            .WaitAsync(TimeSpan.FromSeconds(5));
        var walkedNames = walked.SelectMany(b => b.Hits).Select(h => h.Entry.Name).ToList();
        Assert.Equal(["regular.txt"], walkedNames);

        var searcher = new InternalContentSearcher { IsWindowsHost = false };
        var searched = await CollectAllAsync(searcher.SearchAsync(new SearchContentQuery
        {
            RootPaths = [_root],
            Query = "needle",
        })).WaitAsync(TimeSpan.FromSeconds(5));
        var matchedFile = Assert.Single(searched.SelectMany(b => b.Files));
        Assert.Equal("regular.txt", matchedFile.File.Name);
    }

    [Fact]
    public async Task SingleLineWithMultipleOccurrences_SlicesEmittedSubmatchesToPerFileBudget()
    {
        const string line = "needle one needle two needle three needle four needle five";
        var outcome = await SearchBytesAsync(Encoding.UTF8.GetBytes(line), new SearchContentQuery
        {
            Query = "needle",
            MaxMatchesPerFile = 2,
        });

        Assert.NotNull(outcome.FileResult);
        Assert.True(outcome.FileResult!.PerFileCapReached);
        Assert.Equal(2, outcome.FileResult.TotalMatchesInFile);
        var matchedLine = Assert.Single(outcome.FileResult.Lines);
        Assert.Equal(2, matchedLine.Submatches.Count);
    }

    private static async Task<List<T>> CollectAllAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source)
        {
            list.Add(item);
        }

        return list;
    }

    private sealed class OddChunkReadStream(byte[] data, int chunkSize) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var toRead = Math.Min(Math.Min(count, chunkSize), data.Length - _pos);
            if (toRead <= 0) return 0;
            Array.Copy(data, _pos, buffer, offset, toRead);
            _pos += toRead;
            return toRead;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var toRead = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _pos);
            if (toRead <= 0) return ValueTask.FromResult(0);
            data.AsSpan(_pos, toRead).CopyTo(buffer.Span);
            _pos += toRead;
            return ValueTask.FromResult(toRead);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
