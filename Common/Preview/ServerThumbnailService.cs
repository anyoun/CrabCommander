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
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CrabCommander.Common.Preview;

public interface IServerThumbnailGenerator
{
    bool IsAvailable { get; }
    string BackendName { get; }
    string? UnavailableReason => null;
    Task<ServerThumbnailResult> GenerateThumbnailAsync(string fullPath, int bucketSize, CancellationToken cancellationToken = default);
}

public sealed record ServerThumbnailServiceOptions(
    int? MaxWorkers = null,
    int RecycleAfterItems = 200,
    long RecycleAfterBytes = 256L * 1024 * 1024,
    TimeSpan? RequestTimeout = null,
    int MinBucketSize = 32,
    int MaxBucketSize = 1024);

/// <summary>
/// Server-side sandboxed thumbnail generator that reuses <c>Decoder.Worker</c> over <see cref="WorkerSession"/>
/// using local disk reads inside the worker host process, strict OS sandboxing, single-file isolation for
/// untrusted/high-risk files, and lazy bounded worker pooling.
/// </summary>
public sealed class ServerThumbnailService : IServerThumbnailGenerator, IAsyncDisposable, IDisposable
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();

    private sealed class PooledWorker(WorkerSession session)
    {
        public WorkerSession Session { get; } = session;
        public int ItemsProcessed;
        public long BytesProcessed;
    }

    private readonly ISandboxLauncher _launcher;
    private readonly WorkerLaunchSpec? _workerSpec;
    private readonly ServerThumbnailServiceOptions _options;
    private readonly SandboxProbeResult _probe;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ConcurrentBag<PooledWorker> _pool = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private int _workerSpawnCount;
    private int _singleWorkerIsolationCount;
    private int _disposed;

    public ServerThumbnailService(
        ISandboxLauncher? launcher = null,
        WorkerLaunchSpec? workerSpec = null,
        ServerThumbnailServiceOptions? options = null)
    {
        _launcher = launcher ?? SandboxLauncherFactory.CreateDefault();
        _workerSpec = workerSpec ?? SandboxLauncherFactory.ResolveWorkerSpec(belowNormalPriority: true);
        _options = options ?? new ServerThumbnailServiceOptions();
        _probe = _workerSpec is null
            ? new SandboxProbeResult(false, _launcher.BackendName, "Decoder.Worker binary not found.")
            : _launcher.Probe(_workerSpec);

        var maxWorkers = Math.Max(1, _options.MaxWorkers ?? Math.Clamp(Environment.ProcessorCount / 2, 1, 2));
        _concurrencyGate = new SemaphoreSlim(maxWorkers, maxWorkers);
    }

    public bool IsAvailable => _probe.IsSupported && _workerSpec is not null && Volatile.Read(ref _disposed) == 0;
    public string BackendName => _probe.BackendName;
    public string? UnavailableReason => IsAvailable ? null : (Volatile.Read(ref _disposed) != 0 ? "Server thumbnail service disposed." : _probe.Detail);
    public SandboxProbeResult ProbeResult => _probe;
    public int WorkerSpawnCount => Volatile.Read(ref _workerSpawnCount);
    public int SingleWorkerIsolationCount => Volatile.Read(ref _singleWorkerIsolationCount);

    public async Task<ServerThumbnailResult> GenerateThumbnailAsync(
        string fullPath,
        int bucketSize,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(fullPath));
        }

        if (!IsAvailable)
        {
            return new ServerThumbnailResult(
                ServerThumbnailStatus.Unavailable,
                0,
                0,
                [],
                0,
                0,
                _probe.Detail);
        }

        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException($"File not found: '{fullPath}'.", fullPath);
        }

        var clampedBucket = Math.Clamp(bucketSize, _options.MinBucketSize, _options.MaxBucketSize);
        var fileSize = fileInfo.Length;
        var mtimeTicks = fileInfo.LastWriteTimeUtc.Ticks;
        var fileName = fileInfo.Name;
        var trust = UntrustedFileDetector.Evaluate(fullPath, fileName);

        await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return new ServerThumbnailResult(ServerThumbnailStatus.Unavailable, 0, 0, [], fileSize, mtimeTicks, "Server thumbnail service disposed.");
            }

            if (trust.IsolateSingleWorker)
            {
                Interlocked.Increment(ref _singleWorkerIsolationCount);
                return await DecodeInSingleWorkerAsync(fullPath, fileName, fileSize, mtimeTicks, clampedBucket, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await DecodeInPooledWorkerAsync(fullPath, fileName, fileSize, mtimeTicks, clampedBucket, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private async Task<ServerThumbnailResult> DecodeInSingleWorkerAsync(
        string fullPath,
        string fileName,
        long fileSize,
        long mtimeTicks,
        int bucketSize,
        CancellationToken cancellationToken)
    {
        WorkerSession? session = null;
        try
        {
            session = new WorkerSession(_launcher, _workerSpec!);
            Interlocked.Increment(ref _workerSpawnCount);
            await session.WaitForReadyAsync(cancellationToken).ConfigureAwait(false);

            return await DecodeWithSessionAsync(session, fullPath, fileName, fileSize, mtimeTicks, bucketSize, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException and not UnauthorizedAccessException and not ArgumentException)
        {
            Logger.Warn($"Server single-worker thumbnail decode failed for '{fullPath}': {ex.Message}");
            return new ServerThumbnailResult(ServerThumbnailStatus.Failed, 0, 0, [], fileSize, mtimeTicks, ex.Message);
        }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task<ServerThumbnailResult> DecodeInPooledWorkerAsync(
        string fullPath,
        string fileName,
        long fileSize,
        long mtimeTicks,
        int bucketSize,
        CancellationToken cancellationToken)
    {
        PooledWorker? worker = null;
        while (_pool.TryTake(out var candidate))
        {
            if (IsExpired(candidate))
            {
                try { await candidate.Session.DisposeAsync().ConfigureAwait(false); } catch { }
                continue;
            }
            worker = candidate;
            break;
        }

        try
        {
            if (worker is null)
            {
                var session = new WorkerSession(_launcher, _workerSpec!);
                Interlocked.Increment(ref _workerSpawnCount);
                await session.WaitForReadyAsync(cancellationToken).ConfigureAwait(false);
                worker = new PooledWorker(session);
            }

            var result = await DecodeWithSessionAsync(worker.Session, fullPath, fileName, fileSize, mtimeTicks, bucketSize, cancellationToken)
                .ConfigureAwait(false);
            worker.ItemsProcessed++;
            worker.BytesProcessed += Math.Max(result.WebpBytes.Length, 4096);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (worker is not null)
            {
                try { await worker.Session.DisposeAsync().ConfigureAwait(false); } catch { }
                worker = null;
            }
            throw;
        }
        catch (Exception ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException and not UnauthorizedAccessException and not ArgumentException)
        {
            Logger.Warn($"Server pooled thumbnail decode failed for '{fullPath}': {ex.Message}");
            if (worker is not null)
            {
                try { await worker.Session.DisposeAsync().ConfigureAwait(false); } catch { }
                worker = null;
            }
            return new ServerThumbnailResult(ServerThumbnailStatus.Failed, 0, 0, [], fileSize, mtimeTicks, ex.Message);
        }
        finally
        {
            if (worker is not null)
            {
                if (Volatile.Read(ref _disposed) != 0 || IsExpired(worker))
                {
                    try { await worker.Session.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                else
                {
                    _pool.Add(worker);
                }
            }
        }
    }

    private bool IsExpired(PooledWorker worker) =>
        worker.Session.HasExited ||
        worker.ItemsProcessed >= _options.RecycleAfterItems ||
        worker.BytesProcessed >= _options.RecycleAfterBytes;

    private async Task<ServerThumbnailResult> DecodeWithSessionAsync(
        WorkerSession session,
        string fullPath,
        string fileName,
        long fileSize,
        long mtimeTicks,
        int bucketSize,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        linked.CancelAfter(_options.RequestTimeout ?? TimeSpan.FromSeconds(15));

        IFileByteSource? rawSource = null;
        IFileByteSource? cachedSource = null;
        ulong? openedFileId = null;

        try
        {
            rawSource = new LocalFileByteSource(fullPath);
            cachedSource = new BlockCachedByteSource(rawSource, maxBlocks: 16);
            openedFileId = await session.OpenFileAsync(cachedSource, fileName, string.Empty, linked.Token)
                .ConfigureAwait(false);

            var reply = await session.GenerateThumbnailAsync(
                openedFileId.Value,
                fileName,
                fileSize,
                bucketSize,
                encodeWebp: true,
                cancellationToken: linked.Token).ConfigureAwait(false);

            if (!reply.Supported || reply.ImageBytes.IsEmpty)
            {
                return new ServerThumbnailResult(
                    ServerThumbnailStatus.Unsupported,
                    0,
                    0,
                    [],
                    fileSize,
                    mtimeTicks);
            }

            return new ServerThumbnailResult(
                ServerThumbnailStatus.Ok,
                reply.Width,
                reply.Height,
                reply.ImageBytes.ToByteArray(),
                fileSize,
                mtimeTicks);
        }
        finally
        {
            if (openedFileId.HasValue)
            {
                try { await session.CloseFileAsync(openedFileId.Value, disposeSource: true).ConfigureAwait(false); } catch { }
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
        while (_pool.TryTake(out var worker))
        {
            try { await worker.Session.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _concurrencyGate.Dispose();
        _disposeCts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
