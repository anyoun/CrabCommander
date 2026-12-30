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
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

public sealed class LocalDirectoryWatcherTests : IDisposable
{
    private readonly string _tempDir;

    public LocalDirectoryWatcherTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cc-dirwatch-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_tempDir))
            {
                System.IO.Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void CommonAssembly_HasNoAvaloniaDependency()
    {
        var refs = typeof(LocalDirectoryWatcher).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(refs, r => r.Name is not null && r.Name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Debounce_CoalescesBurstyEventsIntoSingleNotification()
    {
        var time = new ManualTimeProvider();
        var notifications = new List<DirectoryChangedEventArgs>();

        using var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time);
        watcher.DirectoryChanged += (_, e) => notifications.Add(e);

        Assert.True(watcher.IsActive);

        // Burst of changes spaced < 250ms apart should reset the trailing debounce window.
        watcher.SimulateChange();
        time.Advance(TimeSpan.FromMilliseconds(150));
        Assert.Empty(notifications);

        watcher.SimulateChange();
        time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Empty(notifications);

        watcher.SimulateChange();
        time.Advance(TimeSpan.FromMilliseconds(249));
        Assert.Empty(notifications);

        time.Advance(TimeSpan.FromMilliseconds(1));
        var eventArgs = Assert.Single(notifications);
        Assert.Equal(_tempDir, eventArgs.DirectoryPath);
        Assert.False(eventArgs.FromOverflow);

        // Subsequent isolated change triggers another single notification.
        watcher.SimulateChange();
        time.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Equal(2, notifications.Count);
    }

    [Fact]
    public void Debounce_MaxWaitCeiling_EmitsPeriodicNotificationsDuringSustainedBurst()
    {
        var time = new ManualTimeProvider();
        var notificationTimes = new List<TimeSpan>();

        using var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time,
            maxWaitInterval: TimeSpan.FromMilliseconds(1500));
        watcher.DirectoryChanged += (_, _) => notificationTimes.Add(time.Elapsed);

        // Sustained events every 100ms for 1400ms must not emit yet.
        watcher.SimulateChange(); // t = 0
        for (var i = 1; i <= 14; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            Assert.Empty(notificationTimes);
            watcher.SimulateChange();
        }

        // At t = 1500ms, the 1.5s max-wait ceiling forces the first notification.
        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Single(notificationTimes);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), notificationTimes[0]);

        // Continue the sustained burst starting at t = 1600ms; second notification fires at t = 3100ms.
        time.Advance(TimeSpan.FromMilliseconds(100)); // t = 1600
        watcher.SimulateChange();
        for (var i = 1; i <= 14; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            Assert.Single(notificationTimes);
            watcher.SimulateChange();
        }

        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(2, notificationTimes.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(3100), notificationTimes[1]);

        // A trailing isolated change after the burst still uses the 250ms trailing debounce.
        time.Advance(TimeSpan.FromMilliseconds(100)); // t = 3200
        watcher.SimulateChange();
        time.Advance(TimeSpan.FromMilliseconds(249));
        Assert.Equal(2, notificationTimes.Count);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, notificationTimes.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(3450), notificationTimes[2]);
    }

    [Fact]
    public void Debounce_MaxWaitCeiling_ZeroRemainingDoesNotStarveOrDropOverflow_AndRejectsNegative()
    {
        var time = new ManualTimeProvider();
        var notifications = new List<DirectoryChangedEventArgs>();

        using var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time,
            maxWaitInterval: TimeSpan.FromMilliseconds(1500));
        watcher.DirectoryChanged += (_, e) => notifications.Add(e);

        // First burst up to t = 1400ms (14 * 100ms).
        watcher.SimulateChange(); // t = 0
        for (var i = 0; i < 14; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            watcher.SimulateChange();
        }

        // Advance clock to t = 1500ms without firing due timers yet, simulating a tight burst
        // arriving right as the max-wait deadline elapses before the threadpool runs the tick.
        time.AdvanceClockOnly(TimeSpan.FromMilliseconds(100));
        watcher.SimulateChange(); // sets _maxWaitReached = true, arms dueTime = 0
        watcher.HandleWatcherError(new InternalBufferOverflowException("overflow during burst")); // hits _maxWaitReached early return while preserving _pendingOverflow
        watcher.SimulateChange(); // also hits _maxWaitReached early return
        Assert.Empty(notifications);

        time.FireDueTimers();
        var eventArgs = Assert.Single(notifications);
        Assert.True(eventArgs.FromOverflow);

        // Negative maxWaitInterval is rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() => new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time,
            maxWaitInterval: TimeSpan.FromMilliseconds(-1)));
    }

    [Fact]
    public void ResolveInternalBufferSize_Uses64KbOnWindows_AndPreservesExplicitOverride()
    {
        Assert.Equal(65536, LocalDirectoryWatcher.WindowsInternalBufferSize);
        Assert.Equal(65536, LocalDirectoryWatcher.ResolveInternalBufferSize(null, isWindows: true));
        Assert.Null(LocalDirectoryWatcher.ResolveInternalBufferSize(null, isWindows: false));
        Assert.Equal(16384, LocalDirectoryWatcher.ResolveInternalBufferSize(16384, isWindows: true));
        Assert.Equal(16384, LocalDirectoryWatcher.ResolveInternalBufferSize(16384, isWindows: false));
        Assert.Equal(65536, LocalDirectoryWatcher.ResolveInternalBufferSize(0, isWindows: true));
        Assert.Null(LocalDirectoryWatcher.ResolveInternalBufferSize(0, isWindows: false));

        FileSystemWatcher? defaultRaw = null;
        using var defaultWatcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: new ManualTimeProvider(),
            internalBufferSize: null,
            logger: new RecordingLogger(),
            watcherFactory: path =>
            {
                defaultRaw = new FileSystemWatcher(path);
                return defaultRaw;
            });
        Assert.Equal(OperatingSystem.IsWindows() ? 65536 : null, defaultWatcher.EffectiveInternalBufferSize);
        Assert.NotNull(defaultRaw);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(65536, defaultRaw!.InternalBufferSize);
        }

        FileSystemWatcher? explicitRaw = null;
        using var explicitWatcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: new ManualTimeProvider(),
            internalBufferSize: 32768,
            logger: new RecordingLogger(),
            watcherFactory: path =>
            {
                explicitRaw = new FileSystemWatcher(path);
                return explicitRaw;
            });
        Assert.Equal(32768, explicitWatcher.EffectiveInternalBufferSize);
        Assert.NotNull(explicitRaw);
        Assert.Equal(32768, explicitRaw!.InternalBufferSize);
    }

    [Fact]
    public void HandleWatcherError_BufferOverflow_EmitsSingleOverflowNotificationAndRecovers()
    {
        var time = new ManualTimeProvider();
        var factoryCalls = 0;
        var notifications = new List<DirectoryChangedEventArgs>();

        using var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time,
            internalBufferSize: null,
            logger: new RecordingLogger(),
            watcherFactory: path =>
            {
                factoryCalls++;
                return new FileSystemWatcher(path);
            });
        watcher.DirectoryChanged += (_, e) => notifications.Add(e);

        Assert.Equal(1, factoryCalls);
        Assert.True(watcher.IsActive);

        // Mix a normal event and a buffer overflow error within the debounce window.
        watcher.SimulateChange();
        watcher.HandleWatcherError(new InternalBufferOverflowException("Too many changes."));
        watcher.SimulateChange();

        Assert.Equal(2, factoryCalls);
        Assert.True(watcher.IsActive);

        time.Advance(TimeSpan.FromMilliseconds(250));
        var eventArgs = Assert.Single(notifications);
        Assert.True(eventArgs.FromOverflow);
    }

    [Fact]
    public void HandleWatcherError_WhenDirectoryDeleted_DeactivatesGracefully()
    {
        var time = new ManualTimeProvider();
        var logger = new RecordingLogger();
        var exists = true;
        var notifications = new List<DirectoryChangedEventArgs>();

        using var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time,
            internalBufferSize: null,
            logger: logger,
            watcherFactory: path => new FileSystemWatcher(path),
            directoryExists: _ => exists);
        watcher.DirectoryChanged += (_, e) => notifications.Add(e);

        Assert.True(watcher.IsActive);
        exists = false;

        watcher.HandleWatcherError(new InternalBufferOverflowException("dir gone"));
        Assert.False(watcher.IsActive);

        time.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Single(notifications);
        Assert.True(notifications[0].FromOverflow);
    }

    [Fact]
    public async Task HandleWatcherError_RestartFailure_DisposesStaleWatcherAndReportsInactive()
    {
        var time = new ManualTimeProvider();
        var logger = new RecordingLogger();
        var created = new List<TrackingFileSystemWatcher>();
        var callCount = 0;

        using var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time,
            internalBufferSize: null,
            logger: logger,
            watcherFactory: path =>
            {
                if (++callCount == 1)
                {
                    var w = new TrackingFileSystemWatcher(path);
                    created.Add(w);
                    return w;
                }

                throw new IOException("inotify exhausted during restart");
            },
            directoryExists: _ => true);

        var notifications = new List<DirectoryChangedEventArgs>();
        watcher.DirectoryChanged += (_, e) => notifications.Add(e);

        Assert.True(watcher.IsActive);
        var original = Assert.Single(created);
        Assert.False(original.WasDisposed);

        watcher.HandleWatcherError(new InternalBufferOverflowException("overflow"), original);

        Assert.False(watcher.IsActive);
        await WaitUntilDisposedAsync(original);
        Assert.Equal(2, callCount);
        Assert.Contains(logger.Warnings, m => m.Contains("inotify exhausted", StringComparison.Ordinal));
        var warningCountAfterFailure = logger.Warnings.Count;

        time.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Single(notifications);
        Assert.True(notifications[0].FromOverflow);

        // A second queued error from the same disposed original watcher while _watcher is null
        // must be rejected as stale (no extra factory call, warning, or overflow notification).
        watcher.HandleWatcherError(new InternalBufferOverflowException("stale-second-error"), original);
        time.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Equal(2, callCount);
        Assert.Equal(warningCountAfterFailure, logger.Warnings.Count);
        Assert.Single(notifications);
    }

    [Fact]
    public async Task HandleWatcherError_DisposesSourceWatcherAsynchronouslyOutsideRestartSync()
    {
        var time = new ManualTimeProvider();
        var logger = new RecordingLogger();
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callerThreadId = 0;
        var disposeThreadId = 0;
        TrackingFileSystemWatcher? original = null;

        using var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time,
            internalBufferSize: null,
            logger: logger,
            watcherFactory: path =>
            {
                original = new TrackingFileSystemWatcher(path, () =>
                {
                    disposeThreadId = Environment.CurrentManagedThreadId;
                    disposeStarted.TrySetResult();
                    releaseDispose.Task.Wait(TimeSpan.FromSeconds(5));
                });
                return original;
            },
            directoryExists: _ => false);

        Assert.NotNull(original);
        callerThreadId = Environment.CurrentManagedThreadId;

        // Must return immediately without blocking on sourceWatcher.Dispose().
        watcher.HandleWatcherError(new InternalBufferOverflowException("dir gone"), original);
        Assert.False(watcher.IsActive);

        await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(callerThreadId, disposeThreadId);

        releaseDispose.TrySetResult();
        await WaitUntilDisposedAsync(original!);
    }

    private static async Task WaitUntilDisposedAsync(TrackingFileSystemWatcher watcher, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!watcher.WasDisposed)
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("TrackingFileSystemWatcher was not disposed within timeout.");
            }
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task HandleWatcherError_ConcurrentErrors_SerializeRestartsAndIgnoreStaleSource()
    {
        var time = new ManualTimeProvider();
        var logger = new RecordingLogger();
        var callCount = 0;
        var inFactory = 0;
        var maxConcurrentFactoryCalls = 0;
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TrackingFileSystemWatcher? firstWatcher = null;
        TrackingFileSystemWatcher? secondWatcher = null;

        using var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time,
            internalBufferSize: null,
            logger: logger,
            watcherFactory: path =>
            {
                var concurrent = Interlocked.Increment(ref inFactory);
                try
                {
                    int observed;
                    do
                    {
                        observed = Volatile.Read(ref maxConcurrentFactoryCalls);
                    }
                    while (concurrent > observed
                        && Interlocked.CompareExchange(ref maxConcurrentFactoryCalls, concurrent, observed) != observed);

                    var n = Interlocked.Increment(ref callCount);
                    if (n == 1)
                    {
                        firstWatcher = new TrackingFileSystemWatcher(path);
                        return firstWatcher;
                    }

                    if (n == 2)
                    {
                        secondStarted.TrySetResult();
                        releaseSecond.Task.Wait(TimeSpan.FromSeconds(5));
                        secondWatcher = new TrackingFileSystemWatcher(path);
                        return secondWatcher;
                    }

                    throw new IOException("unexpected third restart from stale watcher");
                }
                finally
                {
                    Interlocked.Decrement(ref inFactory);
                }
            },
            directoryExists: _ => true);

        Assert.NotNull(firstWatcher);

        var t1 = Task.Run(() => watcher.HandleWatcherError(new InternalBufferOverflowException("overflow-1"), firstWatcher));
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second concurrent error from the same stale firstWatcher waits on _restartSync and
        // must see secondWatcher already installed once t1 completes, without running a 3rd restart.
        var t2 = Task.Run(() => watcher.HandleWatcherError(new InternalBufferOverflowException("overflow-2"), firstWatcher));
        await Task.Delay(50);
        releaseSecond.TrySetResult();

        await Task.WhenAll(t1, t2);

        Assert.Equal(1, maxConcurrentFactoryCalls);
        Assert.Equal(2, callCount);
        Assert.True(watcher.IsActive);
        await WaitUntilDisposedAsync(firstWatcher!);
        Assert.NotNull(secondWatcher);
        Assert.False(secondWatcher!.WasDisposed);
    }

    private sealed class TrackingFileSystemWatcher(string path, Action? onDispose = null) : FileSystemWatcher(path)
    {
        private int _wasDisposed;
        public bool WasDisposed => Volatile.Read(ref _wasDisposed) != 0;

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _wasDisposed, 1) == 0)
            {
                onDispose?.Invoke();
            }
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData("io")]
    [InlineData("unauth")]
    [InlineData("missing")]
    public void Constructor_DegradesGracefully_OnStartFailure(string failureKind)
    {
        var logger = new RecordingLogger();
        using var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: new ManualTimeProvider(),
            internalBufferSize: null,
            logger: logger,
            watcherFactory: _ => failureKind switch
            {
                "io" => throw new IOException("The configured user limit (128) on the number of inotify instances has been reached."),
                "unauth" => throw new UnauthorizedAccessException("Access denied"),
                _ => throw new DirectoryNotFoundException("Missing directory"),
            });

        Assert.False(watcher.IsActive);
        Assert.Contains(logger.Warnings, m => !string.IsNullOrWhiteSpace(m));
    }

    [Fact]
    public void Dispose_IsIdempotent_AndSuppressesPendingNotification()
    {
        var time = new ManualTimeProvider();
        var count = 0;
        var watcher = new LocalDirectoryWatcher(
            _tempDir,
            debounceInterval: TimeSpan.FromMilliseconds(250),
            timeProvider: time);
        watcher.DirectoryChanged += (_, _) => count++;

        watcher.SimulateChange();
        watcher.Dispose();
        watcher.Dispose();

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, count);
        Assert.False(watcher.IsActive);
    }

    [Fact]
    public async Task RealFileSystem_DetectsCreateRenameDelete_AndIgnoresSubdirectoryChanges()
    {
        var subDir = Path.Combine(_tempDir, "nested");
        System.IO.Directory.CreateDirectory(subDir);

        var notifications = new ConcurrentQueue<DirectoryChangedEventArgs>();
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var watcher = new LocalDirectoryWatcher(_tempDir, debounceInterval: TimeSpan.FromMilliseconds(120));
        if (!watcher.IsActive)
        {
            return;
        }

        watcher.DirectoryChanged += (_, e) =>
        {
            notifications.Enqueue(e);
            signal.TrySetResult();
        };

        // Direct child burst should coalesce into a notification.
        var fileA = Path.Combine(_tempDir, "a.txt");
        var fileB = Path.Combine(_tempDir, "b.txt");
        await File.WriteAllTextAsync(fileA, "one");
        await File.WriteAllTextAsync(fileB, "two");
        await File.AppendAllTextAsync(fileA, " more");
        await signal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotEmpty(notifications);
        Assert.All(notifications, e => Assert.Equal(_tempDir, e.DirectoryPath));

        // Drain any trailing event before testing nested subdirectory exclusion.
        await Task.Delay(250);
        while (notifications.TryDequeue(out _)) { }

        await File.WriteAllTextAsync(Path.Combine(subDir, "deep.txt"), "nested");
        await Task.Delay(350);
        Assert.Empty(notifications);
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message) { }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private long _nowTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => CurrentTicks;

        public TimeSpan Elapsed => TimeSpan.FromTicks(CurrentTicks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime);
            lock (_lock)
            {
                _timers.Add(timer);
            }
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            AdvanceClockOnly(delta);
            FireDueTimers();
        }

        public void AdvanceClockOnly(TimeSpan delta)
        {
            lock (_lock)
            {
                _nowTicks += delta.Ticks;
            }
        }

        public void FireDueTimers()
        {
            long targetTicks;
            lock (_lock)
            {
                targetTicks = _nowTicks;
            }

            while (true)
            {
                ManualTimer? due = null;
                lock (_lock)
                {
                    foreach (var timer in _timers)
                    {
                        if (timer.TryClaimDue(targetTicks))
                        {
                            due = timer;
                            break;
                        }
                    }
                }

                if (due is null)
                {
                    break;
                }

                due.Fire();
            }
        }

        private long CurrentTicks
        {
            get
            {
                lock (_lock)
                {
                    return _nowTicks;
                }
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private readonly object _stateLock = new();
            private long? _dueTicks;
            private bool _disposed;

            public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Change(dueTime, Timeout.InfiniteTimeSpan);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    _dueTicks = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : _owner.CurrentTicks + dueTime.Ticks;
                    return true;
                }
            }

            public bool TryClaimDue(long nowTicks)
            {
                lock (_stateLock)
                {
                    if (_disposed || _dueTicks is not long due || due > nowTicks)
                    {
                        return false;
                    }

                    _dueTicks = null;
                    return true;
                }
            }

            public void Fire() => _callback(_state);

            public void Dispose()
            {
                lock (_stateLock)
                {
                    _disposed = true;
                    _dueTicks = null;
                }
                _owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}

[Collection(HeadlessAvaloniaCollection.Name)]
public sealed class LiveFolderAutoRefreshTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _rootDir;
    private readonly string _subDir;
    private readonly string _otherDir;

    public LiveFolderAutoRefreshTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _rootDir = Path.Combine(Path.GetTempPath(), $"cc-autorefresh-{Guid.NewGuid():N}");
        _subDir = Path.Combine(_rootDir, "sub");
        _otherDir = Path.Combine(_rootDir, "other");
        System.IO.Directory.CreateDirectory(_subDir);
        System.IO.Directory.CreateDirectory(_otherDir);

        for (var i = 0; i < 80; i++)
        {
            File.WriteAllText(Path.Combine(_subDir, $"file-{i:D2}.txt"), $"content-{i}");
        }
        File.WriteAllText(Path.Combine(_otherDir, "other.txt"), "other");
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_rootDir))
            {
                System.IO.Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task LocalAutoRefresh_PreservesScrollCursorAndMarks_WhenFileAddedExternally()
    {
        var watchers = new ConcurrentDictionary<string, FakeDirectoryWatcher>(StringComparer.Ordinal);
        var provider = new LocalFileProvider();

        await RunUiAsync(async () =>
        {
            var dialogs = new RecordingFailureDialogService();
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null, serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                watchers[p] = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);
                vm.Left.NavigateToPath(_subDir);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);

                Assert.True(watchers.TryGetValue(_subDir, out var watcher));
                Assert.False(watcher.IsDisposed);

                var filesView = view.GetVisualDescendants()
                    .OfType<CustomFilesView>()
                    .First(v => ReferenceEquals(v.DataContext, vm.Left));
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                Assert.True(filesView.TrySelectItem(vm.Left.Files[4]));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var marks = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Equal(2, vm.Left.MarkedItemCount);

                // Move cursor up with arrow key so marked multi-selection stays intact.
                view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                FlushRender();
                Assert.Equal(2, vm.Left.MarkedItemCount);
                var cursorName = vm.Left.CursorItem?.Name;
                var maxOffset = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                scroller.Offset = new Vector(0, Math.Clamp(40 * filesView.RowHeight, 100, maxOffset));
                FlushRender();
                var savedOffset = scroller.Offset.Y;
                Assert.True(savedOffset > 150);

                // Create a new file externally and trigger watcher.
                File.WriteAllText(Path.Combine(_subDir, "zz-external.txt"), "hello");
                watcher.RaiseChanged();

                await WaitUntilAsync(() => vm.Left.Files.Any(f => f.Name == "zz-external.txt") && !vm.Left.IsLoading);
                FlushRender();

                Assert.Equal(cursorName, vm.Left.CursorItem?.Name);
                Assert.Equal(marks, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(savedOffset, scroller.Offset.Y, 1);
                Assert.Empty(dialogs.ShownViewModels);
            }
            finally
            {
                view.Close();
                view.DataContext = null;
            }
        });
    }

    [Fact]
    public async Task NonLocal_InMemory_ComputerRoot_AndInlineSearch_AreNeverWatched()
    {
        var created = new ConcurrentBag<string>();
        FakeDirectoryWatcher Factory(string path)
        {
            created.Add(path);
            return new FakeDirectoryWatcher(path);
        }

        await RunUiAsync(async () =>
        {
            // 1. Remote SSH session
            using (var remote = new MainViewModel(
                new LocalFileProvider(),
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: "ssh://alice@prod:22"))
            {
                remote.Left.DirectoryWatcherFactory = Factory;
                await WaitUntilAsync(() => !remote.IsLoading && !remote.Left.IsLoading);
                remote.Left.NavigateToPath(_subDir);
                await WaitUntilAsync(() => !remote.Left.IsLoading && remote.Left.CurrentPath == _subDir);
                Assert.Null(remote.Left.ActiveWatchedPath);
            }

            // 2. InMemoryFileProvider (even if serverKey claims local)
            using (var mock = new MainViewModel(
                new InMemoryFileProvider(),
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local))
            {
                mock.Left.DirectoryWatcherFactory = Factory;
                await WaitUntilAsync(() => !mock.IsLoading && !mock.Left.IsLoading);
                mock.Left.SetListing(_subDir, []);
                Assert.Null(mock.Left.ActiveWatchedPath);
            }

            // 3. computer:// and InlineSearch on local provider
            using (var local = new MainViewModel(
                new LocalFileProvider(),
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local))
            {
                local.Left.DirectoryWatcherFactory = Factory;
                local.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);
                await WaitUntilAsync(() => !local.IsLoading && !local.Left.IsLoading);
                local.Left.NavigateToPath(_subDir);
                await WaitUntilAsync(() => !local.Left.IsLoading && local.Left.CurrentPath == _subDir && local.Left.ActiveWatchedPath == _subDir);
                Assert.Equal(_subDir, local.Left.ActiveWatchedPath);

                // Entering InlineSearch disposes the watcher immediately.
                local.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
                Assert.True(local.Left.IsInlineSearchMode);
                Assert.Null(local.Left.ActiveWatchedPath);

                // computer:// is never watched.
                await local.Left.ExitInlineSearchAsync();
                await WaitUntilAsync(() => !local.Left.IsLoading && !local.Left.IsInlineSearchMode);
                local.Left.SetListing(FileSystemPath.ComputerRootPath, []);
                Assert.True(local.Left.IsComputerRoot);
                Assert.Null(local.Left.ActiveWatchedPath);
            }
        });

        Assert.DoesNotContain(FileSystemPath.ComputerRootPath, created);
    }

    [Fact]
    public async Task AutoRefresh_SkipsWhileEditingPath_OrTransferring_OrLoading()
    {
        var listCount = 0;
        FakeDirectoryWatcher? activeWatcher = null;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CountingFileProvider(_subDir, () =>
        {
            Interlocked.Increment(ref listCount);
            return Task.CompletedTask;
        }, gate);

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                activeWatcher = new FakeDirectoryWatcher(p);
                return activeWatcher;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            Assert.NotNull(activeWatcher);
            var baseline = Volatile.Read(ref listCount);

            // Skip while IsEditingPath.
            vm.Left.BeginEditPath();
            Assert.True(vm.Left.IsEditingPath);
            activeWatcher!.RaiseChanged();
            await Task.Delay(80);
            Assert.Equal(baseline, Volatile.Read(ref listCount));
            vm.Left.CancelEditPath();

            // Defer while IsLoading, then coalesce into a single trailing refresh when loading finishes.
            provider.BlockNext = true;
            vm.Left.Refresh();
            Assert.True(vm.Left.IsLoading);
            var countDuringLoad = Volatile.Read(ref listCount);
            activeWatcher.RaiseChanged();
            activeWatcher.RaiseChanged();
            await Task.Delay(80);
            Assert.Equal(countDuringLoad, Volatile.Read(ref listCount));
            provider.BlockNext = false;
            gate.TrySetResult();
            await WaitUntilAsync(() => !vm.Left.IsLoading && Volatile.Read(ref listCount) == countDuringLoad + 1);
            await Task.Delay(40);
            Assert.Equal(countDuringLoad + 1, Volatile.Read(ref listCount));

            // Skip while IsTransferring (start a slow gated transfer).
            var transferGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.TransferGate = transferGate;
            var countBeforeTransfer = Volatile.Read(ref listCount);
            var transferTask = vm.Left.Transfer(
                vm.Right,
                TransferKind.Copy,
                _otherDir,
                TransferCollisionPolicy.Overwrite,
                [Path.Combine(_subDir, "file-00.txt")]);
            await WaitUntilAsync(() => vm.Left.IsTransferring);
            activeWatcher.RaiseChanged();
            await Task.Delay(80);
            Assert.Equal(countBeforeTransfer, Volatile.Read(ref listCount));
            transferGate.TrySetResult();
            await transferTask;
            await WaitUntilAsync(() => !vm.Left.IsTransferring);

            // Sanity: once idle, change triggers auto-refresh.
            var countWhenIdle = Volatile.Read(ref listCount);
            activeWatcher.RaiseChanged();
            await WaitUntilAsync(() => Volatile.Read(ref listCount) > countWhenIdle);
        });
    }

    [Fact]
    public async Task ExternalDirectoryDeletion_FallsBackToNearestSurvivingAncestor_WithoutModalDialog()
    {
        var deletedChild = Path.Combine(_subDir, "gone");
        System.IO.Directory.CreateDirectory(deletedChild);
        var watchers = new ConcurrentDictionary<string, FakeDirectoryWatcher>(StringComparer.Ordinal);
        var dialogs = new RecordingFailureDialogService();
        var provider = new LocalFileProvider();

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                watchers[p] = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(deletedChild);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == deletedChild && vm.Left.ActiveWatchedPath == deletedChild);

            Assert.True(watchers.TryGetValue(deletedChild, out var goneWatcher));

            // Externally delete watched directory and notify watcher.
            System.IO.Directory.Delete(deletedChild, recursive: true);
            goneWatcher.RaiseChanged();

            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir && goneWatcher.IsDisposed);
            Assert.Equal(_subDir, vm.Left.ActiveWatchedPath);
            Assert.True(goneWatcher.IsDisposed);
            Assert.Empty(dialogs.ShownViewModels);
            Assert.Equal(string.Empty, vm.Left.ErrorMessage);
        });
    }

    [Fact]
    public async Task ExternalDirectoryDeletion_FileNotFoundExceptionFromGrpc_FallsBackToNearestSurvivingAncestor()
    {
        var deletedChild = Path.Combine(_subDir, "gone-grpc");
        System.IO.Directory.CreateDirectory(deletedChild);
        var deleted = false;
        var provider = new CustomListingFileProvider(_subDir, (path, ct) =>
        {
            if (deleted && PaneTabViewModel.AreSameViewStatePath(path, deletedChild))
            {
                throw new FileNotFoundException($"Directory not found (mapped from gRPC NotFound): {path}");
            }
            return new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        var watchers = new ConcurrentDictionary<string, FakeDirectoryWatcher>(StringComparer.Ordinal);
        var dialogs = new RecordingFailureDialogService();

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                watchers[p] = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(deletedChild);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == deletedChild && vm.Left.ActiveWatchedPath == deletedChild);

            Assert.True(watchers.TryGetValue(deletedChild, out var goneWatcher));
            deleted = true;
            goneWatcher.RaiseChanged();

            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir && goneWatcher.IsDisposed);
            Assert.Empty(dialogs.ShownViewModels);
            Assert.Equal(string.Empty, vm.Left.ErrorMessage);
        });
    }

    [Fact]
    public async Task AutoRefresh_EventDuringInFlightRefresh_TriggersSingleCoalescedTrailingRefresh()
    {
        var listCount = 0;
        var gateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateArmed = false;
        var provider = new CustomListingFileProvider(_subDir, async (path, ct) =>
        {
            Interlocked.Increment(ref listCount);
            if (gateArmed && PaneTabViewModel.AreSameViewStatePath(path, _subDir))
            {
                gateArmed = false;
                gateStarted.TrySetResult();
                await gateRelease.Task.WaitAsync(ct);
            }
            return await new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        FakeDirectoryWatcher? watcher = null;

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                watcher = new FakeDirectoryWatcher(p);
                return watcher;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            var baseline = Volatile.Read(ref listCount);

            // Start a gated auto-refresh.
            gateArmed = true;
            watcher!.RaiseChanged();
            await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Write a file and emit 3 events mid-read while _autoRefreshInFlight == 1.
            var midReadFile = Path.Combine(_subDir, "zz-midread.txt");
            File.WriteAllText(midReadFile, "mid");
            watcher.RaiseChanged();
            watcher.RaiseChanged();
            watcher.RaiseChanged();
            await Task.Delay(60);
            Assert.Equal(baseline + 1, Volatile.Read(ref listCount));

            // Release the in-flight auto-refresh: exactly one coalesced trailing refresh should execute.
            gateRelease.TrySetResult();
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "zz-midread.txt"));
            await Task.Delay(80);
            Assert.Equal(baseline + 2, Volatile.Read(ref listCount));
        });
    }

    [Fact]
    public async Task AutoRefresh_PendingRefreshFlushesEvenWhenWatcherBecomesInactiveMidLoad()
    {
        var listCount = 0;
        var factoryCalls = 0;
        var gateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateArmed = false;
        var provider = new CustomListingFileProvider(_subDir, async (path, ct) =>
        {
            Interlocked.Increment(ref listCount);
            if (gateArmed && PaneTabViewModel.AreSameViewStatePath(path, _subDir))
            {
                gateArmed = false;
                gateStarted.TrySetResult();
                await gateRelease.Task.WaitAsync(ct);
            }
            return await new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        FakeDirectoryWatcher? watcher = null;

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                if (Interlocked.Increment(ref factoryCalls) >= 2)
                {
                    throw new IOException("Simulated inotify exhaustion during restart");
                }
                watcher = new FakeDirectoryWatcher(p);
                return watcher;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            var baseline = Volatile.Read(ref listCount);

            gateArmed = true;
            watcher!.RaiseChanged();
            await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Simulate a final overflow/deletion notification raised just as the watcher flips inactive mid-load.
            // Because the replacement watcher factory throws, _directoryWatcher is guaranteed null when flushing.
            var lateFile = Path.Combine(_subDir, "zz-after-inactive.txt");
            File.WriteAllText(lateFile, "late");
            watcher.RaiseChanged(fromOverflow: true);
            watcher.Deactivate();
            Assert.False(watcher.IsActive);
            Assert.False(watcher.IsDisposed);

            gateRelease.TrySetResult();
            await WaitUntilAsync(() => !vm.Left.IsLoading && Volatile.Read(ref listCount) >= baseline + 2 && vm.Left.Files.Any(f => f.Name == "zz-after-inactive.txt"));
            await Task.Delay(80);
            Assert.Equal(baseline + 2, Volatile.Read(ref listCount));
            Assert.Null(vm.Left.ActiveWatchedPath);
        });
    }

    [Fact]
    public async Task AutoRefresh_PendingDeletionMidLoad_WhenWatcherClearsAndDirectoryGone_FallsBackToAncestor()
    {
        var deletedChild = Path.Combine(_subDir, "gone-midload");
        System.IO.Directory.CreateDirectory(deletedChild);
        var gateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateArmed = false;
        var childReads = 0;
        var staleListing = await new LocalFileProvider().GetDirectoryListing(deletedChild, CancellationToken.None);
        var provider = new CustomListingFileProvider(_subDir, async (path, ct) =>
        {
            if (PaneTabViewModel.AreSameViewStatePath(path, deletedChild))
            {
                var readIndex = Interlocked.Increment(ref childReads);
                if (gateArmed)
                {
                    gateArmed = false;
                    gateStarted.TrySetResult();
                    await gateRelease.Task.WaitAsync(ct);
                    // Return the pre-delete snapshot for the in-flight load.
                    return staleListing;
                }
                if (readIndex >= 3)
                {
                    throw new DirectoryNotFoundException(path);
                }
            }
            return await new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        FakeDirectoryWatcher? deletedWatcher = null;
        var dialogs = new RecordingFailureDialogService();

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                if (p == deletedChild) deletedWatcher = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(deletedChild);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == deletedChild && vm.Left.ActiveWatchedPath == deletedChild);

            gateArmed = true;
            deletedWatcher!.RaiseChanged();
            await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Remove the directory from disk and emit the final overflow/deletion event as the watcher deactivates.
            System.IO.Directory.Delete(deletedChild, recursive: true);
            deletedWatcher.RaiseChanged(fromOverflow: true);
            deletedWatcher.Deactivate();

            gateRelease.TrySetResult();
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            Assert.Equal(_subDir, vm.Left.CurrentPath);
            Assert.Equal(_subDir, vm.Left.ActiveWatchedPath);
            Assert.Empty(dialogs.ShownViewModels);
        });
    }

    [Fact]
    public async Task UpdateDirectoryWatcher_ClearingInactiveWatcherBeforeDispatchedEvent_StillRefreshesAndFallsBack()
    {
        var deletedChild = Path.Combine(_subDir, "gone-before-dispatch");
        System.IO.Directory.CreateDirectory(deletedChild);
        FakeDirectoryWatcher? deletedWatcher = null;
        var dialogs = new RecordingFailureDialogService();

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                new LocalFileProvider(),
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                if (p == deletedChild) deletedWatcher = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(deletedChild);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == deletedChild && vm.Left.ActiveWatchedPath == deletedChild);

            // Simulate the background debounce thread raising the final overflow/deletion event
            // and the UI thread calling UpdateDirectoryWatcher() BEFORE the dispatched lambda runs.
            System.IO.Directory.Delete(deletedChild, recursive: true);
            deletedWatcher!.Deactivate();

            var raiseTask = Task.Run(() => deletedWatcher.RaiseChanged(fromOverflow: true));
            await raiseTask;
            // Synchronously clear the inactive watcher on the UI thread before Dispatcher jobs pump.
            vm.Left.UpdateDirectoryWatcher();
            Assert.Null(vm.Left.ActiveWatchedPath);

            // Even though the dispatched OnWatchedDirectoryChanged lambda sees _directoryWatcher != deletedWatcher
            // and drops itself, UpdateDirectoryWatcher scheduled a pending flush so the pane falls back to _subDir.
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            Assert.Equal(_subDir, vm.Left.CurrentPath);
            Assert.Equal(_subDir, vm.Left.ActiveWatchedPath);
            Assert.Empty(dialogs.ShownViewModels);
        });
    }

    [Fact]
    public async Task AutoRefresh_EventDuringEditPathOrTransfer_DefersAndFlushesWhenIdle()
    {
        var subDirListCount = 0;
        FakeDirectoryWatcher? activeWatcher = null;
        var provider = new CustomListingFileProvider(
            _subDir,
            (path, ct) =>
            {
                if (PaneTabViewModel.AreSameViewStatePath(path, _subDir))
                {
                    Interlocked.Increment(ref subDirListCount);
                }
                return new LocalFileProvider().GetDirectoryListing(path, ct);
            });

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                activeWatcher = new FakeDirectoryWatcher(p);
                return activeWatcher;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            vm.Right.NavigateToPath(_otherDir);
            await WaitUntilAsync(() => !vm.Right.IsLoading && vm.Right.CurrentPath == _otherDir);
            var baseline = Volatile.Read(ref subDirListCount);

            // Event raised during path editing must defer until editing is cancelled.
            vm.Left.BeginEditPath();
            Assert.True(vm.Left.IsEditingPath);
            activeWatcher!.RaiseChanged();
            await Task.Delay(80);
            Assert.Equal(baseline, Volatile.Read(ref subDirListCount));

            vm.Left.CancelEditPath();
            await WaitUntilAsync(() => Volatile.Read(ref subDirListCount) == baseline + 1 && !vm.Left.IsLoading);

            // Event raised during a transfer must defer until the transfer finishes.
            // Transfer's own finally reloads Left once (+1) and the deferred watcher event flushes once (+1).
            var transferGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.TransferGate = transferGate;
            var countBeforeTransfer = Volatile.Read(ref subDirListCount);
            var transferTask = vm.Left.Transfer(
                vm.Right,
                TransferKind.Copy,
                _otherDir,
                TransferCollisionPolicy.Overwrite,
                [Path.Combine(_subDir, "file-00.txt")]);
            await WaitUntilAsync(() => vm.Left.IsTransferring);

            activeWatcher.RaiseChanged();
            await Task.Delay(80);
            Assert.Equal(countBeforeTransfer, Volatile.Read(ref subDirListCount));

            transferGate.TrySetResult();
            await transferTask;
            await WaitUntilAsync(() => !vm.Left.IsTransferring && !vm.Left.IsLoading && Volatile.Read(ref subDirListCount) >= countBeforeTransfer + 2);
            await Task.Delay(80);
            Assert.Equal(countBeforeTransfer + 2, Volatile.Read(ref subDirListCount));
        });
    }

    [Fact]
    public async Task SilentAutoRefresh_FallbackToDefaultFailure_ClearsPendingFilterAndDisposesWatcher()
    {
        var deletedChild = Path.Combine(_subDir, "gone-double-fail");
        System.IO.Directory.CreateDirectory(deletedChild);
        File.WriteAllText(Path.Combine(deletedChild, "alpha.txt"), "a");
        File.WriteAllText(Path.Combine(deletedChild, "beta.txt"), "b");

        var failMode = false;
        var ancestorProbeCount = 0;
        var provider = new CustomListingFileProvider(
            _subDir,
            (path, ct) =>
            {
                if (failMode && PaneTabViewModel.AreSameViewStatePath(path, deletedChild))
                {
                    throw new DirectoryNotFoundException(path);
                }
                if (failMode && PaneTabViewModel.AreSameViewStatePath(path, _subDir))
                {
                    // Succeed once for FindNearestSurvivingAncestorAsync, then fail for the actual fallback navigation.
                    if (Interlocked.Increment(ref ancestorProbeCount) >= 2)
                    {
                        throw new IOException("Fallback ancestor read failed");
                    }
                }
                return new LocalFileProvider().GetDirectoryListing(path, ct);
            },
            () => failMode
                ? Task.FromException<string>(new IOException("GetDefaultPath failed"))
                : Task.FromResult(_subDir));
        FakeDirectoryWatcher? watcher = null;
        var dialogs = new RecordingFailureDialogService();

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                if (p == deletedChild) watcher = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(deletedChild);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == deletedChild && vm.Left.ActiveWatchedPath == deletedChild);

            Assert.True(vm.Left.HandleText("alpha"));
            Assert.Equal("alpha", vm.Left.Filter);

            failMode = true;
            watcher!.RaiseChanged();
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.ActiveWatchedPath is null);
            Assert.Empty(dialogs.ShownViewModels);

            // Clearing filter and reattaching must not resurrect "alpha".
            failMode = false;
            vm.Left.ClearFilter();
            vm.Left.Reattach(provider);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.ActiveWatchedPath == deletedChild);
            Assert.Equal(string.Empty, vm.Left.Filter);
            Assert.Contains(vm.Left.Files, f => f.Name == "alpha.txt");
            Assert.Contains(vm.Left.Files, f => f.Name == "beta.txt");
        });
    }

    [Fact]
    public async Task ExternalDirectoryDeletion_StaleNoAncestorContinuation_DoesNotDisposeNewerWatcher()
    {
        var deletedChild = Path.Combine(_subDir, "gone-no-ancestor");
        System.IO.Directory.CreateDirectory(deletedChild);
        var deleteMode = false;
        var defaultPathStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDefaultPath = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CustomListingFileProvider(
            _subDir,
            (path, ct) =>
            {
                if (deleteMode && !PaneTabViewModel.AreSameViewStatePath(path, _otherDir))
                {
                    throw new DirectoryNotFoundException(path);
                }
                return new LocalFileProvider().GetDirectoryListing(path, ct);
            },
            async () =>
            {
                if (!deleteMode)
                {
                    return _subDir;
                }
                defaultPathStarted.TrySetResult();
                await releaseDefaultPath.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return deletedChild;
            });
        FakeDirectoryWatcher? deletedWatcher = null;
        FakeDirectoryWatcher? otherWatcher = null;

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                if (p == deletedChild) deletedWatcher = w;
                if (p == _otherDir) otherWatcher = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(deletedChild);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == deletedChild && vm.Left.ActiveWatchedPath == deletedChild);

            deleteMode = true;
            deletedWatcher!.RaiseChanged();
            await defaultPathStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Navigate to _otherDir while the deleted directory's no-ancestor fallback is suspended.
            vm.Left.NavigateToPath(_otherDir);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _otherDir && vm.Left.ActiveWatchedPath == _otherDir);
            Assert.NotNull(otherWatcher);
            Assert.False(otherWatcher!.IsDisposed);

            // Release the stale no-ancestor continuation: it must not dispose _otherDir's watcher.
            releaseDefaultPath.TrySetResult();
            await Task.Delay(80);
            FlushRender();

            Assert.Equal(_otherDir, vm.Left.CurrentPath);
            Assert.Equal(_otherDir, vm.Left.ActiveWatchedPath);
            Assert.False(otherWatcher.IsDisposed);
        });
    }

    [Fact]
    public async Task SilentAutoRefreshFailure_ClearsPendingFilterOnLoad_AndDoesNotResurrectFilter()
    {
        File.WriteAllText(Path.Combine(_subDir, "alpha.txt"), "a");
        File.WriteAllText(Path.Combine(_subDir, "beta.txt"), "b");

        var failNext = false;
        var provider = new CountingFileProvider(_subDir, () =>
        {
            if (failNext)
            {
                failNext = false;
                throw new IOException("Transient read error");
            }
            return Task.CompletedTask;
        });
        FakeDirectoryWatcher? watcher = null;
        var dialogs = new RecordingFailureDialogService();

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                watcher = new FakeDirectoryWatcher(p);
                return watcher;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            Assert.True(vm.Left.HandleText("alpha"));
            Assert.Equal("alpha", vm.Left.Filter);

            // Trigger a silent auto-refresh that fails transiently after queuing _pendingFilterOnLoad = "alpha".
            failNext = true;
            watcher!.RaiseChanged();
            await WaitUntilAsync(() => !failNext && !vm.Left.IsLoading);

            // Clearing the filter and reattaching (which invokes TryNavigateTo without resetting _pendingFilterOnLoad)
            // must not resurrect the stale "alpha" filter.
            vm.Left.ClearFilter();
            Assert.Equal(string.Empty, vm.Left.Filter);

            vm.Left.Reattach(provider);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.ActiveWatchedPath == _subDir);
            Assert.Equal(string.Empty, vm.Left.Filter);
            Assert.Contains(vm.Left.Files, f => f.Name == "alpha.txt");
            Assert.Contains(vm.Left.Files, f => f.Name == "beta.txt");
            Assert.Empty(dialogs.ShownViewModels);
        });
    }

    [Fact]
    public async Task SilentAutoRefreshFailure_StaleGeneration_DoesNotClearNewerPendingFilter()
    {
        File.WriteAllText(Path.Combine(_subDir, "alpha.txt"), "a");
        File.WriteAllText(Path.Combine(_subDir, "beta.txt"), "b");

        var failStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNewer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var phase = 0;
        var provider = new CustomListingFileProvider(_subDir, async (path, ct) =>
        {
            if (PaneTabViewModel.AreSameViewStatePath(path, _subDir))
            {
                var currentPhase = Interlocked.Increment(ref phase);
                if (currentPhase == 2)
                {
                    failStarted.TrySetResult();
                    await releaseFail.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    throw new IOException("Stale silent auto-refresh failure");
                }
                if (currentPhase == 3)
                {
                    newerStarted.TrySetResult();
                    await releaseNewer.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            return await new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        FakeDirectoryWatcher? watcher = null;

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                watcher = new FakeDirectoryWatcher(p);
                return watcher;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            Assert.True(vm.Left.HandleText("alpha"));

            // Start silent auto-refresh (generation g1) and hold it before failing.
            watcher!.RaiseChanged();
            await failStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // User changes filter to "beta" and starts a newer navigation (generation g2).
            vm.Left.ClearFilter();
            Assert.True(vm.Left.HandleText("beta"));
            var refreshTask = vm.Left.RefreshWithoutFocusAsync();
            await newerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Release stale g1 so it fails while g2 is in flight; g2's pending "beta" filter must remain intact.
            releaseFail.TrySetResult();
            await Task.Delay(60);
            releaseNewer.TrySetResult();
            await refreshTask;
            await WaitUntilAsync(() => !vm.Left.IsLoading);

            Assert.Equal("beta", vm.Left.Filter);
            Assert.Contains(vm.Left.Files, f => f.Name == "beta.txt");
            Assert.DoesNotContain(vm.Left.Files, f => f.Name == "alpha.txt");
        });
    }

    [Fact]
    public async Task ManualRefresh_WatcherEventMidRead_PreservesAppliedViewStateWithoutReentrancy()
    {
        var listCount = 0;
        var gateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateArmed = false;
        var provider = new CustomListingFileProvider(_subDir, async (path, ct) =>
        {
            Interlocked.Increment(ref listCount);
            if (gateArmed && PaneTabViewModel.AreSameViewStatePath(path, _subDir))
            {
                gateArmed = false;
                gateStarted.TrySetResult();
                await gateRelease.Task.WaitAsync(ct);
            }
            return await new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        FakeDirectoryWatcher? watcher = null;

        await RunUiAsync(async () =>
        {
            var dialogs = new RecordingFailureDialogService();
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                watcher = new FakeDirectoryWatcher(p);
                return watcher;
            };
            // Prevent Right pane (which also starts on _subDir) from spawning a real OS watcher
            // that fires on the test's file write and inflates listCount.
            vm.Right.DirectoryWatcherFactory = p => new FakeDirectoryWatcher(p);

            var view = new MainView { DataContext = vm, Width = 1000, Height = 460 };
            view.Show();
            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
                var filesView = view.GetVisualDescendants()
                    .OfType<CustomFilesView>()
                    .First(v => ReferenceEquals(v.DataContext, vm.Left));
                var scroller = filesView.FindAncestorOfType<ScrollViewer>()!;
                filesView.Focus();
                FlushRender();

                // Mark file-11.txt & file-12.txt with Insert, move cursor to file-10.txt with Up arrow
                // (preserving multi-selection marks), and scroll down before Refresh().
                var mark1 = vm.Left.Files.First(f => f.Name == "file-11.txt");
                Assert.True(filesView.TrySelectItem(mark1));
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                var expectedMarkNames = filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray();
                Assert.Equal(2, expectedMarkNames.Length);
                view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                var maxOffset = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                var targetOffset = Math.Clamp(40 * filesView.RowHeight, 160, maxOffset);
                scroller.Offset = new Vector(0, targetOffset);
                FlushRender();
                Assert.True(targetOffset > 150);
                Assert.Equal(2, vm.Left.MarkedItemCount);
                Assert.Equal("file-10.txt", vm.Left.CursorItem?.Name);

                var baseline = Volatile.Read(ref listCount);
                gateArmed = true;
                vm.Left.Refresh();
                await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(vm.Left.IsLoading);

                // While Refresh() is blocked mid-read (after capturing restore for file-10 / [file-11, file-12] / targetOffset),
                // move live UI state back to file-00 / 0 marks / offset 0. A re-entrant BuildRefreshRestore()
                // inside ApplyListingCore before ApplyPendingViewStateRestoration would snapshot this stale state.
                var staleCursor = vm.Left.Files.First(f => f.Name == "file-00.txt");
                Assert.True(filesView.TrySelectItem(staleCursor));
                scroller.Offset = new Vector(0, 0);
                FlushRender();
                Assert.Equal(0, vm.Left.MarkedItemCount);
                Assert.Equal("file-00.txt", vm.Left.CursorItem?.Name);

                // Queue a watcher event mid-read while ApplyListingCore has not yet applied the refresh restore.
                File.WriteAllText(Path.Combine(_subDir, "zz-mid-manual.txt"), "hello");
                watcher!.RaiseChanged();
                await Task.Delay(50);
                Assert.Equal(baseline + 1, Volatile.Read(ref listCount));

                // Release the first load: ApplyListingCore must finish applying the manual refresh restore
                // BEFORE the coalesced trailing auto-refresh captures view state via BuildRefreshRestore().
                gateRelease.TrySetResult();
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "zz-mid-manual.txt"));
                FlushRender();
                await Task.Delay(50);

                Assert.Equal(baseline + 2, Volatile.Read(ref listCount));
                Assert.Equal("file-10.txt", vm.Left.CursorItem?.Name);
                Assert.Equal(expectedMarkNames, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal(targetOffset, scroller.Offset.Y, 1);
                Assert.Empty(dialogs.ShownViewModels);
            }
            finally
            {
                view.Close();
                view.DataContext = null;
            }
        });
    }

    [Fact]
    public async Task ExternalDirectoryDeletion_CancelledNavigation_AbortsAncestorProbe()
    {
        var deletedChild = Path.Combine(_subDir, "gone-cancel");
        System.IO.Directory.CreateDirectory(deletedChild);
        var deleteMode = false;
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CustomListingFileProvider(_subDir, async (path, ct) =>
        {
            if (deleteMode && PaneTabViewModel.AreSameViewStatePath(path, deletedChild))
            {
                throw new DirectoryNotFoundException(path);
            }
            if (deleteMode && PaneTabViewModel.AreSameViewStatePath(path, _subDir))
            {
                probeStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    probeCanceled.TrySetResult();
                    throw;
                }
            }
            return await new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        FakeDirectoryWatcher? watcher = null;

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                if (p == deletedChild) watcher = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(deletedChild);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == deletedChild && vm.Left.ActiveWatchedPath == deletedChild);

            deleteMode = true;
            watcher!.RaiseChanged();
            await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Navigating away cancels the ancestor probe via the navigation CancellationToken.
            vm.Left.NavigateToPath(_otherDir);
            await probeCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _otherDir);
        });
    }

    [Fact]
    public async Task ExternalDirectoryDeletion_UnexpectedAncestorProbeException_ClearsIsLoading()
    {
        var deletedChild = Path.Combine(_subDir, "gone-throw");
        System.IO.Directory.CreateDirectory(deletedChild);
        var deleteMode = false;
        var provider = new CustomListingFileProvider(_subDir, (path, ct) =>
        {
            if (deleteMode && PaneTabViewModel.AreSameViewStatePath(path, deletedChild))
            {
                throw new DirectoryNotFoundException(path);
            }
            if (deleteMode && PaneTabViewModel.AreSameViewStatePath(path, _subDir))
            {
                throw new InvalidOperationException("Unexpected provider boom during ancestor probe");
            }
            return new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        FakeDirectoryWatcher? watcher = null;
        var dialogs = new RecordingFailureDialogService();

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                if (p == deletedChild) watcher = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(deletedChild);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == deletedChild && vm.Left.ActiveWatchedPath == deletedChild);

            deleteMode = true;
            watcher!.RaiseChanged();

            await WaitUntilAsync(() => !vm.Left.IsLoading);
            Assert.Empty(dialogs.ShownViewModels);
        });
    }

    [Fact]
    public async Task ListingModeTransitions_DoNotCreateWatcherForStalePath()
    {
        var createdPaths = new ConcurrentQueue<string>();
        var provider = new LocalFileProvider();

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                createdPaths.Enqueue(p);
                return new FakeDirectoryWatcher(p);
            };
            vm.Right.DirectoryWatcherFactory = p =>
            {
                createdPaths.Enqueue(p);
                return new FakeDirectoryWatcher(p);
            };

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);
            vm.Left.NavigateToPath(_subDir);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);

            // Enter inline search on _subDir -> watcher disposed.
            vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
            Assert.True(vm.Left.IsInlineSearchMode);
            Assert.Null(vm.Left.ActiveWatchedPath);

            while (createdPaths.TryDequeue(out _)) { }

            // ApplyListingCore straight from InlineSearch(_subDir) to _otherDir must NOT create a watcher for _subDir.
            vm.Left.SetListing(_otherDir, []);
            await WaitUntilAsync(() => vm.Left.ActiveWatchedPath == _otherDir);
            Assert.DoesNotContain(_subDir, createdPaths);

            // OpenNewTab from InlineSearch(_otherDir) targeting _subDir must NOT create a watcher for _otherDir.
            vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
            Assert.Null(vm.Left.ActiveWatchedPath);
            while (createdPaths.TryDequeue(out _)) { }

            var tab2 = vm.Left.OpenNewTab(_subDir);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            Assert.DoesNotContain(_otherDir, createdPaths);

            // SwapPanes must watch swapped paths directly without creating stale watchers on prior paths.
            vm.Right.NavigateToPath(_otherDir);
            await WaitUntilAsync(() => !vm.Right.IsLoading && vm.Right.CurrentPath == _otherDir && vm.Right.ActiveWatchedPath == _otherDir);
            vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
            await WaitUntilAsync(() => vm.Left.ActiveWatchedPath is null);
            while (createdPaths.TryDequeue(out _)) { }

            Assert.True(vm.SwapPanes());
            await WaitUntilAsync(() => vm.Left.ActiveWatchedPath == _otherDir && vm.Right.ActiveWatchedPath is null);
            Assert.Equal([_otherDir], createdPaths.ToArray());

            _ = tab2;
        });
    }

    [Fact]
    public async Task UpdateDirectoryWatcher_RunsFactoryOffUiThread_AndIgnoresStaleCompletion()
    {
        var factoryOnUiThread = new ConcurrentBag<bool>();
        var subStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSub = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeDirectoryWatcher? staleSubWatcher = null;
        FakeDirectoryWatcher? otherWatcher = null;

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                new LocalFileProvider(),
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                factoryOnUiThread.Add(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
                if (p == _subDir)
                {
                    subStarted.TrySetResult();
                    releaseSub.Task.Wait(TimeSpan.FromSeconds(5));
                    staleSubWatcher = new FakeDirectoryWatcher(p);
                    return staleSubWatcher;
                }

                var w = new FakeDirectoryWatcher(p);
                if (p == _otherDir) otherWatcher = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading);

            // Navigate to _subDir whose factory blocks; UI thread must stay responsive and navigate to _otherDir.
            vm.Left.NavigateToPath(_subDir);
            await subStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            vm.Left.NavigateToPath(_otherDir);
            await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _otherDir && vm.Left.ActiveWatchedPath == _otherDir);

            // Now release _subDir's stale factory: it must dispose immediately and not replace _otherDir's watcher.
            releaseSub.TrySetResult();
            await WaitUntilAsync(() => staleSubWatcher is { IsDisposed: true });
            Assert.Equal(_otherDir, vm.Left.ActiveWatchedPath);
            Assert.NotNull(otherWatcher);
            Assert.False(otherWatcher!.IsDisposed);
            Assert.All(factoryOnUiThread, onUi => Assert.False(onUi));
        });
    }

    [Fact]
    public async Task TransientAutoRefreshError_DoesNotShowModalDialogOrErrorBanner()
    {
        var failNext = false;
        var provider = new CountingFileProvider(_subDir, () =>
        {
            if (failNext)
            {
                failNext = false;
                throw new IOException("Transient read error");
            }
            return Task.CompletedTask;
        });
        FakeDirectoryWatcher? watcher = null;
        var dialogs = new RecordingFailureDialogService();

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                watcher = new FakeDirectoryWatcher(p);
                return watcher;
            };
            vm.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
            Assert.NotNull(watcher);

            failNext = true;
            watcher!.RaiseChanged();

            await WaitUntilAsync(() => !failNext && !vm.Left.IsLoading);
            Assert.Equal(_subDir, vm.Left.CurrentPath);
            Assert.Equal(string.Empty, vm.Left.ErrorMessage);
            Assert.Empty(dialogs.ShownViewModels);
        });
    }

    [Fact]
    public async Task WatcherLifecycle_DisposesOnNavigate_TabSwitch_Swap_SettingOff_AndDispose()
    {
        var created = new ConcurrentBag<FakeDirectoryWatcher>();
        var provider = new LocalFileProvider();

        await RunUiAsync(async () =>
        {
            var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                created.Add(w);
                return w;
            };
            vm.Right.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                created.Add(w);
                return w;
            };

            try
            {
                await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                // Navigate to _subDir then _otherDir -> old watcher disposed.
                vm.Left.NavigateToPath(_subDir);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir);
                var subWatcher = created.Last(w => w.WatchedPath == _subDir);
                Assert.False(subWatcher.IsDisposed);

                vm.Left.NavigateToPath(_otherDir);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _otherDir && vm.Left.ActiveWatchedPath == _otherDir && subWatcher.IsDisposed);
                var otherWatcher = created.Last(w => w.WatchedPath == _otherDir);
                Assert.False(otherWatcher.IsDisposed);

                // Tab switch disposes old tab's watcher and creates new tab's watcher.
                var tab2 = vm.Left.OpenNewTab(_subDir);
                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _subDir && vm.Left.ActiveWatchedPath == _subDir && otherWatcher.IsDisposed);
                Assert.True(otherWatcher.IsDisposed);
                Assert.Equal(_subDir, vm.Left.ActiveWatchedPath);

                // SwapPanes rebinds watchers to swapped directories cleanly.
                vm.Right.NavigateToPath(_otherDir);
                await WaitUntilAsync(() => !vm.Right.IsLoading && vm.Right.CurrentPath == _otherDir && vm.Right.ActiveWatchedPath == _otherDir);
                Assert.True(vm.SwapPanes());
                await WaitUntilAsync(() => vm.Left.ActiveWatchedPath == _otherDir && vm.Right.ActiveWatchedPath == _subDir);

                // Toggling setting off disposes both watchers immediately; toggling back on recreates them.
                vm.AutoRefreshLocalFolders = false;
                Assert.Null(vm.Left.ActiveWatchedPath);
                Assert.Null(vm.Right.ActiveWatchedPath);
                await WaitUntilAsync(() => created.All(w => w.IsDisposed));

                vm.AutoRefreshLocalFolders = true;
                await WaitUntilAsync(() => vm.Left.ActiveWatchedPath == _otherDir && vm.Right.ActiveWatchedPath == _subDir);

                // Closing tab keeps pane watching active tab; disposing MainViewModel disposes all watchers.
                vm.Left.CloseTab(tab2);
                vm.Dispose();
                Assert.Null(vm.Left.ActiveWatchedPath);
                Assert.Null(vm.Right.ActiveWatchedPath);
                Assert.All(created, w => Assert.True(w.IsDisposed));
            }
            finally
            {
                vm.Dispose();
            }
        });
    }

    [Fact]
    public async Task SettingsDialog_BindsAutoRefreshToggle_PersistsAndPropagatesLive()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-autorefresh-settings-{Guid.NewGuid():N}.db");
        try
        {
            var opts = new DbContextOptionsBuilder<SettingsDbContext>()
                .UseSqlite($"Data Source={dbPath}").Options;
            var settings = new SettingsService(() => new SettingsDbContext(opts));
            settings.Load();
            Assert.True(settings.Current.AutoRefreshLocalFolders);

            // Verify SettingsView places AutoRefreshLocalFoldersCheckBox in General section with wrapped TextBlock.
            var svm = new SettingsViewModel(
                ["Dark"],
                "Dark",
                _ => { },
                new RecordingFailureDialogService(),
                autoRefreshLocalFolders: true);
            Assert.Contains(svm.Sections, s => s.Section == SettingsSection.General && s.Title == "General");
            Assert.False(svm.IsGeneralSection);

            var layoutCheck = _avalonia.OnUiThread(() =>
            {
                var view = new SettingsView { DataContext = svm, Width = 620, Height = 440 };
                try
                {
                    var appearancePanel = view.FindControl<StackPanel>("AppearanceSectionPanel");
                    var generalPanel = view.FindControl<StackPanel>("GeneralSectionPanel");
                    var box = view.FindControl<CheckBox>("AutoRefreshLocalFoldersCheckBox");
                    Assert.NotNull(appearancePanel);
                    Assert.NotNull(generalPanel);
                    Assert.NotNull(box);

                    var inGeneral = generalPanel!.Children.Contains(box!);
                    var inAppearance = appearancePanel!.Children.Contains(box!);

                    var label = box.Content as TextBlock;
                    svm.SelectedSection = SettingsSection.General;
                    FlushRender();
                    view.Measure(new Size(620, 440));
                    view.Arrange(new Rect(0, 0, 620, 440));

                    return (
                        IsChecked: box.IsChecked == true,
                        InGeneral: inGeneral,
                        InAppearance: inAppearance,
                        HasWrappedTextBlock: label is not null && label.TextWrapping == Avalonia.Media.TextWrapping.Wrap,
                        GeneralVisible: generalPanel!.IsVisible,
                        AppearanceVisible: appearancePanel!.IsVisible,
                        FitsWithinMinWidth: box.Bounds.Width > 0 && box.Bounds.Right <= generalPanel.Bounds.Width + 1);
                }
                finally
                {
                    view.DataContext = null;
                }
            });
            Assert.True(layoutCheck.IsChecked);
            Assert.True(layoutCheck.InGeneral);
            Assert.False(layoutCheck.InAppearance);
            Assert.True(layoutCheck.HasWrappedTextBlock);
            Assert.True(layoutCheck.GeneralVisible);
            Assert.False(layoutCheck.AppearanceVisible);
            Assert.True(layoutCheck.FitsWithinMinWidth);

            var okDialog = new StubSettingsDialogService(result: true, vm => vm.AutoRefreshLocalFolders = false);
            await RunUiAsync(async () =>
            {
                using var main = new MainViewModel(
                    new LocalFileProvider(),
                    Disposable.Empty,
                    okDialog,
                    settings,
                    themeCatalog: null,
                    serverKey: ServerScopeKey.Local);
                main.Left.DirectoryWatcherFactory = p => new FakeDirectoryWatcher(p);
                main.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);
                await WaitUntilAsync(() => !main.IsLoading && !main.Left.IsLoading);
                main.Left.NavigateToPath(_subDir);
                await WaitUntilAsync(() => !main.Left.IsLoading && main.Left.CurrentPath == _subDir && main.Left.ActiveWatchedPath == _subDir);
                Assert.Equal(_subDir, main.Left.ActiveWatchedPath);

                await main.OpenSettings();
                Assert.False(main.AutoRefreshLocalFolders, "main.AutoRefreshLocalFolders should be false");
                Assert.False(settings.Current.AutoRefreshLocalFolders, "settings.Current should be false");
                Assert.Null(main.Left.ActiveWatchedPath);

                // Verify persisted immediately before main2/reloaded.
                var midReload = new SettingsService(() => new SettingsDbContext(opts));
                midReload.Load();
                Assert.False(midReload.Current.AutoRefreshLocalFolders, "midReload should be false");

                // Cancel leaves saved setting and watcher state untouched.
                var cancelDialog = new StubSettingsDialogService(result: false, vm => vm.AutoRefreshLocalFolders = true);
                using var main2 = new MainViewModel(
                    new LocalFileProvider(),
                    Disposable.Empty,
                    cancelDialog,
                    settings,
                    themeCatalog: null,
                    serverKey: ServerScopeKey.Local);
                main2.Left.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);
                main2.Right.DirectoryWatcherFactory = static p => new FakeDirectoryWatcher(p);
                await main2.OpenSettings();
                Assert.False(main2.AutoRefreshLocalFolders);
                Assert.False(settings.Current.AutoRefreshLocalFolders);
            });

            var reloaded = new SettingsService(() => new SettingsDbContext(opts));
            reloaded.Load();
            Assert.False(reloaded.Current.AutoRefreshLocalFolders);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    private Task RunUiAsync(Func<Task> action)
    {
        _avalonia.OnUiThread(() =>
        {
            var frame = new Avalonia.Threading.DispatcherFrame();
            Exception? failure = null;
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var reg = timeoutCts.Token.Register(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    failure ??= new TimeoutException("UI async test action timed out after 15s.");
                    frame.Continue = false;
                });
            });
            _ = ExecuteAsync();
            if (frame.Continue)
            {
                Avalonia.Threading.Dispatcher.UIThread.PushFrame(frame);
            }
            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
            return true;

            async Task ExecuteAsync()
            {
                try
                {
                    await action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    frame.Continue = false;
                }
            }
        });
        return Task.CompletedTask;
    }

    private void FlushRender()
    {
        Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Loaded);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Render);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Background);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Condition was not met within timeout.");
            }

            Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Background);
            await Task.Delay(10);
        }
    }

    private sealed class FakeDirectoryWatcher(string watchedPath) : IDirectoryWatcher
    {
        public string WatchedPath { get; } = watchedPath;
        public bool IsActive { get; private set; } = true;
        public bool IsDisposed { get; private set; }

        public event EventHandler<DirectoryChangedEventArgs>? DirectoryChanged;

        public void RaiseChanged(bool fromOverflow = false) =>
            DirectoryChanged?.Invoke(this, new DirectoryChangedEventArgs(WatchedPath, fromOverflow));

        public void Deactivate() => IsActive = false;

        public void Dispose()
        {
            IsDisposed = true;
            IsActive = false;
        }
    }

    private sealed class CustomListingFileProvider(
        string defaultPath,
        Func<string, CancellationToken, Task<DirectoryListing>> getListing,
        Func<Task<string>>? getDefaultPath = null) : IFileProvider
    {
        private readonly LocalFileProvider _inner = new();

        public TaskCompletionSource? TransferGate { get; set; }

        public string GetDefaultPathSync() => defaultPath;
        public Task<string> GetDefaultPath() => getDefaultPath is not null ? getDefaultPath() : Task.FromResult(defaultPath);
        public Task Connect() => Task.CompletedTask;
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => _inner.GetFiles(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            getListing(fullPath, cancellationToken);
        public async Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            if (TransferGate is not null)
            {
                await TransferGate.Task.WaitAsync(cancellationToken);
            }
            return await _inner.TransferFiles(request, progress, cancellationToken);
        }
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) =>
            _inner.CreateDirectory(parentPath, name, cancellationToken);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            _inner.Rename(sourceFullPath, newName, cancellationToken);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) =>
            _inner.DeleteFiles(request, progress, cancellationToken);
    }

    private sealed class CountingFileProvider(
        string defaultPath,
        Func<Task> onList,
        TaskCompletionSource? gate = null) : IFileProvider
    {
        private readonly LocalFileProvider _inner = new();

        public bool BlockNext { get; set; }
        public TaskCompletionSource? TransferGate { get; set; }

        public string GetDefaultPathSync() => defaultPath;
        public Task<string> GetDefaultPath() => Task.FromResult(defaultPath);
        public Task Connect() => Task.CompletedTask;

        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => _inner.GetFiles(fullPath);

        public async Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            await onList();
            if (BlockNext && gate is not null)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            return await _inner.GetDirectoryListing(fullPath, cancellationToken);
        }

        public async Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (TransferGate is not null)
            {
                await TransferGate.Task.WaitAsync(cancellationToken);
            }
            return await _inner.TransferFiles(request, progress, cancellationToken);
        }

        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) =>
            _inner.CreateDirectory(parentPath, name, cancellationToken);

        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            _inner.Rename(sourceFullPath, newName, cancellationToken);

        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) =>
            _inner.DeleteFiles(request, progress, cancellationToken);
    }

    private sealed class RecordingFailureDialogService : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();
        public List<object> ShownViewModels { get; } = [];
        public IDialogManager DialogManager => _inner.DialogManager;
        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownViewModels.Add(viewModel);
        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownViewModels.Add(viewModel);
        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownViewModels.Add(viewModel);
            return Task.FromResult<bool?>(false);
        }
        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel) =>
            ShowDialogAsync(ownerViewModel, viewModel);
        public bool Activate(INotifyPropertyChanged viewModel) => false;
        public bool Close(INotifyPropertyChanged viewModel) => false;
        public object CreateViewModel(Type type) => _inner.CreateViewModel(type);
        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    private sealed class StubSettingsDialogService(bool result, Action<SettingsViewModel> configure) : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();
        public IDialogManager DialogManager => _inner.DialogManager;
        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }
        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }
        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            if (viewModel is SettingsViewModel vm)
            {
                configure(vm);
            }
            return Task.FromResult<bool?>(result);
        }
        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel) =>
            ShowDialogAsync(ownerViewModel, viewModel);
        public bool Activate(INotifyPropertyChanged viewModel) => false;
        public bool Close(INotifyPropertyChanged viewModel) => false;
        public object CreateViewModel(Type type) => _inner.CreateViewModel(type);
        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    [Fact]
    public async Task SilentAutoRefresh_PreservesConcurrentUserFilterEditsAndClears()
    {
        var dir = Path.Combine(_subDir, "concurrent-filter-edit");
        System.IO.Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "alpha.txt"), "a");
        File.WriteAllText(Path.Combine(dir, "abc.txt"), "b");
        File.WriteAllText(Path.Combine(dir, "foob.txt"), "c");

        var gateArmed = false;
        var gateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CustomListingFileProvider(dir, async (path, ct) =>
        {
            if (gateArmed && PaneTabViewModel.AreSameViewStatePath(path, dir))
            {
                gateArmed = false;
                gateStarted.TrySetResult();
                await gateRelease.Task.WaitAsync(ct);
            }
            return await new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        FakeDirectoryWatcher? watcher = null;

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                if (PaneTabViewModel.AreSameViewStatePath(p, dir)) watcher = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == dir && vm.Left.ActiveWatchedPath == dir);

            // Case 1: "" -> "abc" typed while silent auto-refresh is in flight.
            gateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gateArmed = true;
            watcher!.RaiseChanged();
            await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.Left.HandleText("a");
            vm.Left.HandleText("b");
            vm.Left.HandleText("c");
            Assert.Equal("abc", vm.Left.Filter);
            gateRelease.TrySetResult();
            await WaitUntilAsync(() => !vm.Left.IsLoading);
            await Task.Delay(50);
            Assert.Equal("abc", vm.Left.Filter);

            // Case 2: "foo" -> "foob" extended while silent auto-refresh is in flight.
            vm.Left.HandleEscape();
            vm.Left.HandleText("f");
            vm.Left.HandleText("o");
            vm.Left.HandleText("o");
            Assert.Equal("foo", vm.Left.Filter);
            gateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gateArmed = true;
            watcher.RaiseChanged();
            await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.Left.HandleText("b");
            Assert.Equal("foob", vm.Left.Filter);
            gateRelease.TrySetResult();
            await WaitUntilAsync(() => !vm.Left.IsLoading);
            await Task.Delay(50);
            Assert.Equal("foob", vm.Left.Filter);

            // Case 3: "foob" -> "" cleared while silent auto-refresh is in flight.
            gateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gateArmed = true;
            watcher.RaiseChanged();
            await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.Left.HandleEscape();
            Assert.Equal(string.Empty, vm.Left.Filter);
            gateRelease.TrySetResult();
            await WaitUntilAsync(() => !vm.Left.IsLoading);
            await Task.Delay(50);
            Assert.Equal(string.Empty, vm.Left.Filter);
        });
    }

    [Fact]
    public async Task SilentAutoRefresh_ConcurrentCompletionAndSecondChange_NeverDropsTrailingRefresh()
    {
        var dir = Path.Combine(_subDir, "concurrent-trailing-refresh");
        System.IO.Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "seed.txt"), "0");

        var listCalls = 0;
        var provider = new CustomListingFileProvider(dir, async (path, ct) =>
        {
            if (PaneTabViewModel.AreSameViewStatePath(path, dir))
            {
                Interlocked.Increment(ref listCalls);
            }
            return await new LocalFileProvider().GetDirectoryListing(path, ct);
        });
        FakeDirectoryWatcher? watcher = null;

        await RunUiAsync(async () =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new RecordingFailureDialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            vm.Left.DirectoryWatcherFactory = p =>
            {
                var w = new FakeDirectoryWatcher(p);
                if (PaneTabViewModel.AreSameViewStatePath(p, dir)) watcher = w;
                return w;
            };
            vm.Right.DirectoryWatcherFactory = p => new FakeDirectoryWatcher(p);

            await WaitUntilAsync(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == dir && vm.Left.ActiveWatchedPath == dir);

            for (var i = 1; i <= 10; i++)
            {
                var fileName = $"burst-{i:00}.txt";
                File.WriteAllText(Path.Combine(dir, fileName), $"{i}");

                // Fire overlapping watcher notifications across thread pool and UI context.
                var t1 = Task.Run(() => watcher!.RaiseChanged());
                var t2 = Task.Run(() => watcher!.RaiseChanged());
                watcher!.RaiseChanged();
                await Task.WhenAll(t1, t2);

                await WaitUntilAsync(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == fileName));
            }
        });
    }
}
