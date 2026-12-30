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
using System.ComponentModel;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Preview;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Verifies that activating a file (via command, <c>HandleEnter</c>, pressing <c>Enter</c>, or
/// double-clicking in <see cref="CustomFilesView"/>) opens local files via
/// <see cref="IShellFileOpener"/>, preserves cursor placement on the opened file, keeps directories
/// navigating and resetting cursor to row 0, and rejects non-local files or open errors cleanly.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class OpenFileActivationTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public OpenFileActivationTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    private sealed class RecordingShellFileOpener : IShellFileOpener
    {
        private readonly object _gate = new();
        private readonly List<(int ExpectedCount, TaskCompletionSource<bool> Tcs)> _waiters = [];

        public List<string> OpenedPaths { get; } = [];
        public Func<string, Exception>? FailureFactory { get; init; }
        public Func<string, Task>? AsyncOpenHandler { get; init; }

        public void Open(string fullPath)
        {
            if (FailureFactory is not null)
            {
                throw FailureFactory(fullPath);
            }

            List<TaskCompletionSource<bool>> completed = [];
            lock (_gate)
            {
                OpenedPaths.Add(fullPath);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (OpenedPaths.Count >= _waiters[i].ExpectedCount)
                    {
                        completed.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            foreach (var tcs in completed)
            {
                tcs.TrySetResult(true);
            }
        }

        public Task OpenAsync(string fullPath, CancellationToken cancellationToken = default)
        {
            if (AsyncOpenHandler is not null)
            {
                return AsyncOpenHandler(fullPath);
            }

            Open(fullPath);
            return Task.CompletedTask;
        }

        public Task WaitForOpenCountAsync(int expectedCount, int timeoutMs = 4000)
        {
            TaskCompletionSource<bool> waiter;
            lock (_gate)
            {
                if (OpenedPaths.Count >= expectedCount)
                {
                    return Task.CompletedTask;
                }

                waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((expectedCount, waiter));
            }

            return waiter.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }
    }

    private sealed class RecordingDialogService : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();
        private readonly object _gate = new();
        private readonly List<(int ExpectedCount, TaskCompletionSource<bool> Tcs)> _waiters = [];

        public List<object> ShownDialogs { get; } = [];

        public IDialogManager DialogManager => _inner.DialogManager;

        private void RecordDialog(object viewModel)
        {
            List<TaskCompletionSource<bool>> completed = [];
            lock (_gate)
            {
                ShownDialogs.Add(viewModel);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (ShownDialogs.Count >= _waiters[i].ExpectedCount)
                    {
                        completed.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            foreach (var tcs in completed)
            {
                tcs.TrySetResult(true);
            }
        }

        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel)
            => RecordDialog(viewModel);

        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel)
            => RecordDialog(viewModel);

        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            RecordDialog(viewModel);
            return Task.FromResult<bool?>(false);
        }

        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            RecordDialog(viewModel);
            return Task.FromResult<bool?>(false);
        }

        public Task WaitForDialogCountAsync(int expectedCount, int timeoutMs = 4000)
        {
            TaskCompletionSource<bool> waiter;
            lock (_gate)
            {
                if (ShownDialogs.Count >= expectedCount)
                {
                    return Task.CompletedTask;
                }

                waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((expectedCount, waiter));
            }

            return waiter.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }

        public bool Activate(INotifyPropertyChanged viewModel) => false;

        public bool Close(INotifyPropertyChanged viewModel) => false;

        public object CreateViewModel(System.Type type) => _inner.CreateViewModel(type);

        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    private sealed class TreeFileProvider(
        IReadOnlyDictionary<string, List<FileOrDirectory>> directories,
        IEnumerable<FileOrDirectory> defaultEntries)
        : FakeFileProvider(defaultEntries)
    {
        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        {
            return directories.TryGetValue(fullPath, out var list)
                ? Task.FromResult<IEnumerable<FileOrDirectory>>(list)
                : base.GetFiles(fullPath);
        }
    }

    private static FakeFileProvider CreateTreeProvider()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        List<FileOrDirectory> workspaceEntries =
        [
            new FileOrDirectory
            {
                Name = "docs",
                FullPath = "/workspace/docs",
                LastWriteTime = now,
                Directory = new CrabCommander.Directory(),
            },
            new FileOrDirectory
            {
                Name = "alpha.txt",
                FullPath = "/workspace/alpha.txt",
                LastWriteTime = now,
                File = new PlainFile { SizeBytes = 10 },
            },
            new FileOrDirectory
            {
                Name = "report.pdf",
                FullPath = "/workspace/report.pdf",
                LastWriteTime = now,
                File = new PlainFile { SizeBytes = 2048 },
            },
        ];

        List<FileOrDirectory> docsEntries =
        [
            new FileOrDirectory
            {
                Name = "guide.md",
                FullPath = "/workspace/docs/guide.md",
                LastWriteTime = now,
                File = new PlainFile { SizeBytes = 128 },
            },
        ];

        return new TreeFileProvider(
            new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
            {
                ["/foo/bar"] = workspaceEntries,
                ["/workspace"] = workspaceEntries,
                ["/workspace/docs"] = docsEntries,
            },
            workspaceEntries);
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

    private static CustomFilesView FindFilesView(MainView view, string paneName) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == paneName)
            .GetVisualDescendants().OfType<CustomFilesView>().Single();

    private static Point RowCenterInWindow(CustomFilesView filesView, int rowIndex, Window window)
    {
        var y = (rowIndex + 0.5) * filesView.RowHeight;
        var x = Math.Max(16, filesView.Bounds.Width / 2);
        return filesView.TranslatePoint(new Point(x, y), window)
            ?? throw new InvalidOperationException("CustomFilesView is not attached to MainView.");
    }

    [Fact]
    public async Task Activating_a_local_file_calls_shell_opener_and_stays_in_current_directory()
    {
        var provider = CreateTreeProvider();
        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, shellFileOpener: opener);

        var listing = await provider.GetFiles("/workspace");
        vm.Left.SetListing("/workspace", listing);

        var report = vm.Left.Files.Single(f => f.Name == "report.pdf");
        report.Activated!.Execute(report);

        Assert.Equal(new[] { "/workspace/report.pdf" }, opener.OpenedPaths);
        Assert.Equal("/workspace", vm.Left.CurrentPath);
        Assert.Empty(dialogs.ShownDialogs);
    }

    [Fact]
    public async Task HandleEnter_on_a_picked_local_file_calls_shell_opener()
    {
        var provider = CreateTreeProvider();
        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, shellFileOpener: opener);

        vm.Left.SetListing("/workspace", await provider.GetFiles("/workspace"));
        var alpha = vm.Left.Files.Single(f => f.Name == "alpha.txt");
        vm.Left.PickedItems = new SimpleQueryAdaptor<FileViewModel>(() => [alpha]);

        Assert.True(vm.Left.HandleEnter());
        Assert.Equal(new[] { "/workspace/alpha.txt" }, opener.OpenedPaths);
        Assert.Empty(dialogs.ShownDialogs);
    }

    [Theory]
    [InlineData("mock")]
    [InlineData("ssh://neo@build.example.com:22")]
    public async Task Activating_a_remote_or_mock_file_does_not_invoke_local_shell_opener_and_reports_failure(string serverKey)
    {
        var provider = CreateTreeProvider();
        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: serverKey, shellFileOpener: opener);

        vm.Left.SetListing("/workspace", await provider.GetFiles("/workspace"));
        var report = vm.Left.Files.Single(f => f.Name == "report.pdf");
        report.Activated!.Execute(report);

        Assert.Empty(opener.OpenedPaths);
        var errorDialog = Assert.IsType<ErrorDialogViewModel>(Assert.Single(dialogs.ShownDialogs));
        Assert.Equal("Cannot open file", errorDialog.Title);
        Assert.Contains("report.pdf", errorDialog.Summary);
    }

    [Fact]
    public async Task When_shell_opener_throws_PaneViewModel_shows_error_dialog_instead_of_crashing()
    {
        var provider = CreateTreeProvider();
        var opener = new RecordingShellFileOpener
        {
            FailureFactory = path => new Win32Exception($"No application associated with {path}"),
        };
        var dialogs = new RecordingDialogService();
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, shellFileOpener: opener);

        vm.Left.SetListing("/workspace", await provider.GetFiles("/workspace"));
        var report = vm.Left.Files.Single(f => f.Name == "report.pdf");
        report.Activated!.Execute(report);

        Assert.Empty(opener.OpenedPaths);
        var errorDialog = Assert.IsType<ErrorDialogViewModel>(Assert.Single(dialogs.ShownDialogs));
        Assert.Equal("Could not open file", errorDialog.Title);
        Assert.Contains("report.pdf", errorDialog.Summary);
        Assert.Contains("No application associated", errorDialog.Summary);
    }

    [Fact]
    public void Pressing_Enter_on_a_file_opens_it_and_keeps_cursor_on_that_file()
    {
        var opener = new RecordingShellFileOpener();

        var (pickedBefore, pickedAfter, navPathAfterDir, pickedAfterDir) = _avalonia.OnUiThread(() =>
        {
            var provider = CreateTreeProvider();
            var dialogs = new RecordingDialogService();
            using var vm = new MainViewModel(
                provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
                serverKey: ServerScopeKey.Local, shellFileOpener: opener);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 4);
            var filesView = FindFilesView(view, "LeftPane");
            filesView.Focus();
            Dispatcher.UIThread.RunJobs();

            // Move cursor down past "..", "docs", "alpha.txt" to "report.pdf" (row 3).
            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Dispatcher.UIThread.RunJobs();

            var before = filesView.PickedItems.GetItems().Single().Name;
            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            var after = filesView.PickedItems.GetItems().Single().Name;

            // Now move up to "docs" (row 1) and press Enter: directories still navigate and reset cursor to row 0.
            view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("docs", filesView.PickedItems.GetItems().Single().Name);

            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            WaitUntil(() => vm.Left.CurrentPath == "/workspace/docs" && !vm.Left.IsLoading && vm.Left.Files.Count == 2);
            var afterDir = filesView.PickedItems.GetItems().Single().Name;

            view.Close();
            return (before, after, vm.Left.CurrentPath, afterDir);
        });

        Assert.Equal("report.pdf", pickedBefore);
        Assert.Equal("report.pdf", pickedAfter);
        Assert.Equal(new[] { "/workspace/report.pdf" }, opener.OpenedPaths);
        Assert.Equal("/workspace/docs", navPathAfterDir);
        Assert.Equal("..", pickedAfterDir);
    }

    [Fact]
    public void Double_clicking_a_file_opens_it_and_keeps_cursor_on_that_file()
    {
        var opener = new RecordingShellFileOpener();

        var (pickedAfterFile, cursorAfterMove, pickedAfterMove, navPathAfterDir, pickedAfterDir) = _avalonia.OnUiThread(() =>
        {
            var provider = CreateTreeProvider();
            var dialogs = new RecordingDialogService();
            using var vm = new MainViewModel(
                provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
                serverKey: ServerScopeKey.Local, shellFileOpener: opener);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 4);
            var filesView = FindFilesView(view, "LeftPane");

            var reportIndex = vm.Left.Files.ToList().FindIndex(f => f.Name == "report.pdf");
            Assert.True(reportIndex > 0);
            var reportPoint = RowCenterInWindow(filesView, reportIndex, view);

            // Double-click "report.pdf".
            view.MouseDown(reportPoint, MouseButton.Left);
            view.MouseUp(reportPoint, MouseButton.Left);
            view.MouseDown(reportPoint, MouseButton.Left);
            view.MouseUp(reportPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var afterFile = filesView.PickedItems.GetItems().Single().Name;

            // Move cursor up to verify double-clicking "report.pdf" did not leave it in _selectedIndices.
            view.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Dispatcher.UIThread.RunJobs();
            var movedCursor = filesView.CursorItem?.Name;
            var movedPicked = filesView.PickedItems.GetItems().Select(f => f.Name).ToArray();

            // Double-click "docs" directory: resets cursor to index 0 and navigates into docs.
            var docsIndex = vm.Left.Files.ToList().FindIndex(f => f.Name == "docs");
            var docsPoint = RowCenterInWindow(filesView, docsIndex, view);
            view.MouseDown(docsPoint, MouseButton.Left);
            view.MouseUp(docsPoint, MouseButton.Left);
            view.MouseDown(docsPoint, MouseButton.Left);
            view.MouseUp(docsPoint, MouseButton.Left);
            WaitUntil(() => vm.Left.CurrentPath == "/workspace/docs" && !vm.Left.IsLoading && vm.Left.Files.Count == 2);
            var afterDir = filesView.PickedItems.GetItems().Single().Name;

            view.Close();
            return (afterFile, movedCursor, movedPicked, vm.Left.CurrentPath, afterDir);
        });

        Assert.Equal("report.pdf", pickedAfterFile);
        Assert.Equal("alpha.txt", cursorAfterMove);
        Assert.Equal(["alpha.txt"], pickedAfterMove);
        Assert.Equal(new[] { "/workspace/report.pdf" }, opener.OpenedPaths);
        Assert.Equal("/workspace/docs", navPathAfterDir);
        Assert.Equal("..", pickedAfterDir);
    }

    [Fact]
    public async Task FileOpenCommand_IsRegisteredInCommandRegistry_AndOpensSelectedFile()
    {
        var provider = CreateTreeProvider();
        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, shellFileOpener: opener);

        vm.Left.SetListing("/empty", [], parentPath: null);
        Assert.False(vm.Left.HasActivatableItem);
        var descriptor = vm.Commands.Get(CommandIds.OpenFile);
        Assert.Same(vm.OpenFileCommand, descriptor.Command);
        Assert.False(descriptor.IsEnabled);

        var listing = await provider.GetFiles("/workspace");
        vm.Left.SetListing("/workspace", listing);
        var report = vm.Left.Files.Single(f => f.Name == "report.pdf");
        vm.Left.CursorItem = report;

        Assert.True(vm.Left.HasActivatableItem);
        Assert.True(descriptor.IsEnabled);

        descriptor.Execute();
        await opener.WaitForOpenCountAsync(1);

        vm.Palette.Open();
        vm.Palette.Query = "Open";
        var openIndex = vm.Palette.Items.ToList().FindIndex(item => item.Command.Id == CommandIds.OpenFile);
        Assert.True(openIndex >= 0);
        vm.Palette.SelectedIndex = openIndex;
        Assert.True(vm.Palette.RunSelected());
        await opener.WaitForOpenCountAsync(2);

        Assert.Equal(new[] { "/workspace/report.pdf", "/workspace/report.pdf" }, opener.OpenedPaths);
        Assert.Empty(dialogs.ShownDialogs);
    }

    [Fact]
    public async Task HandleEnter_WhenMultipleItemsSelected_ShowsDialogAndDoesNotLaunch()
    {
        var provider = CreateTreeProvider();
        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, shellFileOpener: opener);

        var focusTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Left.FocusRequested += (_, _) => focusTcs.TrySetResult(true);

        var listing = await provider.GetFiles("/workspace");
        vm.Left.SetListing("/workspace", listing);
        var alpha = vm.Left.Files.Single(f => f.Name == "alpha.txt");
        var report = vm.Left.Files.Single(f => f.Name == "report.pdf");
        vm.Left.PickedItems = new SimpleQueryAdaptor<FileViewModel>(() => [alpha, report]);

        Assert.True(vm.Left.HandleEnter());
        await dialogs.WaitForDialogCountAsync(1);
        await focusTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Empty(opener.OpenedPaths);
        var failureDialog = Assert.IsType<OperationFailureDialogViewModel>(Assert.Single(dialogs.ShownDialogs));
        Assert.Equal("Open", failureDialog.Title);
        Assert.Equal("Cannot open multiple items", failureDialog.Headline);
        Assert.Contains("2 items selected", failureDialog.Summary);
        Assert.Empty(failureDialog.Failures);
    }

    [Fact]
    public void Activating_macOS_AppBundle_LaunchesBundleInsteadOfNavigatingIntoIt()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        var bundleEntry = new FileOrDirectory
        {
            Name = "Notes.app",
            FullPath = "/Applications/Notes.app",
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };
        var provider = new FakeFileProvider([bundleEntry]);
        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, shellFileOpener: opener);

        vm.Left.IsMacOsForLaunch = true;
        vm.Left.SetListing("/Applications", [bundleEntry]);
        var bundleVm = vm.Left.Files.Single(f => f.Name == "Notes.app");
        bundleVm.Activated!.Execute(bundleVm);

        Assert.Equal(new[] { "/Applications/Notes.app" }, opener.OpenedPaths);
        Assert.Equal("/Applications", vm.Left.CurrentPath);
        Assert.Empty(dialogs.ShownDialogs);
    }

    [Fact]
    public void CustomFilesView_EnterAndDoubleClick_OnMacOsAppBundle_LaunchesAndPreservesCursor()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        FileOrDirectory[] entries =
        [
            new FileOrDirectory
            {
                Name = "docs",
                FullPath = "/workspace/docs",
                LastWriteTime = now,
                Directory = new CrabCommander.Directory(),
            },
            new FileOrDirectory
            {
                Name = "Notes.app",
                FullPath = "/workspace/Notes.app",
                LastWriteTime = now,
                Directory = new CrabCommander.Directory(),
            },
            new FileOrDirectory
            {
                Name = "alpha.txt",
                FullPath = "/workspace/alpha.txt",
                LastWriteTime = now,
                File = new PlainFile { SizeBytes = 10 },
            },
        ];

        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();

        var (cursorAfterEnter, pathAfterEnter, cursorAfterDoubleClick, pathAfterDoubleClick) = _avalonia.OnUiThread(() =>
        {
            var provider = new TreeFileProvider(
                new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
                {
                    ["/foo/bar"] = entries.ToList(),
                    ["/workspace"] = entries.ToList(),
                },
                entries);
            using var vm = new MainViewModel(
                provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
                serverKey: ServerScopeKey.Local, shellFileOpener: opener);
            vm.Left.IsMacOsForLaunch = true;

            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 4);
            var filesView = FindFilesView(view, "LeftPane");
            filesView.Focus();
            Dispatcher.UIThread.RunJobs();

            var notesIndex = vm.Left.Files.ToList().FindIndex(f => f.Name == "Notes.app");
            Assert.True(notesIndex > 0);
            for (var i = 0; i < notesIndex; i++)
            {
                view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Notes.app", filesView.CursorItem?.Name);

            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            WaitUntil(() => opener.OpenedPaths.Count == 1);
            var afterEnterCursor = filesView.CursorItem?.Name;
            var afterEnterPath = vm.Left.CurrentPath;

            var notesPoint = RowCenterInWindow(filesView, notesIndex, view);
            view.MouseDown(notesPoint, MouseButton.Left);
            view.MouseUp(notesPoint, MouseButton.Left);
            view.MouseDown(notesPoint, MouseButton.Left);
            view.MouseUp(notesPoint, MouseButton.Left);
            WaitUntil(() => opener.OpenedPaths.Count == 2);
            var afterDblCursor = filesView.CursorItem?.Name;
            var afterDblPath = vm.Left.CurrentPath;

            view.Close();
            return (afterEnterCursor, afterEnterPath, afterDblCursor, afterDblPath);
        });

        Assert.Equal("Notes.app", cursorAfterEnter);
        Assert.Equal("/foo/bar", pathAfterEnter);
        Assert.Equal("Notes.app", cursorAfterDoubleClick);
        Assert.Equal("/foo/bar", pathAfterDoubleClick);
        Assert.Equal(new[] { "/workspace/Notes.app", "/workspace/Notes.app" }, opener.OpenedPaths);
        Assert.Empty(dialogs.ShownDialogs);
    }

    [Fact]
    public void ParentDirectory_InsideMacOsAppBundle_NavigatesUpInsteadOfLaunchingBundle()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        var contentsInfo = new FileOrDirectory
        {
            Name = "Info.plist",
            FullPath = "/Applications/Notes.app/Contents/Info.plist",
            LastWriteTime = now,
            File = new PlainFile { SizeBytes = 100 },
        };
        var bundleContents = new FileOrDirectory
        {
            Name = "Contents",
            FullPath = "/Applications/Notes.app/Contents",
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };
        var provider = new TreeFileProvider(
            new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
            {
                ["/Applications/Notes.app/Contents"] = [contentsInfo],
                ["/Applications/Notes.app"] = [bundleContents],
            },
            [contentsInfo]);
        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();

        var (shouldReset, currentPath) = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
                serverKey: ServerScopeKey.Local, shellFileOpener: opener);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.IsMacOsForLaunch = true;
            vm.Left.SetListing("/Applications/Notes.app/Contents", [contentsInfo], parentPath: "/Applications/Notes.app");
            var parentItem = Assert.IsType<ParentDirectoryFileViewModel>(vm.Left.Files[0]);
            var reset = vm.Left.ShouldResetCursorOnActivate(parentItem);

            parentItem.Activated!.Execute(parentItem);
            WaitUntil(() => vm.Left.CurrentPath == "/Applications/Notes.app" && !vm.Left.IsLoading);
            return (reset, vm.Left.CurrentPath);
        });

        Assert.True(shouldReset);
        Assert.Empty(opener.OpenedPaths);
        Assert.Equal("/Applications/Notes.app", currentPath);
        Assert.Empty(dialogs.ShownDialogs);
    }

    [Fact]
    public void NonLocal_AppDirectory_OnMacOs_NavigatesIntoDirectoryInsteadOfLaunching()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        var appDir = new FileOrDirectory
        {
            Name = "web.app",
            FullPath = "/workspace/web.app",
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };
        var nested = new FileOrDirectory
        {
            Name = "index.html",
            FullPath = "/workspace/web.app/index.html",
            LastWriteTime = now,
            File = new PlainFile { SizeBytes = 64 },
        };
        var provider = new TreeFileProvider(
            new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
            {
                ["/workspace"] = [appDir],
                ["/workspace/web.app"] = [nested],
            },
            [appDir]);
        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();

        var (shouldReset, currentPath) = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
                serverKey: "ssh://remote", shellFileOpener: opener);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.IsMacOsForLaunch = true;
            vm.Left.SetListing("/workspace", [appDir]);
            var appDirVm = vm.Left.Files.Single(f => f.Name == "web.app");
            var reset = vm.Left.ShouldResetCursorOnActivate(appDirVm);

            appDirVm.Activated!.Execute(appDirVm);
            WaitUntil(() => vm.Left.CurrentPath == "/workspace/web.app" && !vm.Left.IsLoading);
            return (reset, vm.Left.CurrentPath);
        });

        Assert.True(shouldReset);
        Assert.Empty(opener.OpenedPaths);
        Assert.Equal("/workspace/web.app", currentPath);
        Assert.Empty(dialogs.ShownDialogs);
    }

    [Fact]
    public async Task PreviewController_OpenExternallyAsync_ShowsClassifiedErrorDialog_WhenOpenAsyncFaults()
    {
        var provider = CreateTreeProvider();
        var expectedEx = new UnauthorizedAccessException("Permission denied by launcher");
        var opener = new RecordingShellFileOpener
        {
            AsyncOpenHandler = async _ =>
            {
                await Task.Yield();
                throw expectedEx;
            },
        };
        var dialogs = new RecordingDialogService();
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, shellFileOpener: opener);

        (string Title, string Summary, string? Detail, ErrorClass ErrorClass, bool CanRetry)? captured = null;
        using var controller = new PreviewController(
            () => provider,
            () => vm.Left,
            () => vm.Left,
            () => vm.Right,
            () => true,
            opener,
            showFailureDialog: (title, summary, detail, errorClass, canRetry) =>
            {
                captured = (title, summary, detail, errorClass, canRetry);
                return Task.FromResult(ErrorDialogChoice.Dismiss);
            });

        var fileVm = new FileViewModel(new FileOrDirectory
        {
            Name = "secret.txt",
            FullPath = "/workspace/secret.txt",
            File = new PlainFile { SizeBytes = 10 },
        });

        await controller.OpenExternallyAsync(fileVm);

        Assert.NotNull(captured);
        Assert.Equal("Could not open file", captured.Value.Title);
        Assert.Contains("secret.txt", captured.Value.Summary);
        Assert.Equal(ErrorClass.Filesystem, captured.Value.ErrorClass);
        Assert.False(captured.Value.CanRetry);
    }

    [Fact]
    public async Task MainViewModel_WithNullServerKeyAndNonLocalProvider_FailsClosedForLocalOpen()
    {
        var provider = CreateTreeProvider();
        var opener = new RecordingShellFileOpener();
        var dialogs = new RecordingDialogService();
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: null, shellFileOpener: opener);

        vm.Left.SetListing("/workspace", await provider.GetFiles("/workspace"));
        var report = vm.Left.Files.Single(f => f.Name == "report.pdf");
        report.Activated!.Execute(report);

        Assert.Empty(opener.OpenedPaths);
        var errorDialog = Assert.IsType<ErrorDialogViewModel>(Assert.Single(dialogs.ShownDialogs));
        Assert.Equal("Cannot open file", errorDialog.Title);
    }

    private sealed class SimpleQueryAdaptor<T>(Func<IEnumerable<T>> getter) : IQueryAdaptor<T>
    {
        public IEnumerable<T> GetItems() => getter();
    }
}
