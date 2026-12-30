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
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class DelayedLoadingIndicatorTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public DelayedLoadingIndicatorTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    private static FileOrDirectory MakeFile(string dir, string name) => new()
    {
        Name = name,
        FullPath = dir.TrimEnd('/') + "/" + name,
        LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)),
        File = new PlainFile { SizeBytes = 100 },
    };

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    private void RunOnUi(Action action) => _avalonia.OnUiThread(() =>
    {
        action();
        return true;
    });

    [Fact]
    public void FastNavigationUnder500ms_NeverShowsDelayedLoadingIndicator()
    {
        RunOnUi(() =>
        {
            var time = new TestTimeProvider();
            var provider = new ControllableProvider();
            using var main = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, alreadyConnected: true);
            var pane = new PaneViewModel(provider, new DialogService(), main, timeProvider: time);

            var observedDelayedVisible = new List<bool>();
            pane.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PaneViewModel.IsDelayedLoadingVisible))
                {
                    observedDelayedVisible.Add(pane.IsDelayedLoadingVisible);
                }
            };

            var call = provider.BlockPath("/fast-folder");
            pane.NavigateToPath("/fast-folder");
            WaitUntil(() => call.Entered.Task.IsCompleted);

            Assert.True(pane.IsLoading);
            Assert.False(pane.IsDelayedLoadingVisible);

            // Advance to 499ms (just under the 500ms threshold): indicator must stay hidden.
            time.Advance(TimeSpan.FromMilliseconds(499));
            Dispatcher.UIThread.RunJobs();

            Assert.True(pane.IsLoading);
            Assert.False(pane.IsDelayedLoadingVisible);
            Assert.DoesNotContain(true, observedDelayedVisible);

            // Complete before 500ms: IsLoading clears and IsDelayedLoadingVisible never became true.
            call.Release([MakeFile("/fast-folder", "fast.txt")]);
            WaitUntil(() => !pane.IsLoading && pane.CurrentPath == "/fast-folder");

            Assert.False(pane.IsDelayedLoadingVisible);
            Assert.DoesNotContain(true, observedDelayedVisible);

            // Advancing past 500ms after completion must NOT resurrect the banner.
            time.Advance(TimeSpan.FromMilliseconds(500));
            Dispatcher.UIThread.RunJobs();
            Assert.False(pane.IsDelayedLoadingVisible);
            Assert.DoesNotContain(true, observedDelayedVisible);
        });
    }

    [Fact]
    public void SlowNavigationAtOrAbove500ms_ShowsDelayedIndicatorAndClearsOnCompletionOrCancel()
    {
        RunOnUi(() =>
        {
            var time = new TestTimeProvider();
            var provider = new ControllableProvider();
            using var main = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, alreadyConnected: true);
            var pane = new PaneViewModel(provider, new DialogService(), main, timeProvider: time);

            Assert.Equal(TimeSpan.FromMilliseconds(500), PaneViewModel.DefaultLoadingIndicatorDelay);

            // 1. Slow navigation completes normally after >= 500ms.
            var slow1 = provider.BlockPath("/remote-archive");
            pane.NavigateToPath("/remote-archive");
            WaitUntil(() => slow1.Entered.Task.IsCompleted);

            time.Advance(TimeSpan.FromMilliseconds(499));
            Dispatcher.UIThread.RunJobs();
            Assert.False(pane.IsDelayedLoadingVisible);

            time.Advance(TimeSpan.FromMilliseconds(1));
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.IsLoading);
            Assert.True(pane.IsDelayedLoadingVisible);
            Assert.False(string.IsNullOrWhiteSpace(pane.LoadingIndicatorText));
            Assert.Contains("remote-archive", pane.LoadingIndicatorText);

            slow1.Release([MakeFile("/remote-archive", "item.bin")]);
            WaitUntil(() => !pane.IsLoading && pane.CurrentPath == "/remote-archive");
            Assert.False(pane.IsDelayedLoadingVisible);

            // 2. Slow navigation cancelled explicitly after >= 500ms clears both flags immediately.
            var slow2 = provider.BlockPath("/another-slow");
            pane.NavigateToPath("/another-slow");
            WaitUntil(() => slow2.Entered.Task.IsCompleted);

            time.Advance(TimeSpan.FromMilliseconds(500));
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.IsLoading);
            Assert.True(pane.IsDelayedLoadingVisible);
            Assert.Contains("another-slow", pane.LoadingIndicatorText);

            pane.CancelNavigation();
            Dispatcher.UIThread.RunJobs();
            Assert.False(pane.IsLoading);
            Assert.False(pane.IsDelayedLoadingVisible);
        });
    }

    [Fact]
    public void RapidSupersededNavigations_ResetDelayTimerPerGenerationAndNeverFlashFalsely()
    {
        RunOnUi(() =>
        {
            var time = new TestTimeProvider();
            var provider = new ControllableProvider();
            using var main = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, alreadyConnected: true);
            var pane = new PaneViewModel(provider, new DialogService(), main, timeProvider: time);

            var observedDelayedVisible = new List<bool>();
            pane.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PaneViewModel.IsDelayedLoadingVisible))
                {
                    observedDelayedVisible.Add(pane.IsDelayedLoadingVisible);
                }
            };

            // Generation 1 runs for 300ms (< 500ms).
            var call1 = provider.BlockPath("/dir-1");
            pane.NavigateToPath("/dir-1");
            WaitUntil(() => call1.Entered.Task.IsCompleted);

            time.Advance(TimeSpan.FromMilliseconds(300));
            Dispatcher.UIThread.RunJobs();
            Assert.False(pane.IsDelayedLoadingVisible);

            // Generation 2 supersedes Generation 1 and runs for 300ms (total elapsed 600ms > 500ms!).
            // Because the timer resets per generation, IsDelayedLoadingVisible must stay false.
            var call2 = provider.BlockPath("/dir-2");
            pane.NavigateToPath("/dir-2");
            WaitUntil(() => call2.Entered.Task.IsCompleted);

            time.Advance(TimeSpan.FromMilliseconds(300));
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.IsLoading);
            Assert.False(pane.IsDelayedLoadingVisible);
            Assert.DoesNotContain(true, observedDelayedVisible);

            // Generation 3 supersedes Generation 2 and runs for 300ms (total elapsed 900ms > 500ms).
            var call3 = provider.BlockPath("/dir-3");
            pane.NavigateToPath("/dir-3");
            WaitUntil(() => call3.Entered.Task.IsCompleted);

            time.Advance(TimeSpan.FromMilliseconds(300));
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.IsLoading);
            Assert.False(pane.IsDelayedLoadingVisible);
            Assert.DoesNotContain(true, observedDelayedVisible);

            // Only after Generation 3 itself hits 500ms (another +200ms) does the indicator appear.
            time.Advance(TimeSpan.FromMilliseconds(200));
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.IsDelayedLoadingVisible);
            Assert.Contains("dir-3", pane.LoadingIndicatorText);

            call3.Release([MakeFile("/dir-3", "done.txt")]);
            WaitUntil(() => !pane.IsLoading && pane.CurrentPath == "/dir-3");
            Assert.False(pane.IsDelayedLoadingVisible);
        });
    }

    [Fact]
    public void PaneView_DelayedLoadingBanner_Delays500ms_DoesNotShiftBounds_UsesNonErrorStyling_AndCancelButtonCancels()
    {
        RunOnUi(() =>
        {
            var time = new TestTimeProvider();
            var provider = new ControllableProvider();
            provider.SetImmediate("/ready", [MakeFile("/ready", "alpha.txt"), MakeFile("/ready", "beta.txt")]);

            using var main = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, alreadyConnected: true);
            WaitUntil(() => !main.Left.IsLoading);

            var pane = new PaneViewModel(provider, new DialogService(), main, timeProvider: time);
            var initCall = provider.BlockPath("/ready");
            // Seed initial listing quickly so CFW has rows and measured bounds.
            pane.NavigateToPath("/ready");
            WaitUntil(() => initCall.Entered.Task.IsCompleted);
            initCall.Release([MakeFile("/ready", "alpha.txt"), MakeFile("/ready", "beta.txt")]);
            WaitUntil(() => !pane.IsLoading && pane.CurrentPath == "/ready");

            var paneView = new PaneView { DataContext = pane };
            var host = new Window
            {
                Width = 720,
                Height = 460,
                RequestedThemeVariant = ThemeVariant.Light,
                Content = paneView,
            };

            try
            {
                host.Show();
                host.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var cfw = paneView.FindControl<CustomFilesView>("CFW");
                var loadingBanner = paneView.FindControl<Border>("PaneLoadingBanner");
                var loadingText = paneView.FindControl<TextBlock>("PaneLoadingText");
                var loadingIcon = paneView.FindControl<TextBlock>("PaneLoadingIcon");
                var cancelButton = paneView.FindControl<Button>("PaneLoadingCancelButton");
                var errorBanner = paneView.FindControl<Border>("PaneErrorBanner");

                Assert.NotNull(cfw);
                Assert.NotNull(loadingBanner);
                Assert.NotNull(loadingText);
                Assert.NotNull(loadingIcon);
                Assert.NotNull(cancelButton);
                Assert.NotNull(errorBanner);

                var cfwBoundsBefore = cfw!.Bounds;
                var paneBoundsBefore = paneView.Bounds;
                Assert.False(loadingBanner!.IsVisible);
                Assert.False(cfw.GetValue(CustomFilesView.IsLoadingProperty));

                // Start slow navigation and advance 499ms: both banner and CFW.IsLoading remain false.
                var slowCall = provider.BlockPath("/slow-folder");
                pane.NavigateToPath("/slow-folder");
                WaitUntil(() => slowCall.Entered.Task.IsCompleted && pane.IsLoading);
                host.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                time.Advance(TimeSpan.FromMilliseconds(499));
                Dispatcher.UIThread.RunJobs();
                host.UpdateLayout();

                Assert.True(pane.IsLoading);
                Assert.False(pane.IsDelayedLoadingVisible);
                Assert.False(loadingBanner.IsVisible);
                Assert.False(cfw.GetValue(CustomFilesView.IsLoadingProperty));

                // Advance +1ms to reach 500ms: PaneLoadingBanner appears without shifting bounds.
                time.Advance(TimeSpan.FromMilliseconds(1));
                Dispatcher.UIThread.RunJobs();
                host.UpdateLayout();

                Assert.True(pane.IsDelayedLoadingVisible);
                Assert.True(loadingBanner.IsVisible);
                Assert.True(cfw.GetValue(CustomFilesView.IsLoadingProperty));
                Assert.Contains("slow-folder", loadingText!.Text);
                Assert.Equal(HorizontalAlignment.Center, loadingBanner.HorizontalAlignment);
                Assert.Equal(VerticalAlignment.Bottom, loadingBanner.VerticalAlignment);
                Assert.Equal(cfwBoundsBefore, cfw.Bounds);
                Assert.Equal(paneBoundsBefore, paneView.Bounds);

                // Verify non-error styling in Light and Dark themes, distinct from PaneErrorBanner and ConnectionBannerBorder.disconnected.
                AssertNonErrorStyling(loadingBanner, loadingIcon!, loadingText, errorBanner!);

                host.RequestedThemeVariant = ThemeVariant.Dark;
                host.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                AssertNonErrorStyling(loadingBanner, loadingIcon!, loadingText, errorBanner!);

                host.RequestedThemeVariant = ThemeVariant.Light;
                host.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                // Click PaneLoadingCancelButton via real headless pointer events.
                var topLeft = cancelButton!.TranslatePoint(new Point(0, 0), host);
                Assert.NotNull(topLeft);
                var clickCenter = new Rect(topLeft!.Value, cancelButton.Bounds.Size).Center;
                host.MouseDown(clickCenter, MouseButton.Left);
                host.MouseUp(clickCenter, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                host.UpdateLayout();

                Assert.True(slowCall.Token.IsCancellationRequested);
                Assert.False(pane.IsLoading);
                Assert.False(pane.IsDelayedLoadingVisible);
                Assert.False(loadingBanner.IsVisible);
                Assert.False(cfw.GetValue(CustomFilesView.IsLoadingProperty));
                Assert.Equal("/ready", pane.CurrentPath);
                Assert.False(pane.HasError);
            }
            finally
            {
                host.Close();
            }

            // Also cross-check ConnectionBannerBorder.disconnected styling in MainView to confirm clear separation.
            var mainVm = new DesignTimeMainViewMode();
            mainVm.ConnectionBanner.SetDisconnected("Disconnected", "subtitle");
            var mainView = new MainView { DataContext = mainVm, Width = 900, Height = 500, RequestedThemeVariant = ThemeVariant.Light };
            try
            {
                mainView.Show();
                mainView.UpdateLayout();
                var connBorder = mainView.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ConnectionBannerBorder");
                var connIcon = mainView.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ConnectionBannerIcon");
                Assert.Contains("disconnected", connBorder.Classes);
                var connIconColor = (connIcon.Foreground as ISolidColorBrush)?.Color;
                Assert.Equal(Color.Parse("#C62828"), connIconColor);
            }
            finally
            {
                mainView.Close();
            }
        });
    }

    [Fact]
    public void InitializeAsync_Shares500msDelayBudgetAcrossGetDefaultPathAndInitialListing()
    {
        RunOnUi(() =>
        {
            var time = new TestTimeProvider();
            var provider = new ControllableProvider();
            using var main = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, alreadyConnected: true);
            var pane = new PaneViewModel(provider, new DialogService(), main, timeProvider: time);

            var defaultCall = provider.BlockDefaultPath();
            var listingCall = provider.BlockPath("/remote-home");
            pane.Initialize();
            WaitUntil(() => defaultCall.Entered.Task.IsCompleted);

            // 300ms spent in GetDefaultPath: still hidden.
            time.Advance(TimeSpan.FromMilliseconds(300));
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.IsLoading);
            Assert.False(pane.IsDelayedLoadingVisible);

            // Hand off to GetDirectoryListing; +199ms (499ms total) stays hidden, +1ms (500ms total) surfaces banner.
            defaultCall.Release("/remote-home");
            WaitUntil(() => listingCall.Entered.Task.IsCompleted);

            time.Advance(TimeSpan.FromMilliseconds(199));
            Dispatcher.UIThread.RunJobs();
            Assert.False(pane.IsDelayedLoadingVisible);

            time.Advance(TimeSpan.FromMilliseconds(1));
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.IsDelayedLoadingVisible);
            Assert.Contains("remote-home", pane.LoadingIndicatorText);

            listingCall.Release([MakeFile("/remote-home", "readme.txt")]);
            WaitUntil(() => !pane.IsLoading && pane.CurrentPath == "/remote-home");
            Assert.False(pane.IsDelayedLoadingVisible);
        });
    }

    [Fact]
    public void InitializeAsync_WhenGetDefaultPathExceeds500ms_KeepsBannerVisibleWithoutFlickerIntoInitialListing()
    {
        RunOnUi(() =>
        {
            var time = new TestTimeProvider();
            var provider = new ControllableProvider();
            using var main = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, alreadyConnected: true);
            var pane = new PaneViewModel(provider, new DialogService(), main, timeProvider: time);

            var observedDelayedVisible = new List<bool>();
            pane.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PaneViewModel.IsDelayedLoadingVisible))
                {
                    observedDelayedVisible.Add(pane.IsDelayedLoadingVisible);
                }
            };

            var defaultCall = provider.BlockDefaultPath();
            var listingCall = provider.BlockPath("/slow-startup");
            pane.Initialize();
            WaitUntil(() => defaultCall.Entered.Task.IsCompleted);

            time.Advance(TimeSpan.FromMilliseconds(500));
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.IsDelayedLoadingVisible);

            defaultCall.Release("/slow-startup");
            WaitUntil(() => listingCall.Entered.Task.IsCompleted);
            Dispatcher.UIThread.RunJobs();

            // Must remain visible continuously without flickering false during the handoff.
            Assert.True(pane.IsDelayedLoadingVisible);
            Assert.Contains("slow-startup", pane.LoadingIndicatorText);
            Assert.Equal([true], observedDelayedVisible);

            listingCall.Release([MakeFile("/slow-startup", "item.txt")]);
            WaitUntil(() => !pane.IsLoading && pane.CurrentPath == "/slow-startup");
            Assert.False(pane.IsDelayedLoadingVisible);
            Assert.Equal([true, false], observedDelayedVisible);
        });
    }

    [Fact]
    public void PaneView_FilteredSlowRefresh_StacksFilterOverlayAbovePaneLoadingBannerWithoutOverlap()
    {
        RunOnUi(() =>
        {
            var time = new TestTimeProvider();
            var provider = new ControllableProvider();
            provider.SetImmediate("/ready", [MakeFile("/ready", "alpha.txt"), MakeFile("/ready", "beta.txt")]);

            using var main = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null, alreadyConnected: true);
            WaitUntil(() => !main.Left.IsLoading);

            var pane = new PaneViewModel(provider, new DialogService(), main, timeProvider: time);
            pane.NavigateToPath("/ready");
            WaitUntil(() => !pane.IsLoading && pane.CurrentPath == "/ready");

            pane.HandleText("alpha");
            Assert.True(pane.HasFilter);

            var paneView = new PaneView { DataContext = pane };
            var host = new Window
            {
                Width = 720,
                Height = 460,
                RequestedThemeVariant = ThemeVariant.Light,
                Content = paneView,
            };

            try
            {
                host.Show();
                host.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var filterOverlay = paneView.FindControl<Border>("FilterOverlay");
                var loadingBanner = paneView.FindControl<Border>("PaneLoadingBanner");
                var cancelButton = paneView.FindControl<Button>("PaneLoadingCancelButton");
                Assert.NotNull(filterOverlay);
                Assert.NotNull(loadingBanner);
                Assert.NotNull(cancelButton);

                var refreshCall = provider.BlockPath("/ready");
                pane.Refresh();
                WaitUntil(() => refreshCall.Entered.Task.IsCompleted && pane.IsLoading);

                time.Advance(TimeSpan.FromMilliseconds(500));
                Dispatcher.UIThread.RunJobs();
                host.UpdateLayout();

                Assert.True(pane.HasFilter);
                Assert.True(filterOverlay!.IsVisible);
                Assert.True(pane.IsDelayedLoadingVisible);
                Assert.True(loadingBanner!.IsVisible);

                var filterOrigin = filterOverlay.TranslatePoint(new Point(0, 0), host);
                var bannerOrigin = loadingBanner.TranslatePoint(new Point(0, 0), host);
                Assert.NotNull(filterOrigin);
                Assert.NotNull(bannerOrigin);

                var filterRect = new Rect(filterOrigin!.Value, filterOverlay.Bounds.Size);
                var bannerRect = new Rect(bannerOrigin!.Value, loadingBanner.Bounds.Size);
                Assert.True(filterRect.Width > 0 && filterRect.Height > 0);
                Assert.True(bannerRect.Width > 0 && bannerRect.Height > 0);
                Assert.False(filterRect.Intersects(bannerRect), $"FilterOverlay ({filterRect}) overlapped PaneLoadingBanner ({bannerRect}).");
                Assert.True(filterRect.Bottom <= bannerRect.Top, $"Expected FilterOverlay bottom ({filterRect.Bottom}) <= PaneLoadingBanner top ({bannerRect.Top}).");

                // Cancel button remains unobstructed and clickable while FilterOverlay is visible.
                var cancelOrigin = cancelButton!.TranslatePoint(new Point(0, 0), host);
                Assert.NotNull(cancelOrigin);
                var clickCenter = new Rect(cancelOrigin!.Value, cancelButton.Bounds.Size).Center;
                host.MouseDown(clickCenter, MouseButton.Left);
                host.MouseUp(clickCenter, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                Assert.True(refreshCall.Token.IsCancellationRequested);
                Assert.False(pane.IsLoading);
                Assert.False(pane.IsDelayedLoadingVisible);
            }
            finally
            {
                host.Close();
            }
        });
    }

    private static void AssertNonErrorStyling(
        Border loadingBanner,
        TextBlock loadingIcon,
        TextBlock loadingText,
        Border errorBanner)
    {
        Assert.DoesNotContain("disconnected", loadingBanner.Classes);
        Assert.DoesNotContain("reconnecting", loadingBanner.Classes);
        Assert.DoesNotContain("error", loadingBanner.Classes);

        var forbiddenErrorColors = new[]
        {
            Color.Parse("#C62828"),
            Color.Parse("#B71C1C"),
            Color.Parse("#FFEBEE"),
            Color.Parse("#F87171"),
            Color.Parse("#D97706"),
            Color.Parse("#F59E0B"),
        };

        var loadingBg = (loadingBanner.Background as ISolidColorBrush)?.Color;
        var loadingBorder = (loadingBanner.BorderBrush as ISolidColorBrush)?.Color;
        var iconFg = (loadingIcon.Foreground as ISolidColorBrush)?.Color;
        var textFg = (loadingText.Foreground as ISolidColorBrush)?.Color;

        var errorBg = (errorBanner.Background as ISolidColorBrush)?.Color;
        var errorBorder = (errorBanner.BorderBrush as ISolidColorBrush)?.Color;

        Assert.NotNull(loadingBg);
        Assert.NotNull(loadingBorder);
        Assert.NotNull(iconFg);
        Assert.NotNull(textFg);

        Assert.NotEqual(errorBg, loadingBg);
        Assert.NotEqual(errorBorder, loadingBorder);

        foreach (var color in new[] { loadingBg!.Value, loadingBorder!.Value, iconFg!.Value, textFg!.Value })
        {
            Assert.DoesNotContain(color, forbiddenErrorColors);
        }
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<TestTimer> _timers = [];
        private DateTimeOffset _utcNow = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(this, callback, state, dueTime, period);
            lock (_lock)
            {
                _timers.Add(timer);
            }
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(delta));
            }

            List<(TimerCallback Callback, object? State)> toFire;
            lock (_lock)
            {
                _utcNow += delta;
                toFire = [];
                foreach (var timer in _timers)
                {
                    timer.CollectDue(_utcNow, toFire);
                }
            }

            foreach (var (callback, state) in toFire)
            {
                callback(state);
            }
        }

        private void RemoveTimer(TestTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class TestTimer : ITimer
        {
            private readonly TestTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private DateTimeOffset? _nextDue;
            private TimeSpan _period;
            private bool _disposed;

            public TestTimer(TestTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Schedule(dueTime, period, owner.GetUtcNow());
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    Schedule(dueTime, period, _owner._utcNow);
                    return true;
                }
            }

            private void Schedule(TimeSpan dueTime, TimeSpan period, DateTimeOffset now)
            {
                _period = period;
                _nextDue = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
            }

            public void CollectDue(DateTimeOffset now, List<(TimerCallback Callback, object? State)> toFire)
            {
                if (_disposed || _nextDue is null || _nextDue.Value > now)
                {
                    return;
                }

                toFire.Add((_callback, _state));
                if (_period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero)
                {
                    _nextDue = null;
                }
                else
                {
                    _nextDue = now + _period;
                }
            }

            public void Dispose()
            {
                lock (_owner._lock)
                {
                    _disposed = true;
                    _nextDue = null;
                }
                _owner.RemoveTimer(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class ControllableProvider : FakeFileProvider
    {
        public ControllableProvider() : base([]) { }
        public sealed class BlockedCall
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<IReadOnlyList<FileOrDirectory>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token { get; private set; }

            public void BindToken(CancellationToken token)
            {
                Token = token;
                token.Register(() => Completion.TrySetCanceled(token));
            }

            public void Release(IReadOnlyList<FileOrDirectory> entries) => Completion.TrySetResult(entries);
        }

        public sealed class BlockedDefaultCall
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<string> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void BindToken(CancellationToken token)
            {
                token.Register(() => Completion.TrySetCanceled(token));
            }

            public void Release(string path) => Completion.TrySetResult(path);
        }

        private readonly ConcurrentDictionary<string, IReadOnlyList<FileOrDirectory>> _immediate = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentQueue<BlockedCall>> _blocked = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<BlockedDefaultCall> _blockedDefaults = new();

        public void SetImmediate(string path, IReadOnlyList<FileOrDirectory> entries) => _immediate[path] = entries;

        public BlockedDefaultCall BlockDefaultPath()
        {
            var call = new BlockedDefaultCall();
            _blockedDefaults.Enqueue(call);
            return call;
        }

        public BlockedCall BlockPath(string path)
        {
            var call = new BlockedCall();
            _blocked.GetOrAdd(path, _ => new ConcurrentQueue<BlockedCall>()).Enqueue(call);
            return call;
        }

        public override Task<string> GetDefaultPath(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_blockedDefaults.TryDequeue(out var blocked))
            {
                blocked.BindToken(cancellationToken);
                blocked.Entered.TrySetResult();
                return blocked.Completion.Task;
            }

            return Task.FromResult("/ready");
        }

        public override async Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_blocked.TryGetValue(fullPath, out var queue) && queue.TryDequeue(out var blocked))
            {
                blocked.BindToken(cancellationToken);
                blocked.Entered.TrySetResult();
                var entries = await blocked.Completion.Task;
                return new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), entries);
            }

            if (_immediate.TryGetValue(fullPath, out var immediate))
            {
                return new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), immediate);
            }

            return await base.GetDirectoryListing(fullPath, cancellationToken);
        }
    }
}
