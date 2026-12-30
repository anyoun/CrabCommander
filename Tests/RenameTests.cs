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
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using CrabCommander.UI.Utils;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Coverage for Rename: stem selection, path hierarchy helpers, provider and gRPC Rename
/// behavior (including case-only renames and symlinks), ViewModel/UI flows, calm error dialogs,
/// and cross-pane/tab path rewriting.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class RenameTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;

    public RenameTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.Rename.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_root))
            {
                System.IO.Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class ScriptedDialogService : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();
        private readonly Func<IModalDialogViewModel, bool?> _onShow;

        public ScriptedDialogService(Func<IModalDialogViewModel, bool?> onShow) => _onShow = onShow;

        public List<IModalDialogViewModel> ShownDialogs { get; } = [];

        public IDialogManager DialogManager => _inner.DialogManager;

        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }

        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) { }

        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult(_onShow(viewModel));
        }

        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult(_onShow(viewModel));
        }

        public bool Activate(INotifyPropertyChanged viewModel) => false;

        public bool Close(INotifyPropertyChanged viewModel) => false;

        public object CreateViewModel(System.Type type) => _inner.CreateViewModel(type);

        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    private sealed class CountingLocalFileProvider : LocalFileProvider
    {
        public int RenameCalls { get; private set; }

        public new Task<string> Rename(string sourceFullPath, string newName, CancellationToken ct = default)
        {
            RenameCalls++;
            return base.Rename(sourceFullPath, newName, ct);
        }
    }

    private sealed class SpyRenameProvider : FakeFileProvider
    {
        public SpyRenameProvider(IEnumerable<FileOrDirectory> files) : base(files) { }

        public Func<string, string, Exception?>? FailureFactory { get; init; }

        public override Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default)
        {
            RenamedEntries.Add((sourceFullPath, newName));
            if (FailureFactory?.Invoke(sourceFullPath, newName) is { } ex)
            {
                throw ex;
            }

            return base.Rename(sourceFullPath, newName, cancellationToken);
        }
    }

    private static FileOrDirectory FolderEntry(string fullPath, string name) => new()
    {
        Name = name,
        FullPath = fullPath,
        LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)),
        Directory = new CrabCommander.Directory(),
    };

    private static FileOrDirectory FileEntry(string fullPath, string name) => new()
    {
        Name = name,
        FullPath = fullPath,
        LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)),
        File = new PlainFile { SizeBytes = 42 },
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

    [Fact]
    public void GetStemSelectionLength_SelectsStemForFilesAndFullNameForFoldersAndDotfiles()
    {
        Assert.Equal(0, FileNameRules.GetStemSelectionLength(null, false));
        Assert.Equal(0, FileNameRules.GetStemSelectionLength("", false));
        Assert.Equal(6, FileNameRules.GetStemSelectionLength("report.txt", isDirectory: false));
        Assert.Equal(11, FileNameRules.GetStemSelectionLength("archive.tar.gz", isDirectory: false));
        Assert.Equal(6, FileNameRules.GetStemSelectionLength("README", isDirectory: false));
        Assert.Equal(6, FileNameRules.GetStemSelectionLength("trail.", isDirectory: false));
        Assert.Equal(10, FileNameRules.GetStemSelectionLength(".gitignore", isDirectory: false));
        Assert.Equal(10, FileNameRules.GetStemSelectionLength(".env.local", isDirectory: false));
        Assert.Equal(4, FileNameRules.GetStemSelectionLength("v1.2", isDirectory: true));
        Assert.Equal(10, FileNameRules.GetStemSelectionLength("report.txt", isDirectory: true));
    }

    [Fact]
    public void FileSystemPath_HierarchyAndRewriteHelpers_RespectBoundariesAndPlatformCasing()
    {
        Assert.True(FileSystemPath.IsRootPath("/"));
        Assert.True(FileSystemPath.IsRootPath(@"C:\"));
        Assert.True(FileSystemPath.IsRootPath("C:"));
        Assert.True(FileSystemPath.IsRootPath(@"\\server\share"));
        Assert.False(FileSystemPath.IsRootPath("/home"));
        Assert.False(FileSystemPath.IsRootPath(@"C:\Users"));
        Assert.False(FileSystemPath.IsRootPath(@"\\server\share\dir"));
        Assert.False(FileSystemPath.IsRootPath("relative"));

        Assert.True(FileSystemPath.ContainsParentTraversalSegment("/a/../b"));
        Assert.True(FileSystemPath.ContainsParentTraversalSegment(@"C:\a\.."));
        Assert.False(FileSystemPath.ContainsParentTraversalSegment("/a/..hidden/b"));

        Assert.True(FileSystemPath.IsSameOrDescendantPath("/tmp/foo", "/tmp/foo"));
        Assert.True(FileSystemPath.IsSameOrDescendantPath("/tmp/foo/bar", "/tmp/foo"));
        Assert.False(FileSystemPath.IsSameOrDescendantPath("/tmp/foobar", "/tmp/foo"));
        Assert.True(FileSystemPath.IsSameOrDescendantPath(@"c:\Projects\App", @"C:\projects"));

        Assert.True(FileSystemPath.TryRewritePathPrefix("/tmp/foo", "/tmp/foo", "/tmp/baz", out var exact));
        Assert.Equal("/tmp/baz", exact);

        Assert.True(FileSystemPath.TryRewritePathPrefix("/tmp/foo/sub/file", "/tmp/foo", "/tmp/baz", out var child));
        Assert.Equal("/tmp/baz/sub/file", child);

        Assert.False(FileSystemPath.TryRewritePathPrefix("/tmp/foobar", "/tmp/foo", "/tmp/baz", out _));

        Assert.True(FileSystemPath.TryRewritePathPrefix(@"C:\work\Proj\Sub", @"C:\work\proj", @"C:\work\Renamed", out var winChild));
        Assert.Equal(@"C:\work\Renamed\Sub", winChild);
    }

    [Fact]
    public async Task LocalFileProvider_Rename_HandlesFilesDirsCaseOnlyCollisionsMissingAndSymlinks()
    {
        var provider = new LocalFileProvider();
        var dir = Path.Combine(_root, "local");
        System.IO.Directory.CreateDirectory(dir);

        var file = Path.Combine(dir, "alpha.txt");
        await File.WriteAllTextAsync(file, "payload");

        // File rename
        var renamedFile = await provider.Rename(file, "beta.txt");
        Assert.Equal(Path.Combine(dir, "beta.txt"), renamedFile);
        Assert.False(File.Exists(file));
        Assert.Equal("payload", await File.ReadAllTextAsync(renamedFile));

        // Exact no-op
        var same = await provider.Rename(renamedFile, "beta.txt");
        Assert.Equal(renamedFile, same);
        Assert.True(File.Exists(renamedFile));

        // Case-only rename
        var upper = await provider.Rename(renamedFile, "Beta.txt");
        Assert.Equal(Path.Combine(dir, "Beta.txt"), upper);
        Assert.Equal("payload", await File.ReadAllTextAsync(upper));

        // Directory rename preserves contents
        var subDir = Path.Combine(dir, "folder");
        System.IO.Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(subDir, "inside.txt"), "nested");
        var renamedDir = await provider.Rename(subDir, "folder-renamed");
        Assert.Equal(Path.Combine(dir, "folder-renamed"), renamedDir);
        Assert.False(System.IO.Directory.Exists(subDir));
        Assert.Equal("nested", await File.ReadAllTextAsync(Path.Combine(renamedDir, "inside.txt")));

        // Collision throws PathAlreadyExistsException
        await Assert.ThrowsAsync<PathAlreadyExistsException>(() => provider.Rename(upper, "folder-renamed"));

        // Missing source throws FileNotFoundException
        await Assert.ThrowsAsync<FileNotFoundException>(() => provider.Rename(Path.Combine(dir, "missing.txt"), "new.txt"));

        // Invalid names and roots are rejected
        await Assert.ThrowsAsync<ArgumentException>(() => provider.Rename(upper, ""));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.Rename(upper, ".."));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.Rename(upper, "a/b"));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.Rename("/", "root2"));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.Rename(Path.Combine(dir, "..", "local"), "x"));

        if (!OperatingSystem.IsWindows())
        {
            // Symlink and broken symlink rename the link itself without touching the target.
            var realTarget = Path.Combine(_root, "keep-target.txt");
            await File.WriteAllTextAsync(realTarget, "keep");
            var link = Path.Combine(dir, "sym");
            File.CreateSymbolicLink(link, realTarget);
            var renamedLink = await provider.Rename(link, "sym-renamed");
            Assert.Equal(realTarget, new FileInfo(renamedLink).LinkTarget);
            Assert.True(File.Exists(realTarget));

            var brokenLink = Path.Combine(dir, "broken");
            File.CreateSymbolicLink(brokenLink, Path.Combine(_root, "does-not-exist"));
            var renamedBroken = await provider.Rename(brokenLink, "broken-renamed");
            Assert.NotNull(new FileInfo(renamedBroken).LinkTarget);
            Assert.Null(new FileInfo(brokenLink).LinkTarget);
        }
    }

    [Fact]
    public async Task InMemoryFileProvider_Rename_RewritesDirectoryDescendantsAndRejectsCollisions()
    {
        var provider = new InMemoryFileProvider(yamlFilePath: "nonexistent.yaml");
        await provider.CreateDirectory("/", "alpha");
        await provider.CreateDirectory("/alpha", "nested");
        await provider.CreateDirectory("/", "other");

        var renamed = await provider.Rename("/alpha", "beta");
        Assert.Equal("/beta", renamed);

        var rootListing = await provider.GetDirectoryListing("/");
        Assert.Contains(rootListing.Entries, e => e.Name == "beta" && e.FullPath == "/beta");
        Assert.DoesNotContain(rootListing.Entries, e => e.Name == "alpha");

        var betaListing = await provider.GetDirectoryListing("/beta");
        var nested = Assert.Single(betaListing.Entries);
        Assert.Equal("/beta/nested", nested.FullPath);

        // Case-only rename in memory
        var upper = await provider.Rename("/beta", "Beta");
        Assert.Equal("/Beta", upper);

        await Assert.ThrowsAsync<PathAlreadyExistsException>(() => provider.Rename("/Beta", "other"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => provider.Rename("/nope", "x"));
    }

    [Fact]
    public void TextInputDialogView_PreselectsStemForFiles_FullForFoldersAndDotfiles_AndTogglesWithF2OrShiftF6()
    {
        var (fileSel, afterF2, afterShiftF6, folderSel, dotfileSel) = _avalonia.OnUiThread(() =>
        {
            var fileVm = new TextInputDialogViewModel("Rename", "Rename:", "report.txt", "Rename", null, 0, 6);
            var fileView = new TextInputDialogView { DataContext = fileVm };
            fileView.Show();
            Dispatcher.UIThread.RunJobs();
            var box = fileView.GetVisualDescendants().OfType<TextBox>().Single();
            var initialFileSel = box.SelectedText;

            fileView.KeyPress(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
            Dispatcher.UIThread.RunJobs();
            var toggledFull = box.SelectedText;

            fileView.KeyPress(Key.F6, RawInputModifiers.Shift, PhysicalKey.F6, null);
            Dispatcher.UIThread.RunJobs();
            var toggledStem = box.SelectedText;
            fileView.Close();

            var folderVm = new TextInputDialogViewModel("Rename", "Rename:", "v1.2", "Rename", null, 0, 4);
            var folderView = new TextInputDialogView { DataContext = folderVm };
            folderView.Show();
            Dispatcher.UIThread.RunJobs();
            var folderSelected = folderView.GetVisualDescendants().OfType<TextBox>().Single().SelectedText;
            folderView.Close();

            var dotVm = new TextInputDialogViewModel("Rename", "Rename:", ".gitignore", "Rename", null, 0, 10);
            var dotView = new TextInputDialogView { DataContext = dotVm };
            dotView.Show();
            Dispatcher.UIThread.RunJobs();
            var dotSelected = dotView.GetVisualDescendants().OfType<TextBox>().Single().SelectedText;
            dotView.Close();

            return (initialFileSel, toggledFull, toggledStem, folderSelected, dotSelected);
        });

        Assert.Equal("report", fileSel);
        Assert.Equal("report.txt", afterF2);
        Assert.Equal("report", afterShiftF6);
        Assert.Equal("v1.2", folderSel);
        Assert.Equal(".gitignore", dotfileSel);
    }

    [Fact]
    public void Rename_MultiSelectRenamesCursorItemOnly_AndIgnoresParentDirectoryRow()
    {
        var (dialogTargets, ignoredParentCount) = _avalonia.OnUiThread(() =>
        {
            var one = FileEntry("/ws/one.txt", "one.txt");
            var two = FileEntry("/ws/two.txt", "two.txt");
            var provider = new SpyRenameProvider([one, two]);
            var dialogs = new ScriptedDialogService(_ => false);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/ws", [one, two], parentPath: "/");

            var twoRow = vm.Left.Files.Single(f => f.Name == "two.txt");
            vm.Left.CursorItem = twoRow;
            vm.Left.PickedItems = new StaticQueryAdaptor([vm.Left.Files.Single(f => f.Name == "one.txt"), twoRow]);

            vm.RenameActiveItem();
            Dispatcher.UIThread.RunJobs();
            var shownForTwo = dialogs.ShownDialogs.OfType<TextInputDialogViewModel>().Select(d => d.Text).ToList();

            var countBeforeParent = dialogs.ShownDialogs.Count;
            vm.Left.CursorItem = vm.Left.Files.Single(f => f is ParentDirectoryFileViewModel);
            vm.RenameActiveItem();
            Dispatcher.UIThread.RunJobs();

            return (shownForTwo, dialogs.ShownDialogs.Count - countBeforeParent);
        });

        Assert.Equal(["two.txt"], dialogTargets);
        Assert.Equal(0, ignoredParentCount);
    }

    [Fact]
    public void Rename_CancelAndNoOp_DoNotCallProvider()
    {
        var (cancelCalls, noopCalls) = _avalonia.OnUiThread(() =>
        {
            var file = FileEntry("/ws/doc.txt", "doc.txt");
            var provider = new SpyRenameProvider([file]);
            var answer = false;
            var dialogs = new ScriptedDialogService(d =>
            {
                if (d is TextInputDialogViewModel)
                {
                    return answer;
                }
                return false;
            });

            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/ws", [file], parentPath: "/");
            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "doc.txt");

            vm.RenameActiveItem();
            Dispatcher.UIThread.RunJobs();
            var afterCancel = provider.RenamedEntries.Count;

            answer = true; // Commit unchanged "doc.txt" -> silent no-op.
            vm.RenameActiveItem();
            Dispatcher.UIThread.RunJobs();
            var afterNoOp = provider.RenamedEntries.Count;

            return (afterCancel, afterNoOp);
        });

        Assert.Equal(0, cancelCalls);
        Assert.Equal(0, noopCalls);
    }

    [Fact]
    public void Rename_Success_LandsCursorOnRenamedRow_AndPreservesOrClearsFilter()
    {
        var (cursorAfterMatch, filterAfterMatch, cursorAfterMismatch, filterAfterMismatch) = _avalonia.OnUiThread(() =>
        {
            var dir = Path.Combine(_root, "filter-rename");
            System.IO.Directory.CreateDirectory(dir);
            var alpha = Path.Combine(dir, "alpha.txt");
            var beta = Path.Combine(dir, "beta.txt");
            File.WriteAllText(alpha, "a");
            File.WriteAllText(beta, "b");

            var provider = new LocalFileProvider();
            var nextName = "alpha-2.txt";
            var dialogs = new ScriptedDialogService(d =>
            {
                if (d is TextInputDialogViewModel input)
                {
                    input.Text = nextName;
                    return true;
                }
                return false;
            });

            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(dir);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "alpha.txt"));

            // Apply filter "alp" then rename alpha.txt -> alpha-2.txt (still matches "alp")
            vm.Left.HandleText("a");
            vm.Left.HandleText("l");
            vm.Left.HandleText("p");
            Dispatcher.UIThread.RunJobs();

            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "alpha.txt");
            vm.RenameActiveItem();
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "alpha-2.txt"));
            var matchCursor = vm.Left.CursorItem?.Name;
            var matchFilter = vm.Left.Filter;

            // Now rename alpha-2.txt -> zeta.txt (does NOT match "alp" -> filter clears)
            nextName = "zeta.txt";
            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "alpha-2.txt");
            vm.RenameActiveItem();
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "zeta.txt"));
            var mismatchCursor = vm.Left.CursorItem?.Name;
            var mismatchFilter = vm.Left.Filter;

            return (matchCursor, matchFilter, mismatchCursor, mismatchFilter);
        });

        Assert.Equal("alpha-2.txt", cursorAfterMatch);
        Assert.Equal("alp", filterAfterMatch);
        Assert.Equal("zeta.txt", cursorAfterMismatch);
        Assert.Equal(string.Empty, filterAfterMismatch);
    }

    [Fact]
    public void Rename_FilesystemError_ShowsOperationFailureDialogWithoutStackTrace()
    {
        var (shownDialog, failurePath, failureMessage) = _avalonia.OnUiThread(() =>
        {
            var file = FileEntry("/ws/file.txt", "file.txt");
            var provider = new SpyRenameProvider([file])
            {
                FailureFactory = (_, _) => new UnauthorizedAccessException("Permission denied by server"),
            };
            var dialogs = new ScriptedDialogService(d =>
            {
                if (d is TextInputDialogViewModel input)
                {
                    input.Text = "renamed.txt";
                    return true;
                }
                return false;
            });

            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/ws", [file], parentPath: "/");
            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "file.txt");

            vm.RenameActiveItem();
            WaitUntil(() => dialogs.ShownDialogs.OfType<OperationFailureDialogViewModel>().Any());

            var opFailure = dialogs.ShownDialogs.OfType<OperationFailureDialogViewModel>().Single();
            Assert.Empty(dialogs.ShownDialogs.OfType<ErrorDialogViewModel>());
            return (opFailure, opFailure.Failures[0].Path, opFailure.Failures[0].ErrorMessage);
        });

        Assert.Equal("/ws/file.txt", failurePath);
        Assert.Contains("Permission denied by server", failureMessage);
        Assert.DoesNotContain("at CrabCommander", shownDialog.CopyText);
    }

    [Fact]
    public void Rename_Directory_RewritesOppositePaneInactiveTabsAndHistoryWithoutStealingFocus()
    {
        var (rightActivePath, inactiveTabPath, historyHasNewPath, leftStillFocused) = _avalonia.OnUiThread(() =>
        {
            var baseDir = Path.Combine(_root, "crosspane");
            var projDir = Path.Combine(baseDir, "proj");
            var subDir = Path.Combine(projDir, "sub");
            var deepDir = Path.Combine(subDir, "deep");
            System.IO.Directory.CreateDirectory(deepDir);

            var provider = new LocalFileProvider();
            var dialogs = new ScriptedDialogService(d =>
            {
                if (d is TextInputDialogViewModel input)
                {
                    input.Text = "proj-renamed";
                    return true;
                }
                return false;
            });

            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Right.NavigateToPath(deepDir);
            WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == deepDir);
            var inactiveTab = vm.Right.Tabs[0];
            vm.Right.OpenNewTab(subDir);
            WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == subDir);

            vm.Left.NavigateToPath(baseDir);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == baseDir);
            vm.Left.HasFocus = true;
            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "proj");

            vm.RenameActiveItem();
            var expectedSub = Path.Combine(baseDir, "proj-renamed", "sub");
            var expectedDeep = Path.Combine(expectedSub, "deep");
            WaitUntil(() => !vm.Left.IsLoading && !vm.Right.IsLoading && vm.Right.CurrentPath == expectedSub);

            var hasRewrittenHistory = vm.Right.ActiveTab.GetHistorySnapshot().Any(h => h.Path == expectedSub);
            return (vm.Right.CurrentPath, inactiveTab.Path, hasRewrittenHistory, vm.LastFocusedPaneIsLeft);
        });

        Assert.EndsWith(Path.Combine("proj-renamed", "sub"), rightActivePath);
        Assert.EndsWith(Path.Combine("proj-renamed", "sub", "deep"), inactiveTabPath);
        Assert.True(historyHasNewPath);
        Assert.True(leftStillFocused);
    }

    [Fact]
    public void MainView_ShiftF6_And_F2_Shortcuts_InvokeRename()
    {
        var (renamedViaShiftF6, renamedViaF2) = _avalonia.OnUiThread(() =>
        {
            var dir = Path.Combine(_root, "shortcuts");
            System.IO.Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "one.txt"), "1");
            File.WriteAllText(Path.Combine(dir, "two.txt"), "2");

            var provider = new LocalFileProvider();
            var dialogs = new ScriptedDialogService(d =>
            {
                if (d is TextInputDialogViewModel input)
                {
                    input.Text = input.Text == "one.txt" ? "one-renamed.txt" : "two-renamed.txt";
                    return true;
                }
                return false;
            });

            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            var view = new MainView { DataContext = vm };
            view.Show();
            try
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
                vm.Left.NavigateToPath(dir);
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "one.txt"));

                var leftList = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
                    .GetVisualDescendants().OfType<CustomFilesView>().Single();
                leftList.Focus();
                Dispatcher.UIThread.RunJobs();

                vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "one.txt");
                view.KeyPress(Key.F6, RawInputModifiers.Shift, PhysicalKey.F6, null);
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "one-renamed.txt"));

                vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "two.txt");
                view.KeyPress(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
                WaitUntil(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "two-renamed.txt"));

                return (File.Exists(Path.Combine(dir, "one-renamed.txt")),
                        File.Exists(Path.Combine(dir, "two-renamed.txt")));
            }
            finally
            {
                view.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });

        Assert.True(renamedViaShiftF6);
        Assert.True(renamedViaF2);
    }

    private sealed class StaticQueryAdaptor(IEnumerable<FileViewModel> items) : IQueryAdaptor<FileViewModel>
    {
        private readonly IReadOnlyList<FileViewModel> _items = items.ToList();
        public IEnumerable<FileViewModel> GetItems() => _items;
    }
}

[Collection(UdsServerCollection.Name)]
public class RenameTests_Grpc : IDisposable
{
    private readonly string _root;

    public RenameTests_Grpc()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.RenameGrpc.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_root))
            {
                System.IO.Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
        }
    }

    [ServerHostFact(Timeout = 90000)]
    public async Task Uds_Rename_RoundTripAndMapsErrors()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var first = Path.Combine(_root, "first.txt");
        var second = Path.Combine(_root, "second.txt");
        await File.WriteAllTextAsync(first, "hello");
        await File.WriteAllTextAsync(second, "world");

        var renamed = await client.Rename(first, "first-renamed.txt");
        Assert.Equal(Path.Combine(_root, "first-renamed.txt"), renamed);
        Assert.False(File.Exists(first));
        Assert.Equal("hello", await File.ReadAllTextAsync(renamed));

        await Assert.ThrowsAsync<PathAlreadyExistsException>(() => client.Rename(renamed, "second.txt"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => client.Rename(Path.Combine(_root, "missing.txt"), "x.txt"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.Rename(renamed, "bad/name"));
    }
}
