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

namespace CrabCommander.Common;

/// <summary>
/// Debounced <see cref="FileSystemWatcher"/> wrapper for local directories.
/// Coalesces bursty filesystem events over a configurable trailing-edge debounce window
/// with a max-wait ceiling so sustained write bursts still trigger periodic refreshes,
/// recovers from watcher buffer overflows, and degrades gracefully without throwing on
/// <c>inotify</c> exhaustion, permission errors, or missing directories.
/// </summary>
public sealed class LocalDirectoryWatcher : IDirectoryWatcher
{
    public static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan DefaultMaxWaitInterval = TimeSpan.FromMilliseconds(1500);
    public const int WindowsInternalBufferSize = 65536;

    private const NotifyFilters WatchedFilters =
        NotifyFilters.FileName
        | NotifyFilters.DirectoryName
        | NotifyFilters.LastWrite
        | NotifyFilters.Size
        | NotifyFilters.Attributes;

    private readonly object _sync = new();
    private readonly object _restartSync = new();
    private readonly TimeSpan _debounceInterval;
    private readonly TimeSpan _maxWaitInterval;
    private readonly TimeProvider _timeProvider;
    private readonly int? _internalBufferSize;
    private readonly ILogger _logger;
    private readonly Func<string, FileSystemWatcher>? _watcherFactory;
    private readonly Func<string, bool> _directoryExists;

    private FileSystemWatcher? _watcher;
    private ITimer? _debounceTimer;
    private long? _firstPendingTimestamp;
    private bool _maxWaitReached;
    private bool _hasPendingEvent;
    private bool _pendingOverflow;
    private bool _isActive;
    private int _disposed;

    public LocalDirectoryWatcher(
        string directoryPath,
        TimeSpan? debounceInterval = null,
        TimeProvider? timeProvider = null,
        int? internalBufferSize = null,
        ILogger? logger = null,
        TimeSpan? maxWaitInterval = null)
        : this(
            directoryPath,
            debounceInterval,
            timeProvider,
            internalBufferSize,
            logger,
            watcherFactory: null,
            directoryExists: null,
            maxWaitInterval: maxWaitInterval)
    {
    }

    internal LocalDirectoryWatcher(
        string directoryPath,
        TimeSpan? debounceInterval,
        TimeProvider? timeProvider,
        int? internalBufferSize,
        ILogger? logger,
        Func<string, FileSystemWatcher>? watcherFactory,
        Func<string, bool>? directoryExists = null,
        TimeSpan? maxWaitInterval = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        var interval = debounceInterval ?? DefaultDebounceInterval;
        if (interval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceInterval), interval, "Debounce interval cannot be negative.");
        }

        var maxWait = maxWaitInterval ?? DefaultMaxWaitInterval;
        if (maxWait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWaitInterval), maxWait, "Max wait interval cannot be negative.");
        }

        WatchedPath = directoryPath;
        _debounceInterval = interval;
        _maxWaitInterval = maxWait;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _internalBufferSize = ResolveInternalBufferSize(internalBufferSize, OperatingSystem.IsWindows());
        _logger = logger ?? LoggerFactory.CreateLogger();
        _watcherFactory = watcherFactory;
        _directoryExists = directoryExists ?? System.IO.Directory.Exists;

        _debounceTimer = _timeProvider.CreateTimer(
            OnDebounceTimerTick,
            state: null,
            dueTime: Timeout.InfiniteTimeSpan,
            period: Timeout.InfiniteTimeSpan);

        TryStartWatcher();
    }

    internal int? EffectiveInternalBufferSize => _internalBufferSize;

    internal static int? ResolveInternalBufferSize(int? requestedBufferSize, bool isWindows)
    {
        if (requestedBufferSize is int explicitSize && explicitSize > 0)
        {
            return explicitSize;
        }

        return isWindows ? WindowsInternalBufferSize : null;
    }

    public string WatchedPath { get; }

    public bool IsActive
    {
        get
        {
            lock (_sync)
            {
                return _isActive && _disposed == 0;
            }
        }
    }

    public event EventHandler<DirectoryChangedEventArgs>? DirectoryChanged;

    private void TryStartWatcher()
    {
        (FileSystemWatcher? First, FileSystemWatcher? Second) toDispose;
        lock (_restartSync)
        {
            toDispose = TryStartWatcherCore();
        }

        DisposeRawWatchers(toDispose, deferredSource: null);
    }

    private (FileSystemWatcher? First, FileSystemWatcher? Second) TryStartWatcherCore()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return (null, null);
        }

        FileSystemWatcher? candidate = null;
        try
        {
            candidate = _watcherFactory is not null
                ? _watcherFactory(WatchedPath)
                : new FileSystemWatcher(WatchedPath);

            candidate.IncludeSubdirectories = false;
            candidate.NotifyFilter = WatchedFilters;
            if (_internalBufferSize is int bufferSize && bufferSize > 0)
            {
                candidate.InternalBufferSize = bufferSize;
            }

            candidate.Created += OnFileSystemEvent;
            candidate.Deleted += OnFileSystemEvent;
            candidate.Changed += OnFileSystemEvent;
            candidate.Renamed += OnRenamedEvent;
            candidate.Error += OnWatcherError;
            candidate.EnableRaisingEvents = true;

            FileSystemWatcher? previous = null;
            var keepCandidate = false;
            lock (_sync)
            {
                if (_disposed == 0)
                {
                    previous = _watcher;
                    _watcher = candidate;
                    _isActive = true;
                    keepCandidate = true;
                }
            }

            if (!keepCandidate)
            {
                return (candidate, null);
            }

            return (previous, null);
        }
        catch (Exception ex) when (IsGracefulWatcherException(ex))
        {
            FileSystemWatcher? stale;
            lock (_sync)
            {
                stale = _watcher;
                _watcher = null;
                _isActive = false;
            }

            _logger.Warn($"Directory watcher unavailable for '{WatchedPath}': {ex.Message}");
            return (candidate, stale);
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e) =>
        ScheduleChange(fromOverflow: false);

    private void OnRenamedEvent(object sender, RenamedEventArgs e) =>
        ScheduleChange(fromOverflow: false);

    private void OnWatcherError(object sender, ErrorEventArgs e) =>
        HandleWatcherError(e.GetException(), sender as FileSystemWatcher);

    internal void SimulateChange() => ScheduleChange(fromOverflow: false);

    internal void HandleWatcherError(Exception? exception, FileSystemWatcher? sourceWatcher = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        (FileSystemWatcher? First, FileSystemWatcher? Second) toDispose = (null, null);
        lock (_restartSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            bool needsRestart;
            FileSystemWatcher? current;
            lock (_sync)
            {
                if (_disposed != 0)
                {
                    return;
                }

                current = _watcher;
                if (sourceWatcher is not null && !ReferenceEquals(sourceWatcher, current))
                {
                    return;
                }

                needsRestart = exception is InternalBufferOverflowException || current is null;
                if (!needsRestart && current is not null)
                {
                    try
                    {
                        needsRestart = !current.EnableRaisingEvents;
                    }
                    catch (Exception ex) when (IsGracefulWatcherException(ex))
                    {
                        needsRestart = true;
                    }
                }
            }

            _logger.Warn(
                $"Directory watcher error for '{WatchedPath}' ({exception?.GetType().Name ?? "unknown"}): " +
                $"{exception?.Message ?? "no details"}; scheduling full refresh.");

            ScheduleChange(fromOverflow: true);

            if (!needsRestart)
            {
                return;
            }

            bool exists;
            try
            {
                exists = _directoryExists(WatchedPath);
            }
            catch (Exception ex) when (IsGracefulWatcherException(ex))
            {
                exists = false;
            }

            if (!exists)
            {
                FileSystemWatcher? old;
                lock (_sync)
                {
                    old = _watcher;
                    _watcher = null;
                    _isActive = false;
                }

                toDispose = (old, null);
            }
            else
            {
                toDispose = TryStartWatcherCore();
            }
        }

        DisposeRawWatchers(toDispose, deferredSource: sourceWatcher);
    }

    private void ScheduleChange(bool fromOverflow)
    {
        lock (_sync)
        {
            if (_disposed != 0 || _debounceTimer is null)
            {
                return;
            }

            var now = _timeProvider.GetTimestamp();
            if (!_hasPendingEvent)
            {
                _hasPendingEvent = true;
                _firstPendingTimestamp = now;
                _maxWaitReached = false;
            }

            _pendingOverflow |= fromOverflow;

            if (_maxWaitReached)
            {
                return;
            }

            var firstTimestamp = _firstPendingTimestamp ?? now;
            var elapsed = _timeProvider.GetElapsedTime(firstTimestamp, now);
            var remainingMaxWait = _maxWaitInterval - elapsed;
            TimeSpan dueTime;
            if (remainingMaxWait <= TimeSpan.Zero)
            {
                dueTime = TimeSpan.Zero;
                _maxWaitReached = true;
            }
            else
            {
                dueTime = _debounceInterval <= remainingMaxWait
                    ? _debounceInterval
                    : remainingMaxWait;
            }

            try
            {
                _debounceTimer.Change(dueTime, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void OnDebounceTimerTick(object? state)
    {
        bool fromOverflow;
        lock (_sync)
        {
            if (_disposed != 0 || !_hasPendingEvent)
            {
                return;
            }

            fromOverflow = _pendingOverflow;
            _pendingOverflow = false;
            _hasPendingEvent = false;
            _firstPendingTimestamp = null;
            _maxWaitReached = false;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            DirectoryChanged?.Invoke(this, new DirectoryChangedEventArgs(WatchedPath, fromOverflow));
        }
        catch (Exception ex)
        {
            _logger.Error($"Directory watcher callback failed for '{WatchedPath}': {ex.Message}");
        }
    }

    private void DisposeRawWatchers(
        (FileSystemWatcher? First, FileSystemWatcher? Second) watchers,
        FileSystemWatcher? deferredSource)
    {
        DisposeOneRawWatcher(watchers.First, deferredSource);
        if (watchers.Second is not null && !ReferenceEquals(watchers.Second, watchers.First))
        {
            DisposeOneRawWatcher(watchers.Second, deferredSource);
        }
    }

    private void DisposeOneRawWatcher(FileSystemWatcher? watcher, FileSystemWatcher? deferredSource)
    {
        if (watcher is null)
        {
            return;
        }

        DetachRawWatcherEvents(watcher);
        if (deferredSource is not null && ReferenceEquals(watcher, deferredSource))
        {
            _ = Task.Run(() => DisposeRawWatcher(watcher));
        }
        else
        {
            DisposeRawWatcher(watcher);
        }
    }

    private void DetachRawWatcherEvents(FileSystemWatcher watcher)
    {
        watcher.Created -= OnFileSystemEvent;
        watcher.Deleted -= OnFileSystemEvent;
        watcher.Changed -= OnFileSystemEvent;
        watcher.Renamed -= OnRenamedEvent;
        watcher.Error -= OnWatcherError;
    }

    private void DisposeRawWatcher(FileSystemWatcher watcher)
    {
        DetachRawWatcherEvents(watcher);

        try
        {
            watcher.EnableRaisingEvents = false;
        }
        catch (Exception ex) when (IsGracefulWatcherException(ex))
        {
        }

        try
        {
            watcher.Dispose();
        }
        catch (Exception ex) when (IsGracefulWatcherException(ex))
        {
        }
    }

    private static bool IsGracefulWatcherException(Exception ex) =>
        ex is IOException
            or UnauthorizedAccessException
            or DirectoryNotFoundException
            or ArgumentException
            or NotSupportedException
            or PlatformNotSupportedException
            or ObjectDisposedException;

    public void Dispose()
    {
        FileSystemWatcher? watcher;
        ITimer? timer;
        lock (_sync)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _hasPendingEvent = false;
            _pendingOverflow = false;
            _firstPendingTimestamp = null;
            _maxWaitReached = false;
            _isActive = false;
            watcher = _watcher;
            _watcher = null;
            timer = _debounceTimer;
            _debounceTimer = null;
        }

        if (timer is not null)
        {
            try
            {
                timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                timer.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (watcher is not null)
        {
            DisposeRawWatcher(watcher);
        }
    }
}
