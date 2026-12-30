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
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.UI.Commands;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Covers <c>Ctrl+R</c>/<c>Cmd+R</c> directory refresh and verifies all navigation commands
/// (Back, Forward, Refresh, Folder History, Bookmarks, and Drive Picker) are registered and
/// runnable from the <see cref="CommandPaletteViewModel"/>.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class NavigationRefreshAndPaletteTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public NavigationRefreshAndPaletteTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
    }

    [Fact]
    public void CtrlR_RefreshesActivePaneListing_PreservesFilterAndHistory()
    {
        var provider = CreateMutableProvider();

        var (rightPath, leftPath, hasBetaBefore, hasBetaAfter, filterAfter, canGoBack, canGoForward, historyCount, workFetches, rightFetchesAfterRefresh) =
            _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
                var view = new MainView { DataContext = vm, Width = 1000, Height = 560 };
                view.Show();

                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                vm.Right.NavigateToPath("/other");
                WaitUntil(() => vm.Right.CurrentPath == "/other" && !vm.Right.IsLoading);

                // Navigate Left through /foo/bar -> /work -> /work/sub -> back to /work
                vm.Left.NavigateToPath("/work");
                WaitUntil(() => vm.Left.CurrentPath == "/work" && !vm.Left.IsLoading);
                vm.Left.NavigateToPath("/work/sub");
                WaitUntil(() => vm.Left.CurrentPath == "/work/sub" && !vm.Left.IsLoading);
                vm.Left.GoBack();
                WaitUntil(() => vm.Left.CurrentPath == "/work" && !vm.Left.IsLoading);

                Assert.True(vm.Left.HandleText("txt"));
                Dispatcher.UIThread.RunJobs();
                var betaBefore = vm.Left.Files.Any(f => f.Name == "beta.txt");

                // Focus Left pane file list and mutate provider contents behind /work.
                var leftList = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
                    .GetVisualDescendants().OfType<CustomFilesView>().Single();
                leftList.Focus();
                Dispatcher.UIThread.RunJobs();

                var otherFetchesBefore = provider.GetFetchCount("/other");
                var workFetchesBefore = provider.GetFetchCount("/work");
                provider.SetDirectoryEntries("/work",
                [
                    provider.Dir("/work/sub", "sub"),
                    provider.File("/work/alpha.txt"),
                    provider.File("/work/beta.txt"),
                    provider.File("/work/notes.md"),
                ]);

                view.KeyPress(Key.R, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.R, null);
                WaitUntil(() => provider.GetFetchCount("/work") > workFetchesBefore && !vm.Left.IsLoading);
                Dispatcher.UIThread.RunJobs();

                var betaAfter = vm.Left.Files.Any(f => f.Name == "beta.txt");
                var alphaStillMatchesFilter = vm.Left.Files.Any(f => f.Name == "alpha.txt");
                var mdFilteredOut = vm.Left.Files.Any(f => f.Name == "notes.md");
                Assert.True(alphaStillMatchesFilter);
                Assert.False(mdFilteredOut);

                var res = (
                    vm.Right.CurrentPath,
                    vm.Left.CurrentPath,
                    betaBefore,
                    betaAfter,
                    vm.Left.Filter,
                    vm.Left.CanGoBack,
                    vm.Left.CanGoForward,
                    vm.Left.HistoryItems.Count,
                    provider.GetFetchCount("/work") - workFetchesBefore,
                    provider.GetFetchCount("/other") - otherFetchesBefore);

                view.Close();
                return res;
            });

        Assert.Equal("/other", rightPath);
        Assert.Equal("/work", leftPath);
        Assert.False(hasBetaBefore);
        Assert.True(hasBetaAfter);
        Assert.Equal("txt", filterAfter);
        Assert.True(canGoBack);
        Assert.True(canGoForward);
        Assert.Equal(3, historyCount);
        Assert.Equal(1, workFetches);
        Assert.Equal(0, rightFetchesAfterRefresh);
    }

    [Fact]
    public void NavigationCommands_AreDiscoverableAndExecutableInCommandPalette()
    {
        var provider = CreateMutableProvider();
        var (listedIds, pathAfterBack, pathAfterForward, hasGammaAfterRefresh, bookmarkedAfterToggle,
            bookmarksOpened, drivePickerOpened, historyRequested) =
            _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/foo/bar");

                var historyEvents = 0;
                vm.Left.HistoryPopupRequested += (_, _) => historyEvents++;

                vm.Left.NavigateToPath("/work");
                WaitUntil(() => vm.Left.CurrentPath == "/work" && !vm.Left.IsLoading);

                // Check all navigation commands are listed in the Command Palette.
                vm.Palette.Open();
                var allIds = vm.Palette.Items.Select(item => item.Command.Id).ToHashSet(StringComparer.Ordinal);
                vm.Palette.Close();

                // 1. Run "Back" via palette -> moves back to /foo/bar.
                RunExactPaletteCommand(vm, CommandIds.NavigateBack, "back");
                WaitUntil(() => vm.Left.CurrentPath == "/foo/bar" && !vm.Left.IsLoading);
                var backPath = vm.Left.CurrentPath;

                // 2. Run "Forward" via palette -> moves forward to /work.
                RunExactPaletteCommand(vm, CommandIds.NavigateForward, "forward");
                WaitUntil(() => vm.Left.CurrentPath == "/work" && !vm.Left.IsLoading);
                var forwardPath = vm.Left.CurrentPath;

                // 3. Mutate /work and run "Refresh" via palette -> picks up gamma.txt.
                var fetchesBefore = provider.GetFetchCount("/work");
                provider.SetDirectoryEntries("/work",
                [
                    provider.File("/work/alpha.txt"),
                    provider.File("/work/gamma.txt"),
                ]);
                RunExactPaletteCommand(vm, CommandIds.Refresh, "refresh");
                WaitUntil(() => provider.GetFetchCount("/work") > fetchesBefore && !vm.Left.IsLoading);
                var hasGamma = vm.Left.Files.Any(f => f.Name == "gamma.txt");

                // 4. Run "Toggle bookmark" via palette.
                Assert.False(vm.Left.IsCurrentPathBookmarked);
                RunExactPaletteCommand(vm, CommandIds.ToggleBookmark, "toggle bookmark");
                var toggled = vm.Left.IsCurrentPathBookmarked;

                // 5. Run "Show bookmarks" via palette -> closes palette and opens Bookmarks overlay.
                RunExactPaletteCommand(vm, CommandIds.ShowBookmarks, "show bookmarks");
                var bmOpen = vm.Bookmarks.IsOpen && !vm.Palette.IsOpen;
                vm.Bookmarks.Close();

                // 6. Run "Select drive for left pane" via palette -> closes palette and opens DrivePicker for Left.
                RunExactPaletteCommand(vm, CommandIds.ShowLeftDrivePicker, "drive for left");
                WaitUntil(() => vm.DrivePicker.IsOpen && !vm.DrivePicker.IsLoading);
                var dpOpen = vm.DrivePicker.IsOpen && !vm.Palette.IsOpen && vm.DrivePicker.Title == "Select Drive — Left";
                vm.DrivePicker.Close();

                // 7. Run "Show folder history" via palette -> closes palette and requests history popup.
                RunExactPaletteCommand(vm, CommandIds.ShowHistory, "folder history");
                var histClosedPalette = !vm.Palette.IsOpen && historyEvents == 1;

                return (allIds, backPath, forwardPath, hasGamma, toggled, bmOpen, dpOpen, histClosedPalette);
            });

        var expectedNavigationIds = new[]
        {
            CommandIds.NavigateBack,
            CommandIds.NavigateForward,
            CommandIds.Refresh,
            CommandIds.ShowHistory,
            CommandIds.ShowBookmarks,
            CommandIds.ToggleBookmark,
            CommandIds.ShowLeftDrivePicker,
            CommandIds.ShowRightDrivePicker,
            CommandIds.ShowDrivePicker,
        };
        foreach (var id in expectedNavigationIds)
        {
            Assert.Contains(id, listedIds);
        }

        Assert.Equal("/foo/bar", pathAfterBack);
        Assert.Equal("/work", pathAfterForward);
        Assert.True(hasGammaAfterRefresh);
        Assert.True(bookmarkedAfterToggle);
        Assert.True(bookmarksOpened);
        Assert.True(drivePickerOpened);
        Assert.True(historyRequested);
    }

    private static void RunExactPaletteCommand(MainViewModel vm, string expectedId, string query)
    {
        vm.Palette.Open();
        vm.Palette.Query = query;
        var idx = vm.Palette.Items.ToList().FindIndex(i => i.Command.Id == expectedId);
        Assert.True(idx >= 0, $"Expected palette query '{query}' to surface command '{expectedId}'.");
        vm.Palette.SelectedIndex = idx;
        Assert.True(vm.Palette.RunSelected(), $"Expected palette command '{expectedId}' to be executable.");
    }

    private static MutableTreeProvider CreateMutableProvider()
    {
        var provider = new MutableTreeProvider();
        provider.SetDirectoryEntries("/foo/bar", [provider.Dir("/work", "work")]);
        provider.SetDirectoryEntries("/work",
        [
            provider.Dir("/work/sub", "sub"),
            provider.File("/work/alpha.txt"),
            provider.File("/work/notes.md"),
        ]);
        provider.SetDirectoryEntries("/work/sub", []);
        provider.SetDirectoryEntries("/other", [provider.File("/other/readme.txt")]);
        return provider;
    }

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

    private sealed class MutableTreeProvider : FakeFileProvider
    {
        private readonly Timestamp _now = Timestamp.FromDateTime(new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc));
        private readonly Dictionary<string, List<FileOrDirectory>> _map = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _fetches = new(StringComparer.Ordinal);

        public MutableTreeProvider() : base([])
        {
            Drives =
            [
                new DriveVolume("/", "/", "Root", "Fixed", 100_000_000_000L, 40_000_000_000L, true),
            ];
        }

        public FileOrDirectory Dir(string fullPath, string name) => new()
        {
            Name = name,
            FullPath = fullPath,
            LastWriteTime = _now,
            Directory = new CrabCommander.Directory(),
        };

        public FileOrDirectory File(string fullPath) => new()
        {
            Name = System.IO.Path.GetFileName(fullPath),
            FullPath = fullPath,
            LastWriteTime = _now,
            File = new PlainFile { SizeBytes = 128 },
        };

        public void SetDirectoryEntries(string fullPath, List<FileOrDirectory> entries)
            => _map[fullPath] = entries;

        public int GetFetchCount(string fullPath)
            => _fetches.TryGetValue(fullPath, out var count) ? count : 0;

        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        {
            _fetches[fullPath] = GetFetchCount(fullPath) + 1;
            return Task.FromResult<IEnumerable<FileOrDirectory>>(
                _map.TryGetValue(fullPath, out var list) ? list : []);
        }
    }
}
