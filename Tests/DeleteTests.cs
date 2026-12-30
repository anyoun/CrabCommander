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
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using CrabCommander.UI.Utils;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Coverage for Delete: Local/InMemory permanent delete (bottom-up walk, ReadOnly clearing,
/// symlink/broken-symlink safety, root/.. guard, partial failure reporting, cancellation),
/// FreeDesktop OS Trash, async folder sizing, confirmation &amp; calm failure dialogs, shortcuts
/// (F8/Delete/Shift+F8/Shift+Delete), and cross-pane/tab ancestor recovery.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class DeleteTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;

    public DeleteTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.Delete.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_root))
            {
                foreach (var entry in System.IO.Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var attrs = File.GetAttributes(entry);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                        }

                        if (!OperatingSystem.IsWindows() && System.IO.Directory.Exists(entry))
                        {
                            File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        }
                    }
                    catch
                    {
                    }
                }

                System.IO.Directory.Delete(_root, true);
            }
        }
        catch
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

    private sealed class SpyTrashMover : ITrashMover
    {
        public List<string> TrashedPaths { get; } = [];

        public void MoveToTrash(string fullPath)
        {
            TrashedPaths.Add(fullPath);
            if (System.IO.Directory.Exists(fullPath))
            {
                System.IO.Directory.Delete(fullPath, recursive: true);
            }
            else if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
    }

    private sealed class PartialFailDeleteProvider : FakeFileProvider
    {
        private readonly string _failingPath;

        public PartialFailDeleteProvider(IEnumerable<FileOrDirectory> files, string failingPath)
            : base(files)
        {
            _failingPath = failingPath;
        }

        public override Task<DeleteResult> DeleteFiles(
            DeleteRequest request,
            IProgress<DeleteProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            DeleteRequests.Add(request);
            return Task.FromResult(new DeleteResult
            {
                FilesDeleted = 1,
                DirectoriesDeleted = 0,
                BytesDeleted = 12,
                ItemsTotal = 2,
                UsedTrash = request.UseTrash,
                DeletedRootPaths = request.FullPaths.Where(p => !TransferPaths.IsSamePath(p, _failingPath)).ToList(),
                Failures = [new DeleteFailure(_failingPath, "Access to the path is denied.")],
            });
        }
    }

    private static FileOrDirectory FolderEntry(string fullPath, string name) => new()
    {
        Name = name,
        FullPath = fullPath,
        LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)),
        Directory = new CrabCommander.Directory(),
    };

    private static FileOrDirectory FileEntry(string fullPath, string name, long size = 42) => new()
    {
        Name = name,
        FullPath = fullPath,
        LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)),
        File = new PlainFile { SizeBytes = size },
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
    public async Task LocalFileProvider_DeleteFiles_Permanent_DeletesFilesTreesAndReadOnlyItems()
    {
        var provider = new LocalFileProvider();
        var dir = Path.Combine(_root, "perm");
        var tree = Path.Combine(dir, "tree");
        var sub = Path.Combine(tree, "sub");
        var emptyDir = Path.Combine(tree, "empty");
        System.IO.Directory.CreateDirectory(sub);
        System.IO.Directory.CreateDirectory(emptyDir);

        var singleFile = Path.Combine(dir, "single.txt");
        var roFile = Path.Combine(sub, "readonly.txt");
        await File.WriteAllTextAsync(singleFile, "hello");
        await File.WriteAllTextAsync(roFile, "locked-attr");
        File.SetAttributes(roFile, File.GetAttributes(roFile) | FileAttributes.ReadOnly);

        var progressReports = new List<DeleteProgress>();
        var progress = new SyncProgress<DeleteProgress>(p => progressReports.Add(p));

        var result = await provider.DeleteFiles(
            new DeleteRequest { FullPaths = [singleFile, tree], UseTrash = false },
            progress);

        Assert.False(result.Failed);
        Assert.False(result.Cancelled);
        Assert.False(result.UsedTrash);
        Assert.Equal(2, result.FilesDeleted);
        Assert.Equal(3, result.DirectoriesDeleted);
        Assert.Equal(16, result.BytesDeleted);
        Assert.Equal(2, result.DeletedRootPaths.Count);
        Assert.False(File.Exists(singleFile));
        Assert.False(System.IO.Directory.Exists(tree));
        Assert.Contains(progressReports, p => p.Completed);
    }

    [Fact]
    public async Task LocalFileProvider_DeleteFiles_NeverFollowsSymlinksAndHandlesBrokenSymlinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var provider = new LocalFileProvider();
        var externalDir = Path.Combine(_root, "external");
        System.IO.Directory.CreateDirectory(externalDir);
        var externalFile = Path.Combine(externalDir, "precious.txt");
        await File.WriteAllTextAsync(externalFile, "must-survive");

        var targetDir = Path.Combine(_root, "delete-me");
        System.IO.Directory.CreateDirectory(targetDir);
        var dirLink = Path.Combine(targetDir, "ext-link");
        System.IO.Directory.CreateSymbolicLink(dirLink, externalDir);

        var brokenLink = Path.Combine(targetDir, "broken-link");
        File.CreateSymbolicLink(brokenLink, Path.Combine(_root, "no-such-target"));

        var size = await provider.CalculateSize([targetDir]);
        Assert.Equal(1, size.DirectoriesCount); // targetDir only, not externalDir!
        Assert.Equal(2, size.FilesCount);       // dirLink + brokenLink counted as links, 0 bytes
        Assert.Equal(0, size.TotalBytes);

        var result = await provider.DeleteFiles(
            new DeleteRequest { FullPaths = [targetDir], UseTrash = false });

        Assert.False(result.Failed);
        Assert.False(System.IO.Directory.Exists(targetDir));
        Assert.True(System.IO.Directory.Exists(externalDir));
        Assert.Equal("must-survive", await File.ReadAllTextAsync(externalFile));
    }

    [Fact]
    public async Task LocalFileProvider_DeleteFiles_RejectsRootsAndParentTraversal()
    {
        var provider = new LocalFileProvider();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.DeleteFiles(new DeleteRequest { FullPaths = ["/"], UseTrash = false }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.DeleteFiles(new DeleteRequest { FullPaths = ["/tmp/../etc"], UseTrash = false }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.DeleteFiles(new DeleteRequest { FullPaths = [""], UseTrash = false }));
    }

    [Fact]
    public async Task LocalFileProvider_DeleteFiles_ReportsMissingAndPartialFailuresWithoutStoppingSiblings()
    {
        var provider = new LocalFileProvider();
        var dir = Path.Combine(_root, "partial");
        System.IO.Directory.CreateDirectory(dir);
        var goodFile = Path.Combine(dir, "good.txt");
        await File.WriteAllTextAsync(goodFile, "ok");
        var missingFile = Path.Combine(dir, "missing.txt");

        var result = await provider.DeleteFiles(
            new DeleteRequest { FullPaths = [missingFile, goodFile], UseTrash = false });

        Assert.True(result.Failed);
        Assert.False(File.Exists(goodFile));
        Assert.Equal(1, result.FilesDeleted);
        Assert.Single(result.DeletedRootPaths);
        var failure = Assert.Single(result.Failures);
        Assert.Equal(Path.GetFullPath(missingFile), failure.Path);

        if (!OperatingSystem.IsWindows() && !string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
        {
            var roDir = Path.Combine(dir, "locked-dir");
            System.IO.Directory.CreateDirectory(roDir);
            var trapped = Path.Combine(roDir, "trapped.txt");
            await File.WriteAllTextAsync(trapped, "stuck");
            var sibling = Path.Combine(dir, "sibling.txt");
            await File.WriteAllTextAsync(sibling, "bye");

            File.SetUnixFileMode(roDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                var permResult = await provider.DeleteFiles(
                    new DeleteRequest { FullPaths = [roDir, sibling], UseTrash = false });

                Assert.False(File.Exists(sibling));
                Assert.True(File.Exists(trapped));
                Assert.True(permResult.Failed);
                var trappedFailure = Assert.Single(permResult.Failures);
                Assert.Equal(trapped, trappedFailure.Path);
            }
            finally
            {
                File.SetUnixFileMode(roDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Fact]
    public async Task LocalFileProvider_DeleteFiles_And_CalculateSize_SupportCancellation()
    {
        var provider = new LocalFileProvider();
        var tree = Path.Combine(_root, "cancel-tree");
        System.IO.Directory.CreateDirectory(tree);
        for (var i = 0; i < 40; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(tree, $"f-{i:D2}.txt"), "data");
        }

        using var sizeCts = new CancellationTokenSource();
        sizeCts.Cancel();
        var size = await provider.CalculateSize([tree], cancellationToken: sizeCts.Token);
        Assert.False(size.Completed);

        using var deleteCts = new CancellationTokenSource();
        var cancelProgress = new SyncProgress<DeleteProgress>(p =>
        {
            if (p.ItemsDone >= 3)
            {
                deleteCts.Cancel();
            }
        });

        var result = await provider.DeleteFiles(
            new DeleteRequest { FullPaths = [tree], UseTrash = false },
            cancelProgress,
            deleteCts.Token);

        Assert.True(result.Cancelled);
        Assert.True(System.IO.Directory.Exists(tree));
    }

    [Fact]
    public void OsTrash_FreeDesktop_MovesFilesDirsAndBrokenSymlinksWithTrashInfoAndHandlesCollisions()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return;
        }

        var trashRoot = Path.Combine(_root, "isolated-trash");
        var trash = new OsTrash(trashRoot);

        var workDir = Path.Combine(_root, "trash-work");
        System.IO.Directory.CreateDirectory(workDir);

        var first = Path.Combine(workDir, "note.txt");
        File.WriteAllText(first, "first-version");
        trash.MoveToTrash(first);
        Assert.False(File.Exists(first));
        Assert.Equal("first-version", File.ReadAllText(Path.Combine(trashRoot, "files", "note.txt")));

        var infoText = File.ReadAllText(Path.Combine(trashRoot, "info", "note.txt.trashinfo"));
        Assert.Contains("[Trash Info]", infoText);
        Assert.Contains($"Path={OsTrash.EncodeFreeDesktopTrashPath(Path.GetFullPath(first))}", infoText);
        Assert.Contains("DeletionDate=", infoText);

        // Collision with same filename generates note.2.txt
        File.WriteAllText(first, "second-version");
        trash.MoveToTrash(first);
        Assert.Equal("second-version", File.ReadAllText(Path.Combine(trashRoot, "files", "note.2.txt")));
        Assert.True(File.Exists(Path.Combine(trashRoot, "info", "note.2.txt.trashinfo")));

        // Directory with nested content moves atomically
        var sub = Path.Combine(workDir, "my-folder");
        System.IO.Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "a.txt"), "inside");
        trash.MoveToTrash(sub);
        Assert.False(System.IO.Directory.Exists(sub));
        Assert.Equal("inside", File.ReadAllText(Path.Combine(trashRoot, "files", "my-folder", "a.txt")));

        // Broken symlink moves into trash without error
        var broken = Path.Combine(workDir, "dangling");
        File.CreateSymbolicLink(broken, Path.Combine(_root, "nowhere"));
        trash.MoveToTrash(broken);
        Assert.NotNull(new FileInfo(Path.Combine(trashRoot, "files", "dangling")).LinkTarget);
        Assert.Null(new FileInfo(broken).LinkTarget);

        // Refuses trashing items already inside the Trash directory
        Assert.Throws<InvalidOperationException>(() =>
            trash.MoveToTrash(Path.Combine(trashRoot, "files", "note.txt")));
    }

    [Fact]
    public void OsTrash_IsSameOrDescendantWithCanonicalCheck_DetectsSymlinkedAncestorAndAllowsExternalSymlinkIntoTrash()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var realHome = Path.Combine(_root, "real-home");
        var trashNested = Path.Combine(realHome, ".Trash", "nested");
        System.IO.Directory.CreateDirectory(trashNested);
        var trashedItem = Path.Combine(trashNested, "item.txt");
        File.WriteAllText(trashedItem, "already-trashed");

        var homeLink = Path.Combine(_root, "home-link");
        System.IO.Directory.CreateSymbolicLink(homeLink, realHome);
        var linkedTrashRoot = Path.Combine(homeLink, ".Trash");
        var linkedTrashedItem = Path.Combine(linkedTrashRoot, "nested", "item.txt");

        Assert.True(OsTrash.IsSameOrDescendantWithCanonicalCheck(trashedItem, linkedTrashRoot));
        Assert.True(OsTrash.IsSameOrDescendantWithCanonicalCheck(linkedTrashedItem, Path.Combine(realHome, ".Trash")));

        // An external symlink whose target happens to live inside Trash must still be trashable.
        var outsideLink = Path.Combine(_root, "outside-link.txt");
        File.CreateSymbolicLink(outsideLink, trashedItem);
        Assert.False(OsTrash.IsSameOrDescendantWithCanonicalCheck(outsideLink, linkedTrashRoot));
    }

    [Fact]
    public async Task InMemoryFileProvider_CalculateSize_And_DeleteFiles_WorkCorrectly()
    {
        var provider = new InMemoryFileProvider(yamlFilePath: "nonexistent.yaml");
        await provider.CreateDirectory("/", "docs");
        await provider.CreateDirectory("/docs", "sub");

        var size = await provider.CalculateSize(["/docs"]);
        Assert.True(size.Completed);
        Assert.Equal(2, size.DirectoriesCount);

        var result = await provider.DeleteFiles(
            new DeleteRequest { FullPaths = ["/docs", "/missing"], UseTrash = true });

        Assert.False(result.UsedTrash);
        Assert.Equal(2, result.DirectoriesDeleted);
        Assert.True(result.Failed);
        Assert.Single(result.Failures);
        Assert.Single(result.DeletedRootPaths);

        var rootListing = await provider.GetDirectoryListing("/");
        Assert.DoesNotContain(rootListing.Entries, e => e.Name == "docs");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.DeleteFiles(new DeleteRequest { FullPaths = ["/"], UseTrash = false }));
    }

    [Fact]
    public void DeleteConfirmDialog_CancelNeverCallsProvider_AndConfirmIsDefaultAndFocused()
    {
        var (confirmIsDefault, cancelIsCancel, confirmFocused, hasAccent, cancelBeforeConfirm, permHasDestructive, deleteCalls) = _avalonia.OnUiThread(() =>
        {
            var file = FileEntry("/ws/a.txt", "a.txt", 1024);
            var provider = new SpyDeleteProvider([file]);
            var dialogs = new ScriptedDialogService(_ => false);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, serverKey: ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/ws", [file], parentPath: "/");
            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "a.txt");

            vm.DeleteActiveItems();
            Dispatcher.UIThread.RunJobs();

            var confirmVm = dialogs.ShownDialogs.OfType<DeleteConfirmDialogViewModel>().Single();
            var view = new DeleteConfirmDialogView { DataContext = confirmVm };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var confirmBtn = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ConfirmButton");
            var cancelBtn = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CancelButton");
            var trashHasAccent = confirmBtn.Classes.Contains("accent");
            var orderOk = cancelBtn.Bounds.X < confirmBtn.Bounds.X;
            var state = (confirmBtn.IsDefault, cancelBtn.IsCancel, confirmBtn.IsFocused, trashHasAccent, orderOk);
            view.Close();

            using var permVm = new DeleteConfirmDialogViewModel([vm.Left.Files.Single(f => f.Name == "a.txt")], useTrash: false, isRemoteOrMock: false);
            var permView = new DeleteConfirmDialogView { DataContext = permVm };
            permView.Show();
            Dispatcher.UIThread.RunJobs();
            var permBtn = permView.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ConfirmButton");
            var isDestructive = permBtn.Classes.Contains("destructive") && !permBtn.Classes.Contains("accent");
            permView.Close();

            return (state.IsDefault, state.IsCancel, state.IsFocused, state.trashHasAccent, state.orderOk, isDestructive, provider.DeleteRequests.Count);
        });

        Assert.True(confirmIsDefault);
        Assert.True(cancelIsCancel);
        Assert.True(confirmFocused);
        Assert.True(hasAccent);
        Assert.True(cancelBeforeConfirm);
        Assert.True(permHasDestructive);
        Assert.Equal(0, deleteCalls);
    }

    [Fact]
    public void DeleteConfirmDialog_AsyncFolderSizing_UpdatesSummaryLiveAndCancelsOnClose()
    {
        var (initialSummary, updatedSummary, cancelledOnClose) = _avalonia.OnUiThread(() =>
        {
            var started = new ManualResetEventSlim(false);
            var cancelled = new ManualResetEventSlim(false);
            var tcs = new TaskCompletionSource<TreeSizeSummary>();

            var folder = new FileViewModel(FolderEntry("/ws/big", "big"));
            using var confirmVm = new DeleteConfirmDialogViewModel(
                [folder],
                useTrash: true,
                isRemoteOrMock: false,
                sizeCalculator: async (progress, ct) =>
                {
                    using var reg = ct.Register(() => cancelled.Set());
                    started.Set();
                    progress.Report(new TreeSizeSummary(10, 2, 2048, Completed: false));
                    return await tcs.Task;
                });

            var initial = confirmVm.SummaryText;
            Assert.True(started.Wait(2000));
            WaitUntil(() => confirmVm.SummaryText.Contains("10 files", StringComparison.Ordinal));
            var mid = confirmVm.SummaryText;

            ((System.Windows.Input.ICommand)confirmVm.CancelCommand).Execute(null);
            var wasCancelled = cancelled.Wait(2000);
            tcs.TrySetCanceled();
            return (initial, mid, wasCancelled);
        });

        Assert.Contains("calculating", initialSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2 KB", updatedSummary);
        Assert.True(cancelledOnClose);
    }

    [Fact]
    public void Delete_Shortcuts_F8AndDeleteUseTrashOnLocal_PermanentOnMock_AndShiftForcesPermanent()
    {
        var (localTrash, localPermViaShiftF8, localPermViaDeleteShift, mockPerm) = _avalonia.OnUiThread(() =>
        {
            var dir = Path.Combine(_root, "shortcut-delete");
            System.IO.Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "f1.txt"), "1");
            File.WriteAllText(Path.Combine(dir, "f2.txt"), "2");
            File.WriteAllText(Path.Combine(dir, "f3.txt"), "3");

            var spyTrash = new SpyTrashMover();
            var localProvider = new LocalFileProvider(spyTrash);
            var dialogs = new ScriptedDialogService(_ => true);

            using var localVm = new MainViewModel(
                localProvider, Disposable.Empty, dialogs, null, null, serverKey: ServerScopeKey.Local);
            var localView = new MainView { DataContext = localVm };
            localView.Show();
            try
            {
                WaitUntil(() => !localVm.IsLoading && !localVm.Left.IsLoading);
                localVm.Left.NavigateToPath(dir);
                WaitUntil(() => !localVm.Left.IsLoading && localVm.Left.Files.Any(f => f.Name == "f1.txt"));

                var leftList = localView.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
                    .GetVisualDescendants().OfType<CustomFilesView>().Single();
                leftList.Focus();
                Dispatcher.UIThread.RunJobs();

                // Delete key on local -> Trash
                leftList.TrySelectItem(localVm.Left.Files.Single(f => f.Name == "f1.txt"));
                Dispatcher.UIThread.RunJobs();
                localView.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
                WaitUntil(() => !localVm.Left.IsLoading && !File.Exists(Path.Combine(dir, "f1.txt")));
                var wasTrashed = spyTrash.TrashedPaths.Any(p => p.EndsWith("f1.txt", StringComparison.Ordinal));

                // Shift+F8 on local -> Permanent (not Trash)
                leftList.TrySelectItem(localVm.Left.Files.Single(f => f.Name == "f2.txt"));
                Dispatcher.UIThread.RunJobs();
                localView.KeyPress(Key.F8, RawInputModifiers.Shift, PhysicalKey.F8, null);
                WaitUntil(() => !localVm.Left.IsLoading && !File.Exists(Path.Combine(dir, "f2.txt")));
                var shiftF8NotTrashed = !spyTrash.TrashedPaths.Any(p => p.EndsWith("f2.txt", StringComparison.Ordinal));

                // Shift+Delete on local -> Permanent (not Trash)
                leftList.TrySelectItem(localVm.Left.Files.Single(f => f.Name == "f3.txt"));
                Dispatcher.UIThread.RunJobs();
                localView.KeyPress(Key.Delete, RawInputModifiers.Shift, PhysicalKey.Delete, null);
                WaitUntil(() => !localVm.Left.IsLoading && !File.Exists(Path.Combine(dir, "f3.txt")));
                var shiftDeleteNotTrashed = !spyTrash.TrashedPaths.Any(p => p.EndsWith("f3.txt", StringComparison.Ordinal));

                // Mock server F8 -> Permanent (Trash unavailable on mock/remote)
                var mockDialogs = new ScriptedDialogService(_ => true);
                var mockFile = FileEntry("/mock/a.txt", "a.txt");
                var mockProvider = new SpyDeleteProvider([mockFile]);
                using var mockVm = new MainViewModel(
                    mockProvider, Disposable.Empty, mockDialogs, null, null, serverKey: ServerScopeKey.Mock);
                WaitUntil(() => !mockVm.IsLoading && !mockVm.Left.IsLoading);
                mockVm.Left.SetListing("/mock", [mockFile], parentPath: "/");
                mockVm.Left.CursorItem = mockVm.Left.Files.Single(f => f.Name == "a.txt");
                mockVm.DeleteActiveItems();
                WaitUntil(() => mockProvider.DeleteRequests.Count == 1);
                var mockUsedTrash = mockProvider.DeleteRequests[0].UseTrash;

                return (wasTrashed, shiftF8NotTrashed, shiftDeleteNotTrashed, !mockUsedTrash);
            }
            finally
            {
                localView.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });

        Assert.True(localTrash);
        Assert.True(localPermViaShiftF8);
        Assert.True(localPermViaDeleteShift);
        Assert.True(mockPerm);
    }

    [Fact]
    public void Pressing_Delete_InsideCommandPaletteQueryBox_DoesNotTriggerFileDelete()
    {
        var (queryAfterDelete, dialogCount) = _avalonia.OnUiThread(() =>
        {
            var file = FileEntry("/ws/important.txt", "important.txt");
            var provider = new SpyDeleteProvider([file]);
            var dialogs = new ScriptedDialogService(_ => true);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, serverKey: ServerScopeKey.Local);
            var view = new MainView { DataContext = vm };
            view.Show();
            try
            {
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
                vm.Left.SetListing("/ws", [file], parentPath: "/");
                vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "important.txt");

                vm.ShowCommandPaletteCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var queryBox = view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "QueryBox");
                queryBox.Text = "ab";
                queryBox.CaretIndex = 0;
                queryBox.Focus();
                Dispatcher.UIThread.RunJobs();

                view.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
                Dispatcher.UIThread.RunJobs();

                return (queryBox.Text, dialogs.ShownDialogs.Count);
            }
            finally
            {
                view.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });

        Assert.Equal("b", queryAfterDelete);
        Assert.Equal(0, dialogCount);
    }

    [Fact]
    public void Delete_NeverDeletesParentDirectoryRow_AndLandsCursorOnSurvivingSibling()
    {
        var (ignoredParent, survivingCursorAfterMiddleDelete, survivingCursorAfterLastDelete) = _avalonia.OnUiThread(() =>
        {
            var dir = Path.Combine(_root, "cursor-survive");
            System.IO.Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
            File.WriteAllText(Path.Combine(dir, "b.txt"), "b");
            File.WriteAllText(Path.Combine(dir, "c.txt"), "c");

            var provider = new LocalFileProvider();
            var dialogs = new ScriptedDialogService(_ => true);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, serverKey: ServerScopeKey.Mock);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.NavigateToPath(dir);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Files.Any(f => f.Name == "b.txt"));

            var countBeforeParent = dialogs.ShownDialogs.Count;
            vm.Left.CursorItem = vm.Left.Files.Single(f => f is ParentDirectoryFileViewModel);
            vm.DeleteActiveItems();
            Dispatcher.UIThread.RunJobs();
            var parentIgnored = dialogs.ShownDialogs.Count == countBeforeParent;

            // Delete middle item "b.txt" -> cursor lands on next surviving item "c.txt"
            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "b.txt");
            vm.DeleteActiveItems();
            WaitUntil(() => !vm.Left.IsLoading && !vm.Left.Files.Any(f => f.Name == "b.txt"));
            var afterMiddle = vm.Left.CursorItem?.Name;

            // Delete last item "c.txt" -> cursor falls back to previous surviving item "a.txt"
            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "c.txt");
            vm.DeleteActiveItems();
            WaitUntil(() => !vm.Left.IsLoading && !vm.Left.Files.Any(f => f.Name == "c.txt"));
            var afterLast = vm.Left.CursorItem?.Name;

            return (parentIgnored, afterMiddle, afterLast);
        });

        Assert.True(ignoredParent);
        Assert.Equal("c.txt", survivingCursorAfterMiddleDelete);
        Assert.Equal("a.txt", survivingCursorAfterLastDelete);
    }

    [Fact]
    public void Delete_PartialFailure_ShowsCalmOperationFailureDialogWithoutStackTrace()
    {
        var (failureDialog, statusLine) = _avalonia.OnUiThread(() =>
        {
            var good = FileEntry("/ws/good.txt", "good.txt", 12);
            var locked = FileEntry("/ws/locked.txt", "locked.txt", 12);
            var provider = new PartialFailDeleteProvider([good, locked], "/ws/locked.txt");
            var dialogs = new ScriptedDialogService(d => d is DeleteConfirmDialogViewModel);

            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, serverKey: ServerScopeKey.Mock);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/ws", [good, locked], parentPath: "/");
            vm.Left.PickedItems = new StaticQueryAdaptor([
                vm.Left.Files.Single(f => f.Name == "good.txt"),
                vm.Left.Files.Single(f => f.Name == "locked.txt"),
            ]);

            vm.DeleteActiveItems();
            WaitUntil(() => dialogs.ShownDialogs.OfType<OperationFailureDialogViewModel>().Any());

            var dlg = dialogs.ShownDialogs.OfType<OperationFailureDialogViewModel>().Single();
            Assert.Empty(dialogs.ShownDialogs.OfType<ErrorDialogViewModel>());
            return (dlg, vm.Left.TransferStatus);
        });

        Assert.Equal("Some items could not be deleted", failureDialog.Headline);
        var item = Assert.Single(failureDialog.Failures);
        Assert.Equal("/ws/locked.txt", item.Path);
        Assert.Contains("Access to the path is denied.", item.ErrorMessage);
        Assert.DoesNotContain("at CrabCommander", failureDialog.CopyText);
        Assert.Contains("1 failed", statusLine);
    }

    [Fact]
    public void Delete_Directory_WalksOppositePaneAndInactiveTabsToSurvivingAncestor()
    {
        var (rightActivePath, inactiveTabPath, leftStillFocused) = _avalonia.OnUiThread(() =>
        {
            var baseDir = Path.Combine(_root, "ancestor-recovery");
            var targetDir = Path.Combine(baseDir, "doomed");
            var deepDir = Path.Combine(targetDir, "nested", "deep");
            System.IO.Directory.CreateDirectory(deepDir);

            var provider = new LocalFileProvider();
            var dialogs = new ScriptedDialogService(_ => true);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null, serverKey: ServerScopeKey.Mock);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Right.NavigateToPath(deepDir);
            WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == deepDir);
            var inactiveTab = vm.Right.Tabs[0];
            vm.Right.OpenNewTab(Path.Combine(targetDir, "nested"));
            WaitUntil(() => !vm.Right.IsLoading && vm.Right.CurrentPath == Path.Combine(targetDir, "nested"));

            vm.Left.NavigateToPath(baseDir);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == baseDir);
            vm.Left.HasFocus = true;
            vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "doomed");

            vm.DeleteActiveItems();
            WaitUntil(() => !vm.Left.IsLoading && !vm.Right.IsLoading && vm.Right.CurrentPath == baseDir);

            return (vm.Right.CurrentPath, inactiveTab.Path, vm.LastFocusedPaneIsLeft);
        });

        Assert.EndsWith("ancestor-recovery", rightActivePath);
        Assert.EndsWith("ancestor-recovery", inactiveTabPath);
        Assert.True(leftStillFocused);
    }

    [Fact]
    public void OperationFailureDialogView_RendersPathsAndErrorsAndCopiesPlainText()
    {
        var (okIsDefault, okIsCancel, okHasAccent, copiedText) = _avalonia.OnUiThread(() =>
        {
            var vm = new OperationFailureDialogViewModel(
                "Delete",
                "Some items could not be deleted",
                "Deleted 1 file(s). 1 item(s) failed:",
                [new OperationFailureItem("/ws/locked.txt", "Access denied")]);
            var view = new OperationFailureDialogView { DataContext = vm };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var okBtn = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "OkButton");
            var copyBtn = view.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == "Copy");
            copyBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var clip = TopLevel.GetTopLevel(view)?.Clipboard?.TryGetTextAsync().GetAwaiter().GetResult();
            var res = (okBtn.IsDefault, okBtn.IsCancel, okBtn.Classes.Contains("accent"), clip);
            view.Close();
            return res;
        });

        Assert.True(okIsDefault);
        Assert.True(okIsCancel);
        Assert.True(okHasAccent);
        Assert.Contains("/ws/locked.txt: Access denied", copiedText);
    }

    private sealed class SpyDeleteProvider(IEnumerable<FileOrDirectory> files) : FakeFileProvider(files);

    private sealed class StaticQueryAdaptor(IEnumerable<FileViewModel> items) : IQueryAdaptor<FileViewModel>
    {
        private readonly IReadOnlyList<FileViewModel> _items = items.ToList();
        public IEnumerable<FileViewModel> GetItems() => _items;
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}

[Collection(UdsServerCollection.Name)]
public class DeleteTests_Grpc : IDisposable
{
    private readonly string _root;

    public DeleteTests_Grpc()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.DeleteGrpc.{Guid.NewGuid():N}");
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
        catch
        {
        }
    }

    [ServerHostFact(Timeout = 90000)]
    public async Task Uds_CalculateSize_And_DeleteFiles_StreamProgressAndPartialFailures()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var tree = Path.Combine(_root, "tree");
        System.IO.Directory.CreateDirectory(tree);
        await File.WriteAllTextAsync(Path.Combine(tree, "a.txt"), "12345");
        await File.WriteAllTextAsync(Path.Combine(tree, "b.txt"), "67890");

        var sizeUpdates = new List<TreeSizeSummary>();
        var size = await client.CalculateSize([tree], new SyncProgress<TreeSizeSummary>(s => sizeUpdates.Add(s)));
        Assert.True(size.Completed);
        Assert.Equal(2, size.FilesCount);
        Assert.Equal(1, size.DirectoriesCount);
        Assert.Equal(10, size.TotalBytes);

        var deleteUpdates = new List<DeleteProgress>();
        var result = await client.DeleteFiles(
            new DeleteRequest { FullPaths = [tree, Path.Combine(_root, "missing.txt")], UseTrash = false },
            new SyncProgress<DeleteProgress>(p => deleteUpdates.Add(p)));

        Assert.False(result.Cancelled);
        Assert.True(result.Failed);
        Assert.Equal(2, result.FilesDeleted);
        Assert.Equal(1, result.DirectoriesDeleted);
        Assert.Equal(10, result.BytesDeleted);
        Assert.Single(result.Failures);
        Assert.Single(result.DeletedRootPaths);
        Assert.False(System.IO.Directory.Exists(tree));
        Assert.Contains(deleteUpdates, u => u.Completed);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
