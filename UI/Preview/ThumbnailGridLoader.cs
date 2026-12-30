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
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CrabCommander.Common;
using CrabCommander.Common.Preview;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Preview;

public readonly record struct ThumbnailLoadProgress(
    bool IsLoading,
    int CompletedCount,
    int TotalCount,
    int InFlightCount,
    int FailedCount,
    string? ActiveFileName,
    IReadOnlyList<string> ActiveFileNames,
    string? UnavailableReason,
    bool IsLocal);

/// <summary>
/// Coordinates per-pane thumbnail requests against <see cref="ThumbnailPipeline"/> and
/// <see cref="BitmapL1Cache"/> with listing-generation cancellation, off-UI WebP decoding,
/// and coalesced repaint notifications.
/// </summary>
public sealed class ThumbnailGridLoader : IDisposable
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();

    private readonly Func<ThumbnailPipeline?> _getPipeline;
    private readonly BitmapL1Cache _l1Cache;
    private readonly Func<bool> _isLocalProvider;
    private readonly Action _onThumbnailsUpdated;
    private readonly object _gate = new();
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _inFlightNames = new(StringComparer.Ordinal);
    private readonly List<string> _inFlightOrder = [];
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);

    private CancellationTokenSource _listingCts = new();
    private long _generation = 1;
    private string? _unavailableReason;
    private bool _loggedErrorForGeneration;
    private int _batchTotal;
    private int _batchCompleted;
    private int _batchFailed;
    private int _disposed;

    public string? UnavailableReason
    {
        get
        {
            lock (_gate)
            {
                return _unavailableReason;
            }
        }
    }

    public int InFlightCount
    {
        get
        {
            lock (_gate)
            {
                return _inFlight.Count;
            }
        }
    }

    public ThumbnailLoadProgress GetProgressSnapshot()
    {
        var isLocal = _isLocalProvider();
        lock (_gate)
        {
            var count = _inFlightOrder.Count;
            string? activeFile = null;
            List<string> activeFiles = count > 0 ? new List<string>(count) : [];
            // Reverse iteration mirrors P0 LIFO decoding order (top-left visible item first).
            for (var i = count - 1; i >= 0; i--)
            {
                if (_inFlightNames.TryGetValue(_inFlightOrder[i], out var name))
                {
                    activeFile ??= name;
                    activeFiles.Add(name);
                }
            }

            return new ThumbnailLoadProgress(
                IsLoading: _inFlight.Count > 0 && _unavailableReason is null,
                CompletedCount: _batchCompleted,
                TotalCount: _batchTotal,
                InFlightCount: _inFlight.Count,
                FailedCount: _batchFailed,
                ActiveFileName: activeFile,
                ActiveFileNames: activeFiles,
                UnavailableReason: _unavailableReason,
                IsLocal: isLocal);
        }
    }

    public ThumbnailGridLoader(
        Func<ThumbnailPipeline?> getPipeline,
        BitmapL1Cache l1Cache,
        Func<bool> isLocalProvider,
        Action onThumbnailsUpdated)
    {
        _getPipeline = getPipeline ?? throw new ArgumentNullException(nameof(getPipeline));
        _l1Cache = l1Cache ?? throw new ArgumentNullException(nameof(l1Cache));
        _isLocalProvider = isLocalProvider ?? throw new ArgumentNullException(nameof(isLocalProvider));
        _onThumbnailsUpdated = onThumbnailsUpdated ?? throw new ArgumentNullException(nameof(onThumbnailsUpdated));

        _l1Cache.Cleared += OnL1CacheCleared;
    }

    /// <summary>
    /// Images, videos, and PDFs generate real thumbnails in grid mode; folders, <c>..</c>,
    /// and non-media files render large themed Font Awesome category icons instead.
    /// </summary>
    public static bool IsThumbnailCandidate(FileViewModel item)
    {
        if (item is null || item.IsDirectory || item is ParentDirectoryFileViewModel)
        {
            return false;
        }

        return item.Category is FileTypeCategory.Image or FileTypeCategory.Video
            || string.Equals(item.Extension, "pdf", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildCacheKey(FileViewModel item, int bucketSize) =>
        $"{item.FullPath}|{item.SizeBytes}|{item.LastWriteTimeUtc.Ticks}|{bucketSize}";

    /// <summary>
    /// Cancels all in-flight thumbnail decodes for the previous directory/filter/tile-size epoch
    /// and resets per-listing failure state.
    /// </summary>
    public void ResetListing()
    {
        CancellationTokenSource oldCts;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            oldCts = _listingCts;
            _listingCts = new CancellationTokenSource();
            _generation++;
            _inFlight.Clear();
            _inFlightNames.Clear();
            _inFlightOrder.Clear();
            _failed.Clear();
            _unavailableReason = null;
            _loggedErrorForGeneration = false;
            _batchTotal = 0;
            _batchCompleted = 0;
            _batchFailed = 0;
        }

        try { oldCts.Cancel(); } catch { }
        oldCts.Dispose();
    }

    public bool TryAcquireThumbnail(
        FileViewModel item,
        int bucketSize,
        out BitmapL1Cache.BitmapLease? lease,
        out bool isLoading)
    {
        if (!IsThumbnailCandidate(item))
        {
            lease = null;
            isLoading = false;
            return false;
        }

        var key = BuildCacheKey(item, bucketSize);
        if (_l1Cache.TryAcquire(key, out lease) && lease is not null)
        {
            isLoading = false;
            return true;
        }

        lock (_gate)
        {
            isLoading = _inFlight.Contains(key) && !_failed.Contains(key);
        }

        lease = null;
        return false;
    }

    /// <summary>
    /// Enqueues visible viewport candidates (P0 LIFO, queued in reverse so the top-left visible
    /// item decodes first) followed by a prefetch margin above and below the viewport (P1 FIFO).
    /// </summary>
    public void RequestVisibleAndPrefetch(
        IReadOnlyList<FileViewModel> items,
        int firstVisible,
        int lastVisible,
        int prefetchMargin,
        int bucketSize)
    {
        if (_disposed != 0 || items.Count == 0 || _getPipeline() is not { } pipeline)
        {
            return;
        }

        var clampedFirst = Math.Clamp(firstVisible, 0, items.Count - 1);
        var clampedLast = Math.Clamp(lastVisible, clampedFirst, items.Count - 1);
        var isLocal = _isLocalProvider();

        long gen;
        CancellationToken token;
        var hadInFlight = false;
        lock (_gate)
        {
            if (_disposed != 0 || _unavailableReason is not null)
            {
                return;
            }

            gen = _generation;
            token = _listingCts.Token;
            hadInFlight = _inFlight.Count > 0;
            if (!hadInFlight)
            {
                _batchTotal = 0;
                _batchCompleted = 0;
                _batchFailed = 0;
            }
        }

        // Push visible items in reverse order because P0 in ThumbnailPipeline is a LIFO stack,
        // and enqueue atomically via EnqueueBatch so workers pop the top-left visible item first.
        var batch = new List<(ThumbnailRequest Request, string CacheKey)>();
        for (var i = clampedLast; i >= clampedFirst; i--)
        {
            TryCollectItem(items[i], bucketSize, ThumbnailPriority.Viewport, isLocal, gen, token, batch);
        }

        if (prefetchMargin > 0)
        {
            var afterEnd = Math.Min(items.Count - 1, clampedLast + prefetchMargin);
            for (var i = clampedLast + 1; i <= afterEnd; i++)
            {
                TryCollectItem(items[i], bucketSize, ThumbnailPriority.Prefetch, isLocal, gen, token, batch);
            }

            var beforeStart = Math.Max(0, clampedFirst - prefetchMargin);
            for (var i = clampedFirst - 1; i >= beforeStart; i--)
            {
                TryCollectItem(items[i], bucketSize, ThumbnailPriority.Prefetch, isLocal, gen, token, batch);
            }
        }

        if (batch.Count == 0)
        {
            return;
        }

        var requests = new ThumbnailRequest[batch.Count];
        for (var i = 0; i < batch.Count; i++)
        {
            requests[i] = batch[i].Request;
        }

        var tasks = pipeline.EnqueueBatch(requests, token);
        for (var i = 0; i < batch.Count; i++)
        {
            _ = ProcessRequestAsync(tasks[i], batch[i].Request, batch[i].CacheKey, gen, token);
        }

        if (!hadInFlight)
        {
            _onThumbnailsUpdated();
        }
    }

    private void TryCollectItem(
        FileViewModel item,
        int bucketSize,
        ThumbnailPriority priority,
        bool isLocal,
        long generation,
        CancellationToken token,
        List<(ThumbnailRequest Request, string CacheKey)> batch)
    {
        if (!IsThumbnailCandidate(item) || token.IsCancellationRequested)
        {
            return;
        }

        var key = BuildCacheKey(item, bucketSize);
        if (_l1Cache.Contains(key))
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed != 0 || generation != _generation || _unavailableReason is not null || _inFlight.Contains(key) || _failed.Contains(key))
            {
                return;
            }

            _inFlight.Add(key);
            _inFlightNames[key] = item.Name;
            _inFlightOrder.Add(key);
            _batchTotal++;
        }

        var req = new ThumbnailRequest(
            item.FullPath,
            item.Name,
            item.SizeBytes,
            item.LastWriteTimeUtc.Ticks,
            bucketSize,
            priority,
            IsLocal: isLocal);
        batch.Add((req, key));
    }

    private async Task ProcessRequestAsync(
        Task<ThumbnailResult> enqueueTask,
        ThumbnailRequest request,
        string cacheKey,
        long generation,
        CancellationToken token)
    {
        var notify = false;
        var itemFailed = false;
        try
        {
            var result = await enqueueTask.ConfigureAwait(false);
            if (token.IsCancellationRequested || !IsCurrentGeneration(generation))
            {
                return;
            }

            if (result.IsUnavailable)
            {
                itemFailed = true;
                var reason = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "Thumbnail generation is unavailable on this host."
                    : result.ErrorMessage!;
                var shouldLog = false;
                CancellationTokenSource? ctsToCancel = null;
                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        _failed.Add(cacheKey);
                        if (_unavailableReason is null)
                        {
                            _unavailableReason = reason;
                            shouldLog = true;
                            ctsToCancel = _listingCts;
                        }
                    }
                }
                if (ctsToCancel is not null)
                {
                    try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { }
                }
                if (shouldLog)
                {
                    Logger.Warn($"Thumbnails unavailable ({(request.IsLocal ? "local" : "remote")}): {reason}");
                }
                notify = true;
                return;
            }

            if (!result.Supported || result.WebpBytes.Length == 0)
            {
                itemFailed = true;
                var shouldLog = false;
                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        _failed.Add(cacheKey);
                        if (!_loggedErrorForGeneration && !string.IsNullOrWhiteSpace(result.ErrorMessage))
                        {
                            _loggedErrorForGeneration = true;
                            shouldLog = true;
                        }
                    }
                }
                if (shouldLog)
                {
                    Logger.Warn($"Thumbnail decode failed for '{request.FileName}': {result.ErrorMessage}");
                }
                notify = true;
                return;
            }

            var bitmap = await Task.Run(() =>
            {
                using var ms = new MemoryStream(result.WebpBytes, writable: false);
                return new Bitmap(ms);
            }, token).ConfigureAwait(false);

            if (token.IsCancellationRequested || !IsCurrentGeneration(generation))
            {
                bitmap.Dispose();
                return;
            }

            _l1Cache.Put(cacheKey, bitmap);
            notify = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            itemFailed = true;
            var shouldLog = false;
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _failed.Add(cacheKey);
                    if (!_loggedErrorForGeneration)
                    {
                        _loggedErrorForGeneration = true;
                        shouldLog = true;
                    }
                }
            }
            if (shouldLog)
            {
                Logger.Warn($"Thumbnail request threw for '{request.FileName}': {ex.Message}");
            }
            notify = true;
        }
        finally
        {
            var removedActive = false;
            lock (_gate)
            {
                if (generation == _generation && _inFlight.Remove(cacheKey))
                {
                    _inFlightNames.Remove(cacheKey);
                    _inFlightOrder.Remove(cacheKey);
                    _batchCompleted++;
                    if (itemFailed)
                    {
                        _batchFailed++;
                    }
                    removedActive = true;
                }
            }

            if (notify || removedActive)
            {
                _onThumbnailsUpdated();
            }
        }
    }

    private bool IsCurrentGeneration(long generation)
    {
        lock (_gate)
        {
            return _disposed == 0 && _generation == generation;
        }
    }

    private void OnL1CacheCleared(object? sender, EventArgs e)
    {
        if (_disposed == 0)
        {
            _onThumbnailsUpdated();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _l1Cache.Cleared -= OnL1CacheCleared;

        CancellationTokenSource cts;
        lock (_gate)
        {
            cts = _listingCts;
            _inFlight.Clear();
            _inFlightNames.Clear();
            _inFlightOrder.Clear();
            _failed.Clear();
            _batchTotal = 0;
            _batchCompleted = 0;
            _batchFailed = 0;
        }

        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }
}
