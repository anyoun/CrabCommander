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

using CrabCommander.DecoderWorker;

namespace CrabCommander.Common.Preview;

public enum ThumbnailPriority
{
    Viewport = 0,
    Prefetch = 1,
    Background = 2,
}

public sealed record ThumbnailRequest(
    string FullPath,
    string FileName,
    long FileSize,
    long MtimeUtcTicks,
    int BucketSize,
    ThumbnailPriority Priority,
    bool IsLocal = true);

public sealed record ThumbnailResult(
    string FullPath,
    int BucketSize,
    bool Supported,
    int Width,
    int Height,
    byte[] WebpBytes,
    bool FromCache,
    string? ErrorMessage = null,
    bool GeneratedOnServer = false,
    bool IsUnavailable = false);

public sealed record ThumbnailPipelineOptions(
    int? MaxWorkers = null,
    int RecycleAfterItems = 200,
    long RecycleAfterBytes = 256L * 1024 * 1024,
    int MaxConcurrentRemoteReads = 2,
    TimeSpan? RequestTimeout = null);

/// <summary>
/// Reusable bounded multi-worker batch thumbnailing service shared across folder views,
/// contact sheets, and thumbnail grid views.
/// Supports P0 (viewport LIFO), P1 (prefetch FIFO), P2 (background FIFO), per-server WebP caching,
/// poison-pill skipping, remote read throttling, and worker recycling.
/// </summary>
public sealed class ThumbnailPipeline : IAsyncDisposable
{
    private readonly record struct QueueKey(string FullPath, int BucketSize);

    private sealed class QueuedJob
    {
        public required ThumbnailRequest Request { get; set; }
        public required CancellationToken CancellationToken { get; init; }
        public required TaskCompletionSource<ThumbnailResult> Completion { get; init; }
    }

    private readonly ThumbnailCache _cache;
    private readonly Func<IFileProvider?> _getFileProvider;
    private readonly ISandboxLauncher _launcher;
    private readonly WorkerLaunchSpec? _workerSpec;
    private readonly ThumbnailPipelineOptions _options;
    private readonly int _workerCount;
    private readonly SemaphoreSlim _remoteReadThrottle;
    private readonly object _queueGate = new();
    private readonly SemaphoreSlim _workAvailable = new(0);
    private readonly Stack<QueueKey> _p0ViewportLifo = new();
    private readonly Queue<QueueKey> _p1PrefetchFifo = new();
    private readonly Queue<QueueKey> _p2BackgroundFifo = new();
    private readonly Dictionary<QueueKey, QueuedJob> _pendingMap = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<Task> _workerLoops = [];
    private int _disposed;
    private int _workersStarted;
    private int _serverGeneratedCount;
    private int _clientGeneratedCount;

    public ThumbnailPipeline(
        ThumbnailCache cache,
        Func<IFileProvider?> getFileProvider,
        bool isRemoteProvider = false,
        ISandboxLauncher? launcher = null,
        WorkerLaunchSpec? workerSpec = null,
        ThumbnailPipelineOptions? options = null)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _getFileProvider = getFileProvider ?? throw new ArgumentNullException(nameof(getFileProvider));
        _launcher = launcher ?? SandboxLauncherFactory.CreateDefault();
        _workerSpec = workerSpec ?? SandboxLauncherFactory.ResolveWorkerSpec(belowNormalPriority: true);
        _options = options ?? new ThumbnailPipelineOptions();
        _workerCount = _options.MaxWorkers ?? (isRemoteProvider ? 2 : Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        _workerCount = Math.Max(1, _workerCount);
        _remoteReadThrottle = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentRemoteReads), Math.Max(1, _options.MaxConcurrentRemoteReads));
    }

    public int WorkerSpawnCount => Volatile.Read(ref _totalWorkersSpawned);
    public int ServerGeneratedCount => Volatile.Read(ref _serverGeneratedCount);
    public int ClientGeneratedCount => Volatile.Read(ref _clientGeneratedCount);

    private int _totalWorkersSpawned;

    public Task<ThumbnailResult> EnqueueAsync(ThumbnailRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (TryGetFastResult(request, out var fastTask))
        {
            return fastTask;
        }

        EnsureWorkersStarted();

        var key = new QueueKey(request.FullPath, request.BucketSize);
        TaskCompletionSource<ThumbnailResult>? createdTcs = null;
        Task<ThumbnailResult> task;
        lock (_queueGate)
        {
            task = EnqueueLocked(request, key, cancellationToken, out var pushed, out createdTcs);
            if (pushed)
            {
                _workAvailable.Release();
            }
        }

        if (createdTcs is not null && cancellationToken.CanBeCanceled)
        {
            RegisterCancellation(key, createdTcs, cancellationToken);
        }

        return task;
    }

    /// <summary>
    /// Enqueues a batch of requests atomically under the queue lock before releasing worker
    /// semaphores so LIFO viewport items decode strictly from last-pushed (top-left) first.
    /// </summary>
    public IReadOnlyList<Task<ThumbnailResult>> EnqueueBatch(
        IReadOnlyList<ThumbnailRequest> requests,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (requests.Count == 0)
        {
            return [];
        }

        var results = new Task<ThumbnailResult>[requests.Count];
        List<(QueueKey Key, TaskCompletionSource<ThumbnailResult> Tcs)>? createdList = null;
        var hasQueuedWork = false;
        for (var i = 0; i < requests.Count; i++)
        {
            if (TryGetFastResult(requests[i], out var fastTask))
            {
                results[i] = fastTask;
            }
            else
            {
                hasQueuedWork = true;
            }
        }

        if (!hasQueuedWork)
        {
            return results;
        }

        EnsureWorkersStarted();

        var releaseCount = 0;
        lock (_queueGate)
        {
            for (var i = 0; i < requests.Count; i++)
            {
                if (results[i] is not null)
                {
                    continue;
                }

                var req = requests[i];
                var key = new QueueKey(req.FullPath, req.BucketSize);
                results[i] = EnqueueLocked(req, key, cancellationToken, out var pushed, out var createdTcs);
                if (pushed)
                {
                    releaseCount++;
                }
                if (createdTcs is not null)
                {
                    (createdList ??= []).Add((key, createdTcs));
                }
            }

            if (releaseCount > 0)
            {
                _workAvailable.Release(releaseCount);
            }
        }

        if (createdList is not null && cancellationToken.CanBeCanceled)
        {
            foreach (var (key, tcs) in createdList)
            {
                RegisterCancellation(key, tcs, cancellationToken);
            }
        }

        return results;
    }

    private bool TryGetFastResult(ThumbnailRequest request, out Task<ThumbnailResult> task)
    {
        // Fast cache / poison-pill check before queueing worker slots.
        var cached = _cache.TryGet(request.FullPath, request.FileSize, request.MtimeUtcTicks, request.BucketSize);
        if (cached is not null)
        {
            task = Task.FromResult(new ThumbnailResult(
                request.FullPath,
                request.BucketSize,
                true,
                cached.Width,
                cached.Height,
                cached.WebpBytes,
                FromCache: true));
            return true;
        }

        if (_cache.IsPoisonPill(request.FullPath, request.FileSize, request.MtimeUtcTicks, request.BucketSize))
        {
            task = Task.FromResult(new ThumbnailResult(
                request.FullPath,
                request.BucketSize,
                false,
                0,
                0,
                [],
                FromCache: false,
                ErrorMessage: "Skipped known failing file (poison-pill cache)."));
            return true;
        }

        task = null!;
        return false;
    }

    private Task<ThumbnailResult> EnqueueLocked(
        ThumbnailRequest request,
        QueueKey key,
        CancellationToken cancellationToken,
        out bool pushed,
        out TaskCompletionSource<ThumbnailResult>? createdTcs)
    {
        if (_pendingMap.TryGetValue(key, out var existing))
        {
            pushed = request.Priority < existing.Request.Priority;
            if (pushed)
            {
                existing.Request = request;
                PushKeyLocked(key, request.Priority);
            }
            createdTcs = null;
            return existing.Completion.Task;
        }

        createdTcs = new TaskCompletionSource<ThumbnailResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingMap[key] = new QueuedJob
        {
            Request = request,
            CancellationToken = cancellationToken,
            Completion = createdTcs,
        };
        PushKeyLocked(key, request.Priority);
        pushed = true;
        return createdTcs.Task;
    }

    private void RegisterCancellation(QueueKey key, TaskCompletionSource<ThumbnailResult> tcs, CancellationToken cancellationToken)
    {
        cancellationToken.Register(() =>
        {
            lock (_queueGate)
            {
                if (_pendingMap.TryGetValue(key, out var job) && ReferenceEquals(job.Completion, tcs))
                {
                    _pendingMap.Remove(key);
                    job.Completion.TrySetCanceled(cancellationToken);
                }
            }
        });
    }

    public async Task<IReadOnlyList<ThumbnailResult>> ProcessBatchAsync(
        IEnumerable<ThumbnailRequest> requests,
        CancellationToken cancellationToken = default)
    {
        var tasks = EnqueueBatch(requests as IReadOnlyList<ThumbnailRequest> ?? requests.ToList(), cancellationToken);
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private void PushKeyLocked(QueueKey key, ThumbnailPriority priority)
    {
        switch (priority)
        {
            case ThumbnailPriority.Viewport:
                _p0ViewportLifo.Push(key);
                break;
            case ThumbnailPriority.Prefetch:
                _p1PrefetchFifo.Enqueue(key);
                break;
            default:
                _p2BackgroundFifo.Enqueue(key);
                break;
        }
    }

    private void EnsureWorkersStarted()
    {
        if (Interlocked.CompareExchange(ref _workersStarted, 1, 0) != 0)
        {
            return;
        }

        for (var i = 0; i < _workerCount; i++)
        {
            _workerLoops.Add(Task.Run(WorkerLoopAsync));
        }
    }

    private async Task WorkerLoopAsync()
    {
        WorkerSession? session = null;
        var itemsOnWorker = 0;
        long bytesOnWorker = 0;

        try
        {
            while (!_disposeCts.IsCancellationRequested)
            {
                await _workAvailable.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                var job = TryPopNextJob();
                if (job is null)
                {
                    continue;
                }

                if (job.CancellationToken.IsCancellationRequested)
                {
                    job.Completion.TrySetCanceled(job.CancellationToken);
                    continue;
                }

                var req = job.Request;
                var cached = _cache.TryGet(req.FullPath, req.FileSize, req.MtimeUtcTicks, req.BucketSize);
                if (cached is not null)
                {
                    job.Completion.TrySetResult(new ThumbnailResult(req.FullPath, req.BucketSize, true, cached.Width, cached.Height, cached.WebpBytes, FromCache: true));
                    continue;
                }

                // Remote files must always be thumbnailed on the server so raw media/video bytes are never
                // pulled over the wire to the client; fail directly if server thumbnailing is unavailable.
                if (!req.IsLocal)
                {
                    try
                    {
                        var serverResult = await ExecuteRemoteServerJobAsync(job).ConfigureAwait(false);
                        job.Completion.TrySetResult(serverResult);
                        if (serverResult.IsUnavailable)
                        {
                            FailQueuedJobsAsUnavailable(isLocal: false, serverResult.ErrorMessage);
                        }
                    }
                    catch (OperationCanceledException) when (!_disposeCts.IsCancellationRequested && job.CancellationToken.IsCancellationRequested)
                    {
                        job.Completion.TrySetCanceled(job.CancellationToken);
                    }
                    continue;
                }

                // Recycle worker cleanly after configured item/memory threshold.
                if (session is not null &&
                    (session.HasExited ||
                     itemsOnWorker >= _options.RecycleAfterItems ||
                     bytesOnWorker >= _options.RecycleAfterBytes))
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    session = null;
                    itemsOnWorker = 0;
                    bytesOnWorker = 0;
                }

                if (session is null)
                {
                    var probe = _workerSpec is null ? null : _launcher.Probe(_workerSpec);
                    if (_workerSpec is null || probe is null || !probe.IsSupported)
                    {
                        var detail = probe is null
                            ? "Decoder.Worker binary not found."
                            : probe.Detail;
                        job.Completion.TrySetResult(new ThumbnailResult(
                            job.Request.FullPath,
                            job.Request.BucketSize,
                            false,
                            0,
                            0,
                            [],
                            FromCache: false,
                            ErrorMessage: detail,
                            IsUnavailable: true));
                        FailQueuedJobsAsUnavailable(isLocal: true, detail);
                        continue;
                    }

                    try
                    {
                        session = new WorkerSession(_launcher, _workerSpec);
                        await session.WaitForReadyAsync(_disposeCts.Token).ConfigureAwait(false);
                        Interlocked.Increment(ref _totalWorkersSpawned);
                        itemsOnWorker = 0;
                        bytesOnWorker = 0;
                    }
                    catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (session is not null)
                        {
                            try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
                            session = null;
                        }
                        job.Completion.TrySetResult(new ThumbnailResult(
                            req.FullPath,
                            req.BucketSize,
                            false,
                            0,
                            0,
                            [],
                            FromCache: false,
                            ErrorMessage: ex.Message,
                            IsUnavailable: true));
                        FailQueuedJobsAsUnavailable(isLocal: true, ex.Message);
                        continue;
                    }
                }

                ThumbnailResult result;
                try
                {
                    result = await ExecuteJobAsync(session, job).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_disposeCts.IsCancellationRequested && job.CancellationToken.IsCancellationRequested)
                {
                    job.Completion.TrySetCanceled(job.CancellationToken);
                    continue;
                }

                itemsOnWorker++;
                bytesOnWorker += Math.Max(result.WebpBytes.Length, 4096);
                if (result.Supported && !result.FromCache)
                {
                    Interlocked.Increment(ref _clientGeneratedCount);
                }

                if (session.HasExited)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    session = null;
                    itemsOnWorker = 0;
                    bytesOnWorker = 0;
                }

                job.Completion.TrySetResult(result);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task<ThumbnailResult> ExecuteRemoteServerJobAsync(QueuedJob job)
    {
        var req = job.Request;
        if (_getFileProvider() is not { } remoteProvider)
        {
            return new ThumbnailResult(
                req.FullPath,
                req.BucketSize,
                false,
                0,
                0,
                [],
                FromCache: false,
                ErrorMessage: "No file provider available for server-side thumbnail generation.");
        }

        var throttleAcquired = false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken, _disposeCts.Token);
        linked.CancelAfter(_options.RequestTimeout ?? TimeSpan.FromSeconds(15));

        try
        {
            await _remoteReadThrottle.WaitAsync(linked.Token).ConfigureAwait(false);
            throttleAcquired = true;

            var res = await remoteProvider.GenerateThumbnail(req.FullPath, req.BucketSize, linked.Token)
                .ConfigureAwait(false);

            switch (res.Status)
            {
                case ServerThumbnailStatus.Ok when res.WebpBytes.Length > 0:
                {
                    var effectiveSize = req.FileSize > 0 ? req.FileSize : res.FileSize;
                    var effectiveMtime = req.MtimeUtcTicks > 0 ? req.MtimeUtcTicks : res.MtimeUtcTicks;
                    _cache.Put(req.FullPath, effectiveSize, effectiveMtime, req.BucketSize, res.Width, res.Height, res.WebpBytes);
                    Interlocked.Increment(ref _serverGeneratedCount);
                    return new ThumbnailResult(
                        req.FullPath,
                        req.BucketSize,
                        true,
                        res.Width,
                        res.Height,
                        res.WebpBytes,
                        FromCache: false,
                        GeneratedOnServer: true);
                }

                case ServerThumbnailStatus.Unsupported:
                    _cache.RecordPoisonPill(req.FullPath, req.FileSize, req.MtimeUtcTicks, req.BucketSize, res.ErrorMessage ?? "Unsupported or undecodable thumbnail.");
                    return new ThumbnailResult(req.FullPath, req.BucketSize, false, 0, 0, [], FromCache: false, ErrorMessage: res.ErrorMessage);

                case ServerThumbnailStatus.Failed:
                    _cache.RecordPoisonPill(req.FullPath, req.FileSize, req.MtimeUtcTicks, req.BucketSize, res.ErrorMessage ?? "Server thumbnail decode failed.");
                    return new ThumbnailResult(req.FullPath, req.BucketSize, false, 0, 0, [], FromCache: false, ErrorMessage: res.ErrorMessage);

                case ServerThumbnailStatus.Unavailable:
                default:
                    return new ThumbnailResult(
                        req.FullPath,
                        req.BucketSize,
                        false,
                        0,
                        0,
                        [],
                        FromCache: false,
                        ErrorMessage: res.ErrorMessage ?? "Server-side thumbnail generation is unavailable on this host.",
                        IsUnavailable: true);
            }
        }
        catch (OperationCanceledException) when (job.CancellationToken.IsCancellationRequested || _disposeCts.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ThumbnailResult(req.FullPath, req.BucketSize, false, 0, 0, [], FromCache: false, ErrorMessage: ex.Message);
        }
        finally
        {
            if (throttleAcquired)
            {
                _remoteReadThrottle.Release();
            }
        }
    }

    private void FailQueuedJobsAsUnavailable(bool isLocal, string? detail)
    {
        List<QueuedJob>? toFail = null;
        lock (_queueGate)
        {
            List<QueueKey>? keysToRemove = null;
            foreach (var (key, pending) in _pendingMap)
            {
                if (pending.Request.IsLocal != isLocal)
                {
                    continue;
                }

                (keysToRemove ??= []).Add(key);
                (toFail ??= []).Add(pending);
            }

            if (keysToRemove is not null)
            {
                foreach (var key in keysToRemove)
                {
                    _pendingMap.Remove(key);
                }
            }
        }

        if (toFail is null)
        {
            return;
        }

        foreach (var pending in toFail)
        {
            pending.Completion.TrySetResult(new ThumbnailResult(
                pending.Request.FullPath,
                pending.Request.BucketSize,
                false,
                0,
                0,
                [],
                FromCache: false,
                ErrorMessage: detail,
                IsUnavailable: true));
        }
    }

    private QueuedJob? TryPopNextJob()
    {
        lock (_queueGate)
        {
            while (_p0ViewportLifo.Count > 0)
            {
                var k = _p0ViewportLifo.Pop();
                if (_pendingMap.Remove(k, out var job)) return job;
            }
            while (_p1PrefetchFifo.Count > 0)
            {
                var k = _p1PrefetchFifo.Dequeue();
                if (_pendingMap.Remove(k, out var job)) return job;
            }
            while (_p2BackgroundFifo.Count > 0)
            {
                var k = _p2BackgroundFifo.Dequeue();
                if (_pendingMap.Remove(k, out var job)) return job;
            }
            return null;
        }
    }

    private async Task<ThumbnailResult> ExecuteJobAsync(WorkerSession session, QueuedJob job)
    {
        var req = job.Request;
        var cached = _cache.TryGet(req.FullPath, req.FileSize, req.MtimeUtcTicks, req.BucketSize);
        if (cached is not null)
        {
            return new ThumbnailResult(req.FullPath, req.BucketSize, true, cached.Width, cached.Height, cached.WebpBytes, FromCache: true);
        }

        IFileByteSource? rawSource = null;
        IFileByteSource? cachedSource = null;
        ulong? openedFileId = null;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken, _disposeCts.Token);
        linked.CancelAfter(_options.RequestTimeout ?? TimeSpan.FromSeconds(15));

        try
        {
            if (!File.Exists(req.FullPath))
            {
                throw new FileNotFoundException($"File not found: '{req.FullPath}'.", req.FullPath);
            }

            rawSource = new LocalFileByteSource(req.FullPath);

            cachedSource = new BlockCachedByteSource(rawSource, maxBlocks: 16);
            openedFileId = await session.OpenFileAsync(cachedSource, req.FileName, string.Empty, linked.Token)
                .ConfigureAwait(false);

            var reply = await session.GenerateThumbnailAsync(
                openedFileId.Value,
                req.FileName,
                req.FileSize,
                req.BucketSize,
                encodeWebp: true,
                cancellationToken: linked.Token).ConfigureAwait(false);

            if (!reply.Supported || reply.ImageBytes.IsEmpty)
            {
                _cache.RecordPoisonPill(req.FullPath, req.FileSize, req.MtimeUtcTicks, req.BucketSize, "Unsupported or undecodable thumbnail.");
                return new ThumbnailResult(req.FullPath, req.BucketSize, false, 0, 0, [], FromCache: false);
            }

            var bytes = reply.ImageBytes.ToByteArray();
            _cache.Put(req.FullPath, req.FileSize, req.MtimeUtcTicks, req.BucketSize, reply.Width, reply.Height, bytes);
            return new ThumbnailResult(req.FullPath, req.BucketSize, true, reply.Width, reply.Height, bytes, FromCache: false);
        }
        catch (OperationCanceledException) when (job.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _cache.RecordPoisonPill(req.FullPath, req.FileSize, req.MtimeUtcTicks, req.BucketSize, ex.Message);
            return new ThumbnailResult(req.FullPath, req.BucketSize, false, 0, 0, [], FromCache: false, ErrorMessage: ex.Message);
        }
        finally
        {
            if (openedFileId.HasValue)
            {
                await session.CloseFileAsync(openedFileId.Value, disposeSource: true).ConfigureAwait(false);
            }
            else
            {
                cachedSource?.Dispose();
                rawSource?.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        lock (_queueGate)
        {
            foreach (var job in _pendingMap.Values)
            {
                job.Completion.TrySetCanceled();
            }
            _pendingMap.Clear();
            _p0ViewportLifo.Clear();
            _p1PrefetchFifo.Clear();
            _p2BackgroundFifo.Clear();
        }

        try { await Task.WhenAll(_workerLoops).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        _workAvailable.Dispose();
        _remoteReadThrottle.Dispose();
        _disposeCts.Dispose();
    }
}
