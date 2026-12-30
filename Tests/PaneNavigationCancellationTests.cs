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
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class PaneNavigationCancellationTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public PaneNavigationCancellationTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    private static FileOrDirectory MakeFile(string dir, string name, long sizeBytes = 100) => new()
    {
        Name = name,
        FullPath = dir.TrimEnd('/') + "/" + name,
        LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)),
        File = new PlainFile { SizeBytes = sizeBytes },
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
    public void ExplicitCancelNavigation_AndCommand_CancelInFlightListingWithoutStaleResultsOrErrors()
    {
        RunOnUi(() =>
        {
            var provider = new ControllableListingProvider();
            provider.SetImmediate("/initial", [MakeFile("/initial", "one.txt"), MakeFile("/initial", "two.txt")]);
            provider.SetImmediate("/other", [MakeFile("/other", "other.txt")]);

            var dialogs = new RecordingDialogService();
            using var main = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, alreadyConnected: true);
            WaitUntil(() => !main.Left.IsLoading && main.Left.CurrentPath == "/initial");

            // Navigate to /other first so history has [/initial, /other] (or [/initial] if default was /initial).
            main.Left.NavigateToPath("/other");
            WaitUntil(() => !main.Left.IsLoading && main.Left.CurrentPath == "/other");

            var expectedNames = main.Left.Files.Select(f => f.Name).ToArray();
            var expectedHistory = main.Left.HistoryItems.Select(h => h.Path).ToArray();
            var expectedCanGoBack = main.Left.CanGoBack;

            // 1. Explicit CancelNavigation() on a blocking navigation (even if provider ignores token later).
            var slowGate = provider.BlockPath("/slow-one", honorCancellation: false);
            main.Left.NavigateToPath("/slow-one");
            WaitUntil(() => slowGate.Entered.Task.IsCompleted && main.Left.IsLoading);

            main.Left.CancelNavigation();

            Assert.True(slowGate.Token.IsCancellationRequested);
            Assert.False(main.Left.IsLoading);
            Assert.False(main.Left.IsDelayedLoadingVisible);
            Assert.Equal("/other", main.Left.CurrentPath);
            Assert.Equal(expectedNames, main.Left.Files.Select(f => f.Name).ToArray());
            Assert.Equal(expectedHistory, main.Left.HistoryItems.Select(h => h.Path).ToArray());
            Assert.Equal(expectedCanGoBack, main.Left.CanGoBack);
            Assert.False(main.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);

            // Even if the slow provider ignores cancellation and later returns stale results, they are dropped.
            slowGate.Release([MakeFile("/slow-one", "stale.txt")]);
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("/other", main.Left.CurrentPath);
            Assert.Equal(expectedNames, main.Left.Files.Select(f => f.Name).ToArray());
            Assert.False(main.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);

            // 2. CancelNavigationCommand works identically.
            var slowGate2 = provider.BlockPath("/slow-two", honorCancellation: true);
            main.Left.NavigateToPath("/slow-two");
            WaitUntil(() => slowGate2.Entered.Task.IsCompleted && main.Left.IsLoading);

            main.Left.CancelNavigationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(slowGate2.Token.IsCancellationRequested);
            Assert.False(main.Left.IsLoading);
            Assert.False(main.Left.IsDelayedLoadingVisible);
            Assert.Equal("/other", main.Left.CurrentPath);
            Assert.Equal(expectedNames, main.Left.Files.Select(f => f.Name).ToArray());
            Assert.False(main.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);
        });
    }

    [Fact]
    public void SupersededNavigations_CancelPriorTokenKeepIsLoadingOwnedAndDiscardOlderResults()
    {
        RunOnUi(() =>
        {
            var provider = new ControllableListingProvider();
            provider.SetImmediate("/initial", [MakeFile("/initial", "base.txt")]);

            var dialogs = new RecordingDialogService();
            using var main = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, alreadyConnected: true);
            WaitUntil(() => !main.Left.IsLoading && main.Left.CurrentPath == "/initial");

            // (a) NavigateToPath superseded by NavigateToPath
            var nav1 = provider.BlockPath("/nav1", honorCancellation: false);
            var nav2 = provider.BlockPath("/nav2", honorCancellation: true);
            main.Left.NavigateToPath("/nav1");
            WaitUntil(() => nav1.Entered.Task.IsCompleted);

            main.Left.NavigateToPath("/nav2");
            WaitUntil(() => nav2.Entered.Task.IsCompleted);

            Assert.True(nav1.Token.IsCancellationRequested);
            Assert.False(nav2.Token.IsCancellationRequested);
            Assert.True(main.Left.IsLoading);

            // Resolve older nav1 first: IsLoading must stay owned by nav2 and stale nav1 results must be dropped.
            nav1.Release([MakeFile("/nav1", "stale1.txt")]);
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            Assert.True(main.Left.IsLoading);
            Assert.DoesNotContain(main.Left.Files, f => f.Name == "stale1.txt");

            nav2.Release([MakeFile("/nav2", "fresh2.txt")]);
            WaitUntil(() => !main.Left.IsLoading && main.Left.CurrentPath == "/nav2");
            Assert.Equal(["..", "fresh2.txt"], main.Left.Files.Select(f => f.Name).ToArray());

            // (b) Refresh superseded by OpenNewTab
            var refreshCall = provider.BlockPath("/nav2", honorCancellation: true);
            var newTabCall = provider.BlockPath("/tab2", honorCancellation: true);
            main.Left.Refresh();
            WaitUntil(() => refreshCall.Entered.Task.IsCompleted);

            var tab2 = main.Left.OpenNewTab("/tab2");
            WaitUntil(() => newTabCall.Entered.Task.IsCompleted);
            Assert.True(refreshCall.Token.IsCancellationRequested);
            Assert.False(newTabCall.Token.IsCancellationRequested);
            Assert.True(main.Left.IsLoading);

            newTabCall.Release([MakeFile("/tab2", "tab2.txt")]);
            WaitUntil(() => !main.Left.IsLoading && main.Left.Files.Any(f => f.Name == "tab2.txt"));

            // (c) SelectTab (to Tabs[0], currently at /nav2) superseded by CloseTab (switching back to /tab2)
            var selectCall = provider.BlockPath("/nav2", honorCancellation: true);
            var closeSwitchCall = provider.BlockPath("/tab2", honorCancellation: true);
            main.Left.SelectTab(main.Left.Tabs[0]);
            WaitUntil(() => selectCall.Entered.Task.IsCompleted);

            Assert.True(main.Left.CloseTab(main.Left.Tabs[0]));
            WaitUntil(() => closeSwitchCall.Entered.Task.IsCompleted);
            Assert.True(selectCall.Token.IsCancellationRequested);
            Assert.True(main.Left.IsLoading);

            closeSwitchCall.Release([MakeFile("/tab2", "final-tab.txt")]);
            WaitUntil(() => !main.Left.IsLoading && main.Left.Files.Any(f => f.Name == "final-tab.txt"));

            // (d) Empty-path SelectTab clears IsLoading and cancels pending navigation cleanly.
            var slowEmptySwitch = provider.BlockPath("/tab2", honorCancellation: true);
            main.Left.Refresh();
            WaitUntil(() => slowEmptySwitch.Entered.Task.IsCompleted && main.Left.IsLoading);

            var emptyTab = new PaneTabViewModel(string.Empty, main.Left.SelectTab, _ => { });
            main.Left.Tabs.Add(emptyTab);
            main.Left.SelectTab(emptyTab);
            Dispatcher.UIThread.RunJobs();

            Assert.True(slowEmptySwitch.Token.IsCancellationRequested);
            Assert.False(main.Left.IsLoading);
            Assert.False(main.Left.IsDelayedLoadingVisible);
            Assert.False(main.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);
        });
    }

    [Fact]
    public void TryNavigateTo_WithFallbackToDefaultOnFailure_DoesNotFallBackWhenCancelled()
    {
        RunOnUi(() =>
        {
            var provider = new ControllableListingProvider();
            provider.SetImmediate("/initial", [MakeFile("/initial", "init.txt")]);
            provider.SetImmediate("/missing-but-not-cancelled", DirectoryNotFoundExceptionFactory);

            var dialogs = new RecordingDialogService();
            using var main = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, alreadyConnected: true);
            WaitUntil(() => !main.Left.IsLoading && main.Left.CurrentPath == "/initial");

            var defaultCallsBefore = provider.GetDefaultPathCalls;

            // OpenNewTab passes fallbackToDefaultOnFailure: true. Cancelling it must NOT call GetDefaultPath().
            var cancelledFallback = provider.BlockPath("/slow-missing", honorCancellation: true);
            main.Left.OpenNewTab("/slow-missing");
            WaitUntil(() => cancelledFallback.Entered.Task.IsCompleted);

            main.Left.CancelNavigation();
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(defaultCallsBefore, provider.GetDefaultPathCalls);
            Assert.False(main.Left.IsLoading);
            Assert.False(main.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);

            // Positive control: a non-cancelled failure with fallbackToDefaultOnFailure: true DOES call GetDefaultPath().
            main.Left.OpenNewTab("/missing-but-not-cancelled");
            WaitUntil(() => !main.Left.IsLoading && provider.GetDefaultPathCalls > defaultCallsBefore);
            Assert.Equal("/initial", main.Left.CurrentPath);
        });

        static Task<DirectoryListing> DirectoryNotFoundExceptionFactory(string path, CancellationToken ct) =>
            Task.FromException<DirectoryListing>(new DirectoryNotFoundException($"Missing '{path}'"));
    }

    [Fact]
    public void InitializeAsync_HandlesCancelledGetDefaultPathCleanlyWithoutErrorDialogs()
    {
        RunOnUi(() =>
        {
            var provider = new ControllableListingProvider { HoldDefaultPath = true };
            var dialogs = new RecordingDialogService();

            using var main = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, alreadyConnected: true);
            WaitUntil(() => provider.DefaultPathEnteredCount >= 2);

            Assert.True(main.Left.IsLoading);
            main.Left.CancelNavigation();
            Dispatcher.UIThread.RunJobs();

            Assert.True(provider.DefaultPathCalls[0].Token.IsCancellationRequested);
            Assert.False(provider.DefaultPathCalls[1].Token.IsCancellationRequested);
            Assert.False(main.Left.IsLoading);
            Assert.False(main.Left.IsDelayedLoadingVisible);
            Assert.False(main.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);

            // Late resolution of GetDefaultPath does not apply or show errors.
            provider.ReleaseDefaultPaths("/late-default");
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();

            Assert.False(main.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);
            Assert.Equal(string.Empty, main.Left.CurrentPath);

            // Superseding Initialize with NavigateToPath cancels GetDefaultPath and navigates cleanly.
            provider.SetImmediate("/direct", [MakeFile("/direct", "direct.txt")]);
            main.Right.NavigateToPath("/direct");
            WaitUntil(() => !main.Right.IsLoading && main.Right.CurrentPath == "/direct");
            Assert.False(main.Right.HasError);
            Assert.Empty(dialogs.ShownDialogs);
        });
    }

    [Fact]
    public void PaneView_UnmodifiedEscapeWhileLoadingWithoutFilter_CancelsNavigationAndPreservesCursorAndSelection()
    {
        RunOnUi(() =>
        {
            var provider = new ControllableListingProvider();
            provider.SetImmediate("/initial",
            [
                MakeFile("/initial", "alpha.txt"),
                MakeFile("/initial", "beta.txt"),
                MakeFile("/initial", "gamma.txt"),
            ]);

            var dialogs = new RecordingDialogService();
            using var main = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, alreadyConnected: true);
            WaitUntil(() => !main.Left.IsLoading && main.Left.Files.Count == 4);

            var paneView = new PaneView { DataContext = main.Left };
            var host = new Window { Width = 700, Height = 450, Content = paneView };

            try
            {
                host.Show();
                Dispatcher.UIThread.RunJobs();

                var cfw = paneView.FindControl<CustomFilesView>("CFW");
                Assert.NotNull(cfw);
                cfw!.Focus();
                Dispatcher.UIThread.RunJobs();

                // Move cursor onto beta.txt and toggle selection on it (Space) so both cursor and selection are non-default.
                var beta = main.Left.Files.Single(f => f.Name == "beta.txt");
                Assert.True(cfw.TrySelectItem(beta));
                cfw.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Space,
                    KeyModifiers = KeyModifiers.None,
                });
                Dispatcher.UIThread.RunJobs();

                Assert.Same(beta, cfw.CursorItem);
                Assert.Same(beta, main.Left.CursorItem);
                Assert.Equal(["beta.txt"], main.Left.PickedItems!.GetItems().Select(f => f.Name).ToArray());
                Assert.False(main.Left.HandleEscape());

                // Start a slow navigation, keep !HasFilter, and press Escape on CFW.
                var slowCall = provider.BlockPath("/slow-escape", honorCancellation: true);
                main.Left.NavigateToPath("/slow-escape");
                WaitUntil(() => slowCall.Entered.Task.IsCompleted && main.Left.IsLoading);

                var escapeArgs = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    KeyModifiers = KeyModifiers.None,
                };
                cfw.RaiseEvent(escapeArgs);
                Dispatcher.UIThread.RunJobs();

                Assert.True(escapeArgs.Handled);
                Assert.True(slowCall.Token.IsCancellationRequested);
                Assert.False(main.Left.IsLoading);
                Assert.False(main.Left.IsDelayedLoadingVisible);
                Assert.False(main.Left.HandleEscape());
                Assert.Same(beta, cfw.CursorItem);
                Assert.Same(beta, main.Left.CursorItem);
                Assert.Equal(["beta.txt"], main.Left.PickedItems!.GetItems().Select(f => f.Name).ToArray());
                Assert.False(main.Left.HasError);
                Assert.Empty(dialogs.ShownDialogs);

                // When a filter IS active while loading, Escape clears the filter via CustomFilesView rather than cancelling navigation.
                var slowFilteredCall = provider.BlockPath("/slow-filtered", honorCancellation: true);
                main.Left.NavigateToPath("/slow-filtered");
                WaitUntil(() => slowFilteredCall.Entered.Task.IsCompleted && main.Left.IsLoading);
                Assert.True(main.Left.HandleText("al"));
                Assert.True(main.Left.HasFilter);

                cfw.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    KeyModifiers = KeyModifiers.None,
                });
                Dispatcher.UIThread.RunJobs();

                Assert.False(main.Left.HasFilter);
                Assert.True(main.Left.IsLoading);
                Assert.False(slowFilteredCall.Token.IsCancellationRequested);

                // Pressing Escape when neither filtering nor loading leaves Handled == false.
                main.Left.CancelNavigation();
                Dispatcher.UIThread.RunJobs();
                var idleEscape = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    KeyModifiers = KeyModifiers.None,
                };
                cfw.RaiseEvent(idleEscape);
                Assert.False(idleEscape.Handled);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void SlowListing_ChangingSortWhileLoading_AppliesLatestSortOrderAndPreparesOffUiThread()
    {
        RunOnUi(() =>
        {
            var provider = new ControllableListingProvider();
            provider.SetImmediate("/initial", [MakeFile("/initial", "init.txt")]);

            var dialogs = new RecordingDialogService();
            using var main = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, alreadyConnected: true);
            WaitUntil(() => !main.Left.IsLoading && main.Left.CurrentPath == "/initial");

            Assert.Equal(string.Empty, main.Left.SortColumnId);
            Assert.Equal(SortDirection.Ascending, main.Left.SortDirection);

            // Start slow navigation while sort is Name Ascending.
            var slowSortCall = provider.BlockPath("/sortable", honorCancellation: true);
            main.Left.NavigateToPath("/sortable");
            WaitUntil(() => slowSortCall.Entered.Task.IsCompleted && main.Left.IsLoading);

            // User clicks Size header while listing is still in flight -> Size Descending (Size's default).
            main.Left.ToggleSort(FileColumnIds.Size);
            Assert.Equal(FileColumnIds.Size, main.Left.SortColumnId);
            Assert.Equal(SortDirection.Descending, main.Left.SortDirection);

            // Build enough entries to verify off-UI-thread materialization + sorting cleanly.
            var entries = new List<FileOrDirectory>
            {
                MakeFile("/sortable", "big.txt", 10_000),
                MakeFile("/sortable", "alpha.txt", 50),
                MakeFile("/sortable", "mid.txt", 500),
            };
            for (var i = 0; i < 300; i++)
            {
                entries.Add(MakeFile("/sortable", $"filler_{i:D3}.bin", 1_000 + i));
            }

            slowSortCall.Release(entries);
            WaitUntil(() => !main.Left.IsLoading && main.Left.CurrentPath == "/sortable");

            var nonParentNames = main.Left.Files
                .Where(f => f is not ParentDirectoryFileViewModel)
                .Select(f => f.Name)
                .ToArray();

            Assert.Equal(303, nonParentNames.Length);
            Assert.Equal("big.txt", nonParentNames[0]);   // size 10,000
            Assert.Equal("mid.txt", nonParentNames[^2]);  // size 500
            Assert.Equal("alpha.txt", nonParentNames[^1]); // size 50

            // Also test sort change to Ascending while another listing is in flight.
            var secondSortCall = provider.BlockPath("/sortable-asc", honorCancellation: true);
            main.Left.NavigateToPath("/sortable-asc");
            WaitUntil(() => secondSortCall.Entered.Task.IsCompleted && main.Left.IsLoading);

            main.Left.ToggleSort(FileColumnIds.Size); // now Ascending
            Assert.Equal(SortDirection.Ascending, main.Left.SortDirection);

            secondSortCall.Release(
            [
                MakeFile("/sortable-asc", "small.txt", 10),
                MakeFile("/sortable-asc", "large.txt", 9_000),
                MakeFile("/sortable-asc", "medium.txt", 400),
            ]);
            WaitUntil(() => !main.Left.IsLoading && main.Left.CurrentPath == "/sortable-asc");

            var ascNames = main.Left.Files
                .Where(f => f is not ParentDirectoryFileViewModel)
                .Select(f => f.Name)
                .ToArray();
            Assert.Equal(["small.txt", "medium.txt", "large.txt"], ascNames);
        });
    }

    [Fact]
    public async Task AwaitNavigationMethods_CompleteOnlyAfterUiListingStateIsApplied()
    {
        await _avalonia.OnUiThreadAsync(async () =>
        {
            var provider = new ControllableListingProvider();
            provider.SetImmediate("/initial", [MakeFile("/initial", "init.txt")]);
            provider.SetImmediate("/small", [MakeFile("/small", "a.txt"), MakeFile("/small", "b.txt")]);
            var largeEntries = Enumerable.Range(0, 300)
                .Select(i => MakeFile("/large", $"entry-{i:D3}.txt"))
                .ToList();
            provider.SetImmediate("/large", largeEntries);

            using var main = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null, alreadyConnected: true);
            WaitUntil(() => !main.Left.IsLoading && main.Left.CurrentPath == "/initial");

            // 1. Awaiting navigation methods from the UI thread for small (< 256) and large (>= 256)
            // directories: state must already be applied the instant await returns without extra RunJobs().
            await main.Left.RestoreTabsAsync([new SavedTab("/small", IsActive: true)]);
            Assert.False(main.Left.IsLoading);
            Assert.False(main.Left.IsDelayedLoadingVisible);
            Assert.Equal("/small", main.Left.CurrentPath);
            Assert.Equal(["a.txt", "b.txt"], main.Left.Files.Where(f => f is not ParentDirectoryFileViewModel).Select(f => f.Name).ToArray());

            await main.Left.NavigateToRewrittenPathWithoutFocusAsync("/large", clearFilter: true);
            Assert.False(main.Left.IsLoading);
            Assert.False(main.Left.IsDelayedLoadingVisible);
            Assert.Equal("/large", main.Left.CurrentPath);
            Assert.Equal(300, main.Left.Files.Count(f => f is not ParentDirectoryFileViewModel));

            // 2. Awaiting from a background thread (CheckAccess() == false) forces
            // await Dispatcher.UIThread.InvokeAsync(...) for both < 256 and >= 256 entries.
            provider.SetImmediate("/small", [MakeFile("/small", "reloaded-1.txt"), MakeFile("/small", "reloaded-2.txt"), MakeFile("/small", "reloaded-3.txt")]);
            await main.Left.NavigateToRewrittenPathWithoutFocusAsync("/small", clearFilter: true);

            var bgSmall = Task.Run(async () =>
            {
                await main.Left.RefreshWithoutFocusAsync();
                return (
                    main.Left.IsLoading,
                    main.Left.IsDelayedLoadingVisible,
                    main.Left.CurrentPath,
                    Names: main.Left.Files.Where(f => f is not ParentDirectoryFileViewModel).Select(f => f.Name).ToArray());
            });
            WaitUntil(() => bgSmall.IsCompleted);
            var smallSnapshot = await bgSmall;
            Assert.False(smallSnapshot.IsLoading);
            Assert.False(smallSnapshot.IsDelayedLoadingVisible);
            Assert.Equal("/small", smallSnapshot.CurrentPath);
            Assert.Equal(["reloaded-1.txt", "reloaded-2.txt", "reloaded-3.txt"], smallSnapshot.Names);

            provider.SetImmediate("/large", Enumerable.Range(0, 320).Select(i => MakeFile("/large", $"bg-{i:D3}.txt")).ToList());
            var bgNavigateLarge = Task.Run(async () =>
            {
                await main.Left.NavigateToRewrittenPathWithoutFocusAsync("/large", clearFilter: true);
                return (
                    main.Left.IsLoading,
                    main.Left.IsDelayedLoadingVisible,
                    main.Left.CurrentPath,
                    Count: main.Left.Files.Count(f => f is not ParentDirectoryFileViewModel));
            });
            WaitUntil(() => bgNavigateLarge.IsCompleted);
            var largeSnapshot = await bgNavigateLarge;
            Assert.False(largeSnapshot.IsLoading);
            Assert.False(largeSnapshot.IsDelayedLoadingVisible);
            Assert.Equal("/large", largeSnapshot.CurrentPath);
            Assert.Equal(320, largeSnapshot.Count);
        });
    }

    private sealed class RecordingDialogService : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();

        public List<object> ShownDialogs { get; } = [];

        public IDialogManager DialogManager => _inner.DialogManager;

        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel)
            => ShownDialogs.Add(viewModel);

        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel)
            => ShownDialogs.Add(viewModel);

        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult<bool?>(false);
        }

        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult<bool?>(false);
        }

        public bool Activate(INotifyPropertyChanged viewModel) => false;

        public bool Close(INotifyPropertyChanged viewModel) => false;

        public object CreateViewModel(System.Type type) => _inner.CreateViewModel(type);

        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    private sealed class ControllableListingProvider : FakeFileProvider
    {
        public ControllableListingProvider() : base([]) { }
        public sealed class BlockedCall(bool honorCancellation)
        {
            public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<IReadOnlyList<FileOrDirectory>> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token { get; private set; }
            public bool HonorCancellation { get; } = honorCancellation;

            public void BindToken(CancellationToken token)
            {
                Token = token;
                if (HonorCancellation)
                {
                    token.Register(() => Completion.TrySetCanceled(token));
                }
            }

            public void Release(IReadOnlyList<FileOrDirectory> entries) => Completion.TrySetResult(entries);
        }

        private readonly ConcurrentDictionary<string, Func<string, CancellationToken, Task<DirectoryListing>>> _immediate = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ConcurrentQueue<BlockedCall>> _blocked = new(StringComparer.Ordinal);
        private readonly List<(CancellationToken Token, TaskCompletionSource<string> Tcs)> _pendingDefaults = [];
        private readonly object _defaultLock = new();

        public bool HoldDefaultPath { get; set; }
        public int GetDefaultPathCalls { get; private set; }
        public int DefaultPathEnteredCount { get; private set; }
        public IReadOnlyList<(CancellationToken Token, TaskCompletionSource<string> Tcs)> DefaultPathCalls
        {
            get
            {
                lock (_defaultLock)
                {
                    return _pendingDefaults.ToList();
                }
            }
        }

        public void SetImmediate(string path, IReadOnlyList<FileOrDirectory> entries)
        {
            _immediate[path] = (p, _) => Task.FromResult(
                new DirectoryListing(p, FileSystemPath.GetParentDirectory(p), entries));
        }

        public void SetImmediate(string path, Func<string, CancellationToken, Task<DirectoryListing>> handler)
        {
            _immediate[path] = handler;
        }

        public BlockedCall BlockPath(string path, bool honorCancellation)
        {
            var call = new BlockedCall(honorCancellation);
            _blocked.GetOrAdd(path, _ => new ConcurrentQueue<BlockedCall>()).Enqueue(call);
            return call;
        }

        public void ReleaseDefaultPaths(string path)
        {
            lock (_defaultLock)
            {
                foreach (var (_, tcs) in _pendingDefaults)
                {
                    tcs.TrySetResult(path);
                }
            }
        }

        public override Task<string> GetDefaultPath(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GetDefaultPathCalls++;

            if (!HoldDefaultPath)
            {
                return Task.FromResult("/initial");
            }

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            lock (_defaultLock)
            {
                DefaultPathEnteredCount++;
                _pendingDefaults.Add((cancellationToken, tcs));
            }
            return tcs.Task;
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

            if (_immediate.TryGetValue(fullPath, out var handler))
            {
                return await handler(fullPath, cancellationToken);
            }

            return await base.GetDirectoryListing(fullPath, cancellationToken);
        }
    }
}
