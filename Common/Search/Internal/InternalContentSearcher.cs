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
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace CrabCommander.Common.Search.Internal;

/// <summary>
/// Streaming full-text content searcher operating directly on <see cref="Stream"/>s with
/// pooled 64 KiB buffers, 8 KiB BOM + NUL binary sniffing, exact byte-counted UTF-8 / UTF-16 LE/BE
/// offsets, SIMD <see cref="SearchValues{T}"/> literal fast paths, <see cref="RegexOptions.NonBacktracking"/>,
/// and a bounded 4 KiB per-line staging window.
/// </summary>
public sealed class InternalContentSearcher
{
    public const int ReadChunkSizeBytes = 65_536;
    public const int BinarySniffWindowBytes = 8_192;
    public const int LineStagingWindowBytes = 4_096;
    public const int MaxLineDisplayChars = 512;

    private const int BatchFileFlushCount = 16;
    private const int BatchFlushIntervalMs = 50;

    private static readonly Encoding Utf8Replacement = Encoding.GetEncoding(
        Encoding.UTF8.CodePage,
        EncoderFallback.ReplacementFallback,
        DecoderFallback.ReplacementFallback);

    private static readonly Encoding Utf16LeReplacement = Encoding.GetEncoding(
        Encoding.Unicode.CodePage,
        EncoderFallback.ReplacementFallback,
        DecoderFallback.ReplacementFallback);

    private static readonly Encoding Utf16BeReplacement = Encoding.GetEncoding(
        Encoding.BigEndianUnicode.CodePage,
        EncoderFallback.ReplacementFallback,
        DecoderFallback.ReplacementFallback);

    private readonly Func<CancellationToken, Task<IReadOnlyList<DriveVolume>>> _driveEnumerator;

    internal bool IsWindowsHost { get; init; } = OperatingSystem.IsWindows();

    internal Func<CancellationToken, Task<IReadOnlyList<DriveVolume>>>? DriveEnumerator { get; init; }

    public InternalContentSearcher(Func<CancellationToken, Task<IReadOnlyList<DriveVolume>>>? driveEnumerator = null)
    {
        _driveEnumerator = driveEnumerator ?? InternalFileWalker.DefaultDriveEnumeratorAsync;
    }

    public readonly record struct StreamSearchResult(
        SearchContentFileResult? FileResult,
        bool SkippedBinary,
        long OversizedLinesSkipped);

    public async IAsyncEnumerable<SearchContentBatch> SearchAsync(
        SearchContentQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(query.Query))
        {
            yield return new SearchContentBatch(
                Array.Empty<SearchContentFileResult>(),
                new SearchProgressStats(),
                IsFinal: true);
            yield break;
        }

        var resolvedRoots = await InternalFileWalker.ResolveRootPathsAsync(
            query.RootPaths,
            IsWindowsHost,
            DriveEnumerator ?? _driveEnumerator,
            cancellationToken).ConfigureAwait(false);

        var stopwatch = Stopwatch.StartNew();
        using var timeoutCts = query.TimeoutMs > 0
            ? new CancellationTokenSource(query.TimeoutMs)
            : null;
        using var abortCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var abortCt = abortCts.Token;
        using var walkStopCts = CancellationTokenSource.CreateLinkedTokenSource(abortCt);
        var walkStopCt = walkStopCts.Token;

        var matcher = CompiledContentMatcher.Create(query);
        if (matcher.InvalidRegexError is not null)
        {
            var errStats = new SearchProgressStats() with
            {
                ElapsedMs = stopwatch.ElapsedMilliseconds,
                Warnings = [matcher.InvalidRegexError],
            };
            yield return new SearchContentBatch(Array.Empty<SearchContentFileResult>(), errStats, IsFinal: true);
            yield break;
        }

        var filter = InternalFileWalker.CompiledSearchFilter.FromContentQuery(query, IsWindowsHost);
        var candidateChannel = Channel.CreateBounded<SearchFileHit>(new BoundedChannelOptions(256)
        {
            SingleWriter = false,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        var resultChannel = Channel.CreateBounded<SearchContentFileResult>(new BoundedChannelOptions(128)
        {
            SingleWriter = false,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        var walkCounters = new InternalFileWalker.WalkCounters();
        var contentCounters = new InternalFileWalker.WalkCounters();

        var walkTask = InternalFileWalker.RunWalkAsync(
            resolvedRoots,
            filter,
            query.Recursive,
            query.MaxDepth,
            query.RespectIgnoreFiles,
            query.FollowSymlinks,
            maxResults: 0,
            IsWindowsHost,
            walkCounters,
            candidateChannel.Writer,
            walkStopCt);

        var filesStarted = 0;
        var totalMatchesFound = 0L;
        var workerDegree = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var contentWorkers = new Task[workerDegree];

        for (var w = 0; w < workerDegree; w++)
        {
            contentWorkers[w] = Task.Run(async () =>
            {
                try
                {
                    while (await candidateChannel.Reader.WaitToReadAsync(walkStopCt).ConfigureAwait(false))
                    {
                        while (candidateChannel.Reader.TryRead(out var candidate))
                        {
                            if (walkStopCt.IsCancellationRequested)
                            {
                                return;
                            }

                            var entry = candidate.Entry;
                            if (entry.FSTypeCase != FileOrDirectory.FSTypeOneofCase.File || entry.File is null)
                            {
                                continue;
                            }

                            if (query.MaxFileSizeBytes > 0 && entry.File.SizeBytes > query.MaxFileSizeBytes)
                            {
                                Interlocked.Increment(ref contentCounters.SkippedLargeFileCountValue);
                                continue;
                            }

                            if (query.MaxFiles > 0)
                            {
                                var started = Interlocked.Increment(ref filesStarted);
                                if (started > query.MaxFiles)
                                {
                                    Interlocked.Decrement(ref filesStarted);
                                    contentCounters.MarkTruncated("max_files");
                                    walkStopCts.Cancel();
                                    return;
                                }
                            }

                            if (query.MaxTotalMatches > 0 && Volatile.Read(ref totalMatchesFound) >= query.MaxTotalMatches)
                            {
                                contentCounters.MarkTruncated("max_total_matches");
                                walkStopCts.Cancel();
                                return;
                            }

                            Interlocked.Increment(ref contentCounters.EntriesScannedValue);

                            StreamSearchResult outcome;
                            try
                            {
                                if (IsSpecialOrNonRegularFile(entry.FullPath, query.FollowSymlinks))
                                {
                                    continue;
                                }

                                await using var stream = new FileStream(
                                    entry.FullPath,
                                    FileMode.Open,
                                    FileAccess.Read,
                                    FileShare.ReadWrite | FileShare.Delete,
                                    bufferSize: ReadChunkSizeBytes,
                                    FileOptions.SequentialScan | FileOptions.Asynchronous);

                                var remainingTotal = query.MaxTotalMatches > 0
                                    ? (int)Math.Max(0, query.MaxTotalMatches - Volatile.Read(ref totalMatchesFound))
                                    : int.MaxValue;
                                if (remainingTotal == 0)
                                {
                                    contentCounters.MarkTruncated("max_total_matches");
                                    walkStopCts.Cancel();
                                    return;
                                }

                                outcome = await SearchStreamCoreAsync(
                                    stream,
                                    entry,
                                    query,
                                    matcher,
                                    remainingTotal,
                                    contentCounters,
                                    abortCt).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                            {
                                Interlocked.Increment(ref contentCounters.InaccessibleCountValue);
                                continue;
                            }

                            if (outcome.OversizedLinesSkipped > 0)
                            {
                                Interlocked.Add(ref contentCounters.OversizedLinesSkippedValue, outcome.OversizedLinesSkipped);
                            }

                            if (outcome.SkippedBinary)
                            {
                                Interlocked.Increment(ref contentCounters.SkippedBinaryCountValue);
                                continue;
                            }

                            if (outcome.FileResult is not null)
                            {
                                var fileResultToEmit = outcome.FileResult;
                                var hitTotalCap = false;

                                if (query.MaxTotalMatches > 0)
                                {
                                    var reserved = 0;
                                    while (true)
                                    {
                                        var current = Volatile.Read(ref totalMatchesFound);
                                        var remaining = (int)Math.Max(0L, query.MaxTotalMatches - current);
                                        if (remaining <= 0)
                                        {
                                            contentCounters.MarkTruncated("max_total_matches");
                                            walkStopCts.Cancel();
                                            return;
                                        }

                                        var claim = Math.Min(fileResultToEmit.TotalMatchesInFile, remaining);
                                        if (Interlocked.CompareExchange(ref totalMatchesFound, current + claim, current) == current)
                                        {
                                            reserved = claim;
                                            hitTotalCap = current + claim >= query.MaxTotalMatches;
                                            break;
                                        }
                                    }

                                    if (reserved < fileResultToEmit.TotalMatchesInFile)
                                    {
                                        fileResultToEmit = TrimFileResultToMatchBudget(fileResultToEmit, reserved, query.ContextLines);
                                    }
                                }
                                else
                                {
                                    Interlocked.Add(ref totalMatchesFound, fileResultToEmit.TotalMatchesInFile);
                                }

                                Interlocked.Add(ref contentCounters.MatchesFoundValue, fileResultToEmit.TotalMatchesInFile);
                                await resultChannel.Writer.WriteAsync(fileResultToEmit, abortCt).ConfigureAwait(false);

                                if (hitTotalCap)
                                {
                                    contentCounters.MarkTruncated("max_total_matches");
                                    walkStopCts.Cancel();
                                    return;
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, CancellationToken.None);
        }

        var coordinatorTask = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(contentWorkers).ConfigureAwait(false);
                await walkTask.ConfigureAwait(false);
                resultChannel.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                resultChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                resultChannel.Writer.TryComplete(ex);
            }
        }, CancellationToken.None);

        var pending = new List<SearchContentFileResult>(BatchFileFlushCount);
        var lastFlushTicks = Environment.TickCount64;
        var reader = resultChannel.Reader;

        try
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (reader.TryRead(out var fileResult))
                {
                    pending.Add(fileResult);
                    var nowTicks = Environment.TickCount64;
                    if (pending.Count >= BatchFileFlushCount || nowTicks - lastFlushTicks >= BatchFlushIntervalMs)
                    {
                        var batch = pending.ToArray();
                        pending.Clear();
                        lastFlushTicks = nowTicks;

                        SyncWalkInaccessible(walkCounters, contentCounters);
                        yield return new SearchContentBatch(
                            batch,
                            contentCounters.Snapshot(stopwatch.ElapsedMilliseconds),
                            IsFinal: false);
                    }
                }
            }

            await coordinatorTask.ConfigureAwait(false);
        }
        finally
        {
            if (!coordinatorTask.IsCompleted)
            {
                abortCts.Cancel();
                try
                {
                    await coordinatorTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (timeoutCts is { IsCancellationRequested: true } && !contentCounters.Truncated)
        {
            contentCounters.MarkTruncated("timeout");
        }

        SyncWalkInaccessible(walkCounters, contentCounters);
        var finalFiles = pending.Count > 0 ? pending.ToArray() : Array.Empty<SearchContentFileResult>();
        yield return new SearchContentBatch(
            finalFiles,
            contentCounters.Snapshot(stopwatch.ElapsedMilliseconds),
            IsFinal: true);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void SyncWalkInaccessible(
        InternalFileWalker.WalkCounters walkCounters,
        InternalFileWalker.WalkCounters contentCounters)
    {
        var walkInacc = Interlocked.Exchange(ref walkCounters.InaccessibleCountValue, 0);
        if (walkInacc > 0)
        {
            Interlocked.Add(ref contentCounters.InaccessibleCountValue, walkInacc);
        }
    }

    public Task<StreamSearchResult> SearchStreamAsync(
        Stream stream,
        FileOrDirectory fileEntry,
        SearchContentQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(fileEntry);
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(query.Query))
        {
            return Task.FromResult(new StreamSearchResult(null, SkippedBinary: false, 0));
        }

        var matcher = CompiledContentMatcher.Create(query);
        if (matcher.InvalidRegexError is not null)
        {
            return Task.FromResult(new StreamSearchResult(null, SkippedBinary: false, 0));
        }

        var maxRemaining = query.MaxTotalMatches > 0 ? query.MaxTotalMatches : int.MaxValue;
        return SearchStreamCoreAsync(stream, fileEntry, query, matcher, maxRemaining, counters: null, cancellationToken);
    }

    private static async Task<StreamSearchResult> SearchStreamCoreAsync(
        Stream stream,
        FileOrDirectory fileEntry,
        SearchContentQuery query,
        CompiledContentMatcher matcher,
        int maxMatchesRemainingForRun,
        InternalFileWalker.WalkCounters? counters,
        CancellationToken ct)
    {
        var readBuf = ArrayPool<byte>.Shared.Rent(ReadChunkSizeBytes);
        var lineCarry = ArrayPool<byte>.Shared.Rent(LineStagingWindowBytes);
        var charScratch = ArrayPool<char>.Shared.Rent(LineStagingWindowBytes);

        try
        {
            // Fill at least up to BinarySniffWindowBytes on the initial read (unless EOF comes sooner)
            var initialBytesRead = 0;
            while (initialBytesRead < BinarySniffWindowBytes)
            {
                ct.ThrowIfCancellationRequested();
                var n = await stream.ReadAsync(
                    readBuf.AsMemory(initialBytesRead, ReadChunkSizeBytes - initialBytesRead),
                    ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                initialBytesRead += n;
            }

            if (initialBytesRead == 0)
            {
                return new StreamSearchResult(null, SkippedBinary: false, 0);
            }

            var encodingKind = DetectBom(readBuf.AsSpan(0, initialBytesRead), out var bomLength);
            var sniffEnd = Math.Min(initialBytesRead, BinarySniffWindowBytes);
            long? binaryOffset = DetectBinaryOffset(readBuf.AsSpan(0, sniffEnd), bomLength, encodingKind);
            if (binaryOffset.HasValue && !query.IncludeBinary)
            {
                return new StreamSearchResult(null, SkippedBinary: true, 0);
            }

            var contextLines = Math.Max(0, query.ContextLines);
            var beforeBuffer = contextLines > 0 ? new Queue<BufferedContextLine>(contextLines) : null;
            var matchedLines = new List<ContentLineMatch>();
            var totalMatchesInFile = 0;
            var perFileCapReached = false;
            var effectiveMaxPerFile = query.MaxMatchesPerFile > 0
                ? Math.Min(query.MaxMatchesPerFile, maxMatchesRemainingForRun)
                : maxMatchesRemainingForRun;
            var oversizedLinesSkipped = 0L;
            var afterContextRemaining = 0;
            var lastEmittedLineNumber = 0;

            void RecordMatchLine(
                int ln,
                long byteOffset,
                ReadOnlySpan<char> decodedChars,
                bool isOversized,
                IReadOnlyList<SubmatchSpan> rawSubmatches)
            {
                if (rawSubmatches.Count == 0)
                {
                    if (contextLines > 0 && afterContextRemaining > 0)
                    {
                        var ctxText = TruncateChars(decodedChars, isOversized, out var ctxTruncated);
                        matchedLines.Add(new ContentLineMatch(ln, byteOffset, ctxText, ctxTruncated, IsContext: true, Array.Empty<SubmatchSpan>()));
                        lastEmittedLineNumber = ln;
                        afterContextRemaining--;
                    }
                    else if (beforeBuffer is not null && !perFileCapReached)
                    {
                        var ctxText = TruncateChars(decodedChars, isOversized, out var ctxTruncated);
                        if (beforeBuffer.Count == contextLines)
                        {
                            beforeBuffer.Dequeue();
                        }
                        beforeBuffer.Enqueue(new BufferedContextLine(ln, byteOffset, ctxText, ctxTruncated));
                    }

                    return;
                }

                if (perFileCapReached)
                {
                    afterContextRemaining = 0;
                    return;
                }

                // Flush before-context lines
                if (beforeBuffer is not null)
                {
                    while (beforeBuffer.Count > 0)
                    {
                        var ctx = beforeBuffer.Dequeue();
                        if (ctx.LineNumber > lastEmittedLineNumber)
                        {
                            matchedLines.Add(new ContentLineMatch(
                                ctx.LineNumber,
                                ctx.AbsoluteByteOffset,
                                ctx.LineText,
                                ctx.LineTruncated,
                                IsContext: true,
                                Array.Empty<SubmatchSpan>()));
                            lastEmittedLineNumber = ctx.LineNumber;
                        }
                    }
                }

                var lineText = TruncateChars(decodedChars, isOversized, out var truncated);
                var clippedSubs = ClipSubmatches(rawSubmatches, lineText.Length);

                var remainingBudget = effectiveMaxPerFile - totalMatchesInFile;
                if (remainingBudget <= 0)
                {
                    perFileCapReached = true;
                    afterContextRemaining = 0;
                    return;
                }

                var countedForThisLine = Math.Min(clippedSubs.Count > 0 ? clippedSubs.Count : rawSubmatches.Count, remainingBudget);
                totalMatchesInFile += countedForThisLine;
                var emittedSubs = countedForThisLine < clippedSubs.Count
                    ? clippedSubs.Take(countedForThisLine).ToList()
                    : clippedSubs;

                matchedLines.Add(new ContentLineMatch(
                    ln,
                    byteOffset,
                    lineText,
                    truncated,
                    IsContext: false,
                    emittedSubs));
                lastEmittedLineNumber = ln;
                afterContextRemaining = contextLines;

                if (totalMatchesInFile >= effectiveMaxPerFile)
                {
                    perFileCapReached = true;
                }
            }

            if (encodingKind == StreamEncodingKind.Utf8)
            {
                await ScanUtf8StreamAsync(
                    stream,
                    readBuf,
                    initialBytesRead,
                    bomLength,
                    lineCarry,
                    charScratch,
                    matcher,
                    counters,
                    RecordMatchLine,
                    () => perFileCapReached && afterContextRemaining <= 0,
                    v => oversizedLinesSkipped = v,
                    ct).ConfigureAwait(false);
            }
            else
            {
                await ScanUtf16StreamAsync(
                    stream,
                    readBuf,
                    initialBytesRead,
                    bomLength,
                    encodingKind == StreamEncodingKind.Utf16Le,
                    lineCarry,
                    charScratch,
                    matcher,
                    counters,
                    RecordMatchLine,
                    () => perFileCapReached && afterContextRemaining <= 0,
                    v => oversizedLinesSkipped = v,
                    ct).ConfigureAwait(false);
            }

            if (matchedLines.Count == 0 || totalMatchesInFile == 0)
            {
                return new StreamSearchResult(null, SkippedBinary: false, oversizedLinesSkipped);
            }

            var result = new SearchContentFileResult(
                fileEntry,
                matchedLines,
                totalMatchesInFile,
                perFileCapReached,
                binaryOffset);

            return new StreamSearchResult(result, SkippedBinary: false, oversizedLinesSkipped);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuf);
            ArrayPool<byte>.Shared.Return(lineCarry);
            ArrayPool<char>.Shared.Return(charScratch);
        }
    }

    private static async Task ScanUtf8StreamAsync(
        Stream stream,
        byte[] readBuf,
        int initialBytesRead,
        int bomLength,
        byte[] lineCarry,
        char[] charScratch,
        CompiledContentMatcher matcher,
        InternalFileWalker.WalkCounters? counters,
        Action<int, long, ReadOnlySpan<char>, bool, IReadOnlyList<SubmatchSpan>> recordLine,
        Func<bool> shouldStop,
        Action<long> setOversizedSkipped,
        CancellationToken ct)
    {
        var carryLen = 0;
        var skippingOversizedLine = false;
        var lineNumber = 1;
        long currentLineStartByteOffset = bomLength;
        long streamOffset = bomLength;
        var oversizedSkipped = 0L;

        bool ProcessLineBytes(int ln, long byteOffset, ReadOnlySpan<byte> lineBytes, bool isOversized)
        {
            if (shouldStop())
            {
                return false;
            }

            var submatches = matcher.MatchUtf8Line(lineBytes, charScratch, out var charLen, counters);
            if (submatches.Count > 0)
            {
                recordLine(ln, byteOffset, charScratch.AsSpan(0, charLen), isOversized, submatches);
                return true;
            }
            else if (matcher.NeedsContextTracking)
            {
                var decodedLen = Utf8Replacement.GetChars(lineBytes, charScratch);
                recordLine(ln, byteOffset, charScratch.AsSpan(0, decodedLen), isOversized, Array.Empty<SubmatchSpan>());
            }

            return false;
        }

        void ProcessChunk(ReadOnlySpan<byte> chunk)
        {
            while (chunk.Length > 0 && !shouldStop())
            {
                if (skippingOversizedLine)
                {
                    var nl = chunk.IndexOf((byte)'\n');
                    if (nl < 0)
                    {
                        streamOffset += chunk.Length;
                        return;
                    }

                    skippingOversizedLine = false;
                    streamOffset += nl + 1;
                    chunk = chunk[(nl + 1)..];
                    lineNumber++;
                    currentLineStartByteOffset = streamOffset;
                    continue;
                }

                var nlIdx = chunk.IndexOf((byte)'\n');
                if (nlIdx >= 0)
                {
                    if (carryLen == 0)
                    {
                        var isOversized = nlIdx > LineStagingWindowBytes;
                        var slice = isOversized ? chunk[..LineStagingWindowBytes] : chunk[..nlIdx];
                        if (!isOversized && slice.Length > 0 && slice[^1] == (byte)'\r')
                        {
                            slice = slice[..^1];
                        }

                        var matched = ProcessLineBytes(lineNumber, currentLineStartByteOffset, slice, isOversized);
                        if (isOversized && !matched)
                        {
                            oversizedSkipped++;
                        }
                    }
                    else
                    {
                        var spaceLeft = LineStagingWindowBytes - carryLen;
                        var isOversized = nlIdx > spaceLeft;
                        var toCopy = Math.Min(nlIdx, spaceLeft);
                        if (toCopy > 0)
                        {
                            chunk[..toCopy].CopyTo(lineCarry.AsSpan(carryLen));
                        }

                        var bufferedLen = carryLen + toCopy;
                        var slice = lineCarry.AsSpan(0, bufferedLen);
                        if (!isOversized && slice.Length > 0 && slice[^1] == (byte)'\r')
                        {
                            slice = slice[..^1];
                        }

                        var matched = ProcessLineBytes(lineNumber, currentLineStartByteOffset, slice, isOversized);
                        if (isOversized && !matched)
                        {
                            oversizedSkipped++;
                        }

                        carryLen = 0;
                    }

                    streamOffset += nlIdx + 1;
                    chunk = chunk[(nlIdx + 1)..];
                    lineNumber++;
                    currentLineStartByteOffset = streamOffset;
                }
                else
                {
                    var spaceLeft = LineStagingWindowBytes - carryLen;
                    if (chunk.Length > spaceLeft)
                    {
                        if (spaceLeft > 0)
                        {
                            chunk[..spaceLeft].CopyTo(lineCarry.AsSpan(carryLen));
                        }

                        var matched = ProcessLineBytes(lineNumber, currentLineStartByteOffset, lineCarry.AsSpan(0, LineStagingWindowBytes), isOversized: true);
                        if (!matched)
                        {
                            oversizedSkipped++;
                        }
                        carryLen = 0;
                        skippingOversizedLine = true;
                        streamOffset += chunk.Length;
                        return;
                    }

                    chunk.CopyTo(lineCarry.AsSpan(carryLen));
                    carryLen += chunk.Length;
                    streamOffset += chunk.Length;
                    return;
                }
            }
        }

        if (initialBytesRead > bomLength)
        {
            ProcessChunk(readBuf.AsSpan(bomLength, initialBytesRead - bomLength));
        }

        while (!shouldStop())
        {
            ct.ThrowIfCancellationRequested();
            var bytesRead = await stream.ReadAsync(readBuf.AsMemory(0, ReadChunkSizeBytes), ct).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                break;
            }

            ProcessChunk(readBuf.AsSpan(0, bytesRead));
        }

        if (!shouldStop() && !skippingOversizedLine && carryLen > 0)
        {
            var finalSlice = lineCarry.AsSpan(0, carryLen);
            if (finalSlice.Length > 0 && finalSlice[^1] == (byte)'\r')
            {
                finalSlice = finalSlice[..^1];
            }

            ProcessLineBytes(lineNumber, currentLineStartByteOffset, finalSlice, isOversized: false);
        }

        setOversizedSkipped(oversizedSkipped);
    }

    private static async Task ScanUtf16StreamAsync(
        Stream stream,
        byte[] readBuf,
        int initialBytesRead,
        int bomLength,
        bool isLittleEndian,
        byte[] lineCarry,
        char[] charScratch,
        CompiledContentMatcher matcher,
        InternalFileWalker.WalkCounters? counters,
        Action<int, long, ReadOnlySpan<char>, bool, IReadOnlyList<SubmatchSpan>> recordLine,
        Func<bool> shouldStop,
        Action<long> setOversizedSkipped,
        CancellationToken ct)
    {
        var encoding = isLittleEndian ? Utf16LeReplacement : Utf16BeReplacement;
        var carryLen = 0;
        var skippingOversizedLine = false;
        var lineNumber = 1;
        long currentLineStartByteOffset = bomLength;
        long streamOffset = bomLength;
        var oversizedSkipped = 0L;

        var hasTrailingOddByte = false;
        byte trailingOddByte = 0;

        bool ProcessUtf16LineBytes(int ln, long byteOffset, ReadOnlySpan<byte> lineBytes, bool isOversized)
        {
            if (shouldStop())
            {
                return false;
            }

            var charCount = encoding.GetChars(lineBytes, charScratch);
            var charSpan = charScratch.AsSpan(0, charCount);
            var submatches = matcher.MatchChars(charSpan, counters);
            if (submatches.Count > 0)
            {
                recordLine(ln, byteOffset, charSpan, isOversized, submatches);
                return true;
            }
            else if (matcher.NeedsContextTracking)
            {
                recordLine(ln, byteOffset, charSpan, isOversized, Array.Empty<SubmatchSpan>());
            }

            return false;
        }

        static bool IsCrCodeUnit(ReadOnlySpan<byte> span, bool le)
        {
            if (span.Length < 2)
            {
                return false;
            }

            var b0 = span[^2];
            var b1 = span[^1];
            return le ? (b0 == 0x0D && b1 == 0x00) : (b0 == 0x00 && b1 == 0x0D);
        }

        static int FindUtf16NewlineByteIndex(ReadOnlySpan<byte> alignedBytes, bool le)
        {
            var evenLen = alignedBytes.Length & ~1;
            if (le)
            {
                for (var i = 0; i < evenLen; i += 2)
                {
                    if (alignedBytes[i] == 0x0A && alignedBytes[i + 1] == 0x00)
                    {
                        return i;
                    }
                }
            }
            else
            {
                for (var i = 0; i < evenLen; i += 2)
                {
                    if (alignedBytes[i] == 0x00 && alignedBytes[i + 1] == 0x0A)
                    {
                        return i;
                    }
                }
            }

            return -1;
        }

        void ProcessAlignedChunk(ReadOnlySpan<byte> chunk)
        {
            while (chunk.Length >= 2 && !shouldStop())
            {
                if (skippingOversizedLine)
                {
                    var nl = FindUtf16NewlineByteIndex(chunk, isLittleEndian);
                    if (nl < 0)
                    {
                        streamOffset += chunk.Length;
                        return;
                    }

                    skippingOversizedLine = false;
                    streamOffset += nl + 2;
                    chunk = chunk[(nl + 2)..];
                    lineNumber++;
                    currentLineStartByteOffset = streamOffset;
                    continue;
                }

                var nlIdx = FindUtf16NewlineByteIndex(chunk, isLittleEndian);
                if (nlIdx >= 0)
                {
                    if (carryLen == 0)
                    {
                        var isOversized = nlIdx > LineStagingWindowBytes;
                        var slice = isOversized ? chunk[..LineStagingWindowBytes] : chunk[..nlIdx];
                        if (!isOversized && IsCrCodeUnit(slice, isLittleEndian))
                        {
                            slice = slice[..^2];
                        }

                        var matched = ProcessUtf16LineBytes(lineNumber, currentLineStartByteOffset, slice, isOversized);
                        if (isOversized && !matched)
                        {
                            oversizedSkipped++;
                        }
                    }
                    else
                    {
                        var spaceLeft = (LineStagingWindowBytes - carryLen) & ~1;
                        var isOversized = nlIdx > spaceLeft;
                        var toCopy = Math.Min(nlIdx, spaceLeft);
                        if (toCopy > 0)
                        {
                            chunk[..toCopy].CopyTo(lineCarry.AsSpan(carryLen));
                        }

                        var bufferedLen = carryLen + toCopy;
                        var slice = lineCarry.AsSpan(0, bufferedLen);
                        if (!isOversized && IsCrCodeUnit(slice, isLittleEndian))
                        {
                            slice = slice[..^2];
                        }

                        var matched = ProcessUtf16LineBytes(lineNumber, currentLineStartByteOffset, slice, isOversized);
                        if (isOversized && !matched)
                        {
                            oversizedSkipped++;
                        }

                        carryLen = 0;
                    }

                    streamOffset += nlIdx + 2;
                    chunk = chunk[(nlIdx + 2)..];
                    lineNumber++;
                    currentLineStartByteOffset = streamOffset;
                }
                else
                {
                    var spaceLeft = (LineStagingWindowBytes - carryLen) & ~1;
                    if (chunk.Length > spaceLeft)
                    {
                        if (spaceLeft > 0)
                        {
                            chunk[..spaceLeft].CopyTo(lineCarry.AsSpan(carryLen));
                        }

                        var matched = ProcessUtf16LineBytes(lineNumber, currentLineStartByteOffset, lineCarry.AsSpan(0, carryLen + spaceLeft), isOversized: true);
                        if (!matched)
                        {
                            oversizedSkipped++;
                        }
                        carryLen = 0;
                        skippingOversizedLine = true;
                        streamOffset += chunk.Length;
                        return;
                    }

                    chunk.CopyTo(lineCarry.AsSpan(carryLen));
                    carryLen += chunk.Length;
                    streamOffset += chunk.Length;
                    return;
                }
            }
        }

        void FeedRawSpan(ReadOnlySpan<byte> raw)
        {
            if (raw.Length == 0 || shouldStop())
            {
                return;
            }

            if (hasTrailingOddByte)
            {
                Span<byte> pair = stackalloc byte[2];
                pair[0] = trailingOddByte;
                pair[1] = raw[0];
                hasTrailingOddByte = false;
                ProcessAlignedChunk(pair);
                raw = raw[1..];
                if (raw.Length == 0)
                {
                    return;
                }
            }

            var evenLen = raw.Length & ~1;
            if (evenLen > 0)
            {
                ProcessAlignedChunk(raw[..evenLen]);
            }

            if ((raw.Length & 1) != 0)
            {
                hasTrailingOddByte = true;
                trailingOddByte = raw[^1];
            }
        }

        if (initialBytesRead > bomLength)
        {
            FeedRawSpan(readBuf.AsSpan(bomLength, initialBytesRead - bomLength));
        }

        while (!shouldStop())
        {
            ct.ThrowIfCancellationRequested();
            var bytesRead = await stream.ReadAsync(readBuf.AsMemory(0, ReadChunkSizeBytes), ct).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                break;
            }

            FeedRawSpan(readBuf.AsSpan(0, bytesRead));
        }

        if (!shouldStop() && !skippingOversizedLine)
        {
            if (hasTrailingOddByte && carryLen < LineStagingWindowBytes)
            {
                lineCarry[carryLen++] = trailingOddByte;
            }

            if (carryLen > 0)
            {
                var finalSlice = lineCarry.AsSpan(0, carryLen);
                if (IsCrCodeUnit(finalSlice, isLittleEndian))
                {
                    finalSlice = finalSlice[..^2];
                }

                ProcessUtf16LineBytes(lineNumber, currentLineStartByteOffset, finalSlice, isOversized: false);
            }
        }

        setOversizedSkipped(oversizedSkipped);
    }

    private static StreamEncodingKind DetectBom(ReadOnlySpan<byte> header, out int bomLength)
    {
        if (header.Length >= 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF)
        {
            bomLength = 3;
            return StreamEncodingKind.Utf8;
        }

        if (header.Length >= 2 && header[0] == 0xFF && header[1] == 0xFE)
        {
            bomLength = 2;
            return StreamEncodingKind.Utf16Le;
        }

        if (header.Length >= 2 && header[0] == 0xFE && header[1] == 0xFF)
        {
            bomLength = 2;
            return StreamEncodingKind.Utf16Be;
        }

        bomLength = 0;
        return StreamEncodingKind.Utf8;
    }

    private static long? DetectBinaryOffset(ReadOnlySpan<byte> sniffSpan, int bomLength, StreamEncodingKind encoding)
    {
        if (sniffSpan.Length <= bomLength)
        {
            return null;
        }

        if (encoding == StreamEncodingKind.Utf8)
        {
            var idx = sniffSpan[bomLength..].IndexOf((byte)0);
            return idx >= 0 ? bomLength + idx : null;
        }

        // UTF-16 LE / BE: check aligned 2-byte NUL code units (0x0000)
        for (var i = bomLength; i + 1 < sniffSpan.Length; i += 2)
        {
            if (sniffSpan[i] == 0 && sniffSpan[i + 1] == 0)
            {
                return i;
            }
        }

        return null;
    }

    private static string TruncateChars(ReadOnlySpan<char> chars, bool forceTruncated, out bool isTruncated)
    {
        if (chars.Length > MaxLineDisplayChars)
        {
            var len = MaxLineDisplayChars;
            if (char.IsHighSurrogate(chars[len - 1]))
            {
                len--;
            }

            isTruncated = true;
            return new string(chars[..len]);
        }

        isTruncated = forceTruncated;
        return new string(chars);
    }

    private static IReadOnlyList<SubmatchSpan> ClipSubmatches(IReadOnlyList<SubmatchSpan> submatches, int maxLen)
    {
        var allFit = true;
        for (var i = 0; i < submatches.Count; i++)
        {
            if (submatches[i].CharStart + submatches[i].CharLength > maxLen)
            {
                allFit = false;
                break;
            }
        }

        if (allFit)
        {
            return submatches;
        }

        var clipped = new List<SubmatchSpan>(submatches.Count);
        foreach (var sub in submatches)
        {
            if (sub.CharStart >= maxLen)
            {
                continue;
            }

            var len = Math.Min(sub.CharLength, maxLen - sub.CharStart);
            if (len > 0 || sub.CharLength == 0)
            {
                clipped.Add(new SubmatchSpan(sub.CharStart, len));
            }
        }

        return clipped;
    }

    private static bool IsSpecialOrNonRegularFile(string path, bool followSymlinks)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & (FileAttributes.Device | FileAttributes.Directory)) != 0)
        {
            return true;
        }

        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            if (!followSymlinks)
            {
                return true;
            }

            var target = File.ResolveLinkTarget(path, returnFinalTarget: true);
            if (target is null)
            {
                return true;
            }

            var targetAttrs = File.GetAttributes(target.FullName);
            if ((targetAttrs & (FileAttributes.Device | FileAttributes.Directory)) != 0)
            {
                return true;
            }
        }

        if (!OperatingSystem.IsWindows() && !InternalFileWalker.IsRegularFileForContentRead(path, followSymlinks))
        {
            return true;
        }

        return false;
    }

    private static SearchContentFileResult TrimFileResultToMatchBudget(
        SearchContentFileResult source,
        int budget,
        int contextLines)
    {
        var trimmed = new List<ContentLineMatch>(source.Lines.Count);
        var matchesKept = 0;
        var lastKeptMatchLineNumber = -1;
        var trailingContextKept = 0;

        foreach (var line in source.Lines)
        {
            if (line.IsContext)
            {
                if (matchesKept < budget)
                {
                    trimmed.Add(line);
                }
                else if (contextLines > 0
                    && lastKeptMatchLineNumber >= 0
                    && line.LineNumber <= lastKeptMatchLineNumber + contextLines
                    && trailingContextKept < contextLines)
                {
                    trimmed.Add(line);
                    trailingContextKept++;
                }
                continue;
            }

            if (matchesKept >= budget)
            {
                continue;
            }

            var lineCount = line.Submatches.Count > 0 ? line.Submatches.Count : 1;
            var take = Math.Min(lineCount, budget - matchesKept);
            var keptSubs = take < line.Submatches.Count
                ? line.Submatches.Take(take).ToArray()
                : line.Submatches;

            trimmed.Add(line with { Submatches = keptSubs });
            matchesKept += take;
            lastKeptMatchLineNumber = line.LineNumber;
            trailingContextKept = 0;
        }

        return source with
        {
            Lines = trimmed,
            TotalMatchesInFile = matchesKept,
        };
    }

    private enum StreamEncodingKind
    {
        Utf8,
        Utf16Le,
        Utf16Be,
    }

    private readonly record struct BufferedContextLine(
        int LineNumber,
        long AbsoluteByteOffset,
        string LineText,
        bool LineTruncated);

    private sealed class CompiledContentMatcher
    {
        private readonly string _pattern;
        private readonly bool _isRegex;
        private readonly bool _ignoreCase;
        private readonly bool _wholeWord;
        private readonly Regex? _regex;
        private readonly byte[]? _utf8ExactBytes;
        private readonly SearchValues<byte>? _utf8FirstByteFilter;
        private readonly SearchValues<string>? _literalSearchValues;

        public bool NeedsContextTracking { get; }
        public string? InvalidRegexError { get; }

        private CompiledContentMatcher(
            string pattern,
            bool isRegex,
            bool ignoreCase,
            bool wholeWord,
            bool needsContextTracking,
            Regex? regex,
            byte[]? utf8ExactBytes,
            SearchValues<byte>? utf8FirstByteFilter,
            SearchValues<string>? literalSearchValues,
            string? invalidRegexError)
        {
            _pattern = pattern;
            _isRegex = isRegex;
            _ignoreCase = ignoreCase;
            _wholeWord = wholeWord;
            NeedsContextTracking = needsContextTracking;
            _regex = regex;
            _utf8ExactBytes = utf8ExactBytes;
            _utf8FirstByteFilter = utf8FirstByteFilter;
            _literalSearchValues = literalSearchValues;
            InvalidRegexError = invalidRegexError;
        }

        public static CompiledContentMatcher Create(SearchContentQuery query)
        {
            var ignoreCase = query.CaseSensitivity switch
            {
                CaseSensitivityMode.Insensitive => true,
                CaseSensitivityMode.Sensitive => false,
                _ => !HasSmartCaseUppercase(query.Query, query.IsRegex),
            };

            if (query.IsRegex)
            {
                Regex? compiled = null;
                string? error = null;
                try
                {
                    var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
                    if (ignoreCase)
                    {
                        options |= RegexOptions.IgnoreCase;
                    }

                    compiled = new Regex(query.Query, options, TimeSpan.FromMilliseconds(250));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    error = $"Invalid regular expression: {ex.Message}";
                }

                return new CompiledContentMatcher(
                    query.Query,
                    isRegex: true,
                    ignoreCase,
                    query.WholeWord,
                    query.ContextLines > 0,
                    compiled,
                    utf8ExactBytes: null,
                    utf8FirstByteFilter: null,
                    literalSearchValues: null,
                    invalidRegexError: error);
            }

            byte[]? utf8Exact = null;
            SearchValues<byte>? firstByteFilter = null;

            if (!ignoreCase)
            {
                utf8Exact = Encoding.UTF8.GetBytes(query.Query);
                if (utf8Exact.Length > 0)
                {
                    firstByteFilter = SearchValues.Create([utf8Exact[0]]);
                }
            }
            else if (query.Query.Length > 0 && Ascii.IsValid(query.Query))
            {
                var c0 = query.Query[0];
                firstByteFilter = char.IsAsciiLetter(c0)
                    ? SearchValues.Create([(byte)char.ToLowerInvariant(c0), (byte)char.ToUpperInvariant(c0)])
                    : SearchValues.Create([(byte)c0]);
            }

            var literalSv = SearchValues.Create(
                [query.Query],
                ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

            return new CompiledContentMatcher(
                query.Query,
                isRegex: false,
                ignoreCase,
                query.WholeWord,
                query.ContextLines > 0,
                regex: null,
                utf8Exact,
                firstByteFilter,
                literalSv,
                invalidRegexError: null);
        }

        public IReadOnlyList<SubmatchSpan> MatchUtf8Line(
            ReadOnlySpan<byte> lineBytes,
            char[] charScratch,
            out int decodedCharLen,
            InternalFileWalker.WalkCounters? counters)
        {
            decodedCharLen = 0;

            if (!_isRegex)
            {
                if (!_ignoreCase && _utf8ExactBytes is not null)
                {
                    if (_utf8ExactBytes.Length == 0)
                    {
                        return Array.Empty<SubmatchSpan>();
                    }

                    if (_utf8FirstByteFilter is not null && !lineBytes.ContainsAny(_utf8FirstByteFilter))
                    {
                        return Array.Empty<SubmatchSpan>();
                    }

                    if (lineBytes.IndexOf(_utf8ExactBytes) < 0)
                    {
                        return Array.Empty<SubmatchSpan>();
                    }

                    decodedCharLen = Utf8Replacement.GetChars(lineBytes, charScratch);
                    return MatchChars(charScratch.AsSpan(0, decodedCharLen), counters);
                }

                if (_ignoreCase && _utf8FirstByteFilter is not null && !lineBytes.ContainsAny(_utf8FirstByteFilter))
                {
                    return Array.Empty<SubmatchSpan>();
                }
            }

            decodedCharLen = Utf8Replacement.GetChars(lineBytes, charScratch);
            return MatchChars(charScratch.AsSpan(0, decodedCharLen), counters);
        }

        public IReadOnlyList<SubmatchSpan> MatchChars(
            ReadOnlySpan<char> lineChars,
            InternalFileWalker.WalkCounters? counters)
        {
            if (_isRegex)
            {
                if (_regex is null)
                {
                    return Array.Empty<SubmatchSpan>();
                }

                try
                {
                    if (!_regex.IsMatch(lineChars))
                    {
                        return Array.Empty<SubmatchSpan>();
                    }

                    var list = new List<SubmatchSpan>();
                    foreach (var m in _regex.EnumerateMatches(lineChars))
                    {
                        if (_wholeWord && !PassesWholeWord(lineChars, m.Index, m.Length))
                        {
                            continue;
                        }

                        list.Add(new SubmatchSpan(m.Index, m.Length));
                    }

                    return list.Count > 0 ? list : Array.Empty<SubmatchSpan>();
                }
                catch (RegexMatchTimeoutException)
                {
                    counters?.AddWarning($"Regex match timed out on a line for pattern '{_pattern}'.");
                    return Array.Empty<SubmatchSpan>();
                }
            }

            if (_literalSearchValues is not null && !lineChars.ContainsAny(_literalSearchValues))
            {
                return Array.Empty<SubmatchSpan>();
            }

            var comparison = _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var patternSpan = _pattern.AsSpan();
            if (patternSpan.Length == 0)
            {
                return Array.Empty<SubmatchSpan>();
            }

            var matches = new List<SubmatchSpan>();
            var pos = 0;
            while (pos <= lineChars.Length - patternSpan.Length)
            {
                var found = lineChars[pos..].IndexOf(patternSpan, comparison);
                if (found < 0)
                {
                    break;
                }

                var absIdx = pos + found;
                if (!_wholeWord || PassesWholeWord(lineChars, absIdx, patternSpan.Length))
                {
                    matches.Add(new SubmatchSpan(absIdx, patternSpan.Length));
                }

                pos = absIdx + patternSpan.Length;
            }

            return matches.Count > 0 ? matches : Array.Empty<SubmatchSpan>();
        }

        private static bool PassesWholeWord(ReadOnlySpan<char> line, int start, int length)
        {
            if (start > 0 && IsWordChar(line[start - 1]))
            {
                return false;
            }

            var end = start + length;
            if (end < line.Length && IsWordChar(line[end]))
            {
                return false;
            }

            return true;
        }

        private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

        private static bool HasSmartCaseUppercase(string pattern, bool isRegex)
        {
            if (!isRegex)
            {
                foreach (var ch in pattern)
                {
                    if (char.IsUpper(ch))
                    {
                        return true;
                    }
                }

                return false;
            }

            for (var i = 0; i < pattern.Length; i++)
            {
                if (pattern[i] == '\\' && i + 1 < pattern.Length)
                {
                    i++;
                    continue;
                }

                if (char.IsUpper(pattern[i]))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
