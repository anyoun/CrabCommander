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
using Grpc.Core;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Coverage for F7 New Folder: name validation, unique folder-name suggestion, provider and
/// gRPC CreateDirectory behavior, view-model cancel/commit/error handling, cursor selection, and
/// headless F7 shortcut wiring.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class NewFolderTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;

    public NewFolderTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.NewFolder.{Guid.NewGuid():N}");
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

    private sealed class MutableDirectoryProvider : FakeFileProvider
    {
        private readonly Dictionary<string, List<FileOrDirectory>> _directories = new(StringComparer.Ordinal);
        public Func<string, string, Exception?>? FailureFactory { get; init; }

        public MutableDirectoryProvider(Dictionary<string, List<FileOrDirectory>> initial) : base([])
        {
            foreach (var (key, value) in initial)
            {
                _directories[key] = value.ToList();
            }
        }

        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        {
            return Task.FromResult<IEnumerable<FileOrDirectory>>(
                _directories.TryGetValue(fullPath, out var entries) ? entries.ToList() : []);
        }

        public override Task<string> CreateDirectory(
            string parentPath,
            string name,
            CancellationToken cancellationToken = default)
        {
            CreatedDirectories.Add((parentPath, name));
            if (FailureFactory?.Invoke(parentPath, name) is { } ex)
            {
                throw ex;
            }

            if (!_directories.TryGetValue(parentPath, out var list))
            {
                throw new DirectoryNotFoundException($"Parent directory does not exist: '{parentPath}'.");
            }

            var comparison = FileSystemPath.IsWindowsPath(parentPath)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (list.Any(e => string.Equals(e.Name, name, comparison)))
            {
                throw new PathAlreadyExistsException($"An item named '{name}' already exists in '{parentPath}'.");
            }

            var fullPath = parentPath == "/" ? $"/{name}" : $"{parentPath.TrimEnd('/')}/{name}";
            list.Add(FolderEntry(fullPath, name));
            _directories[fullPath] = [];
            return Task.FromResult(fullPath);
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

    private static CustomFilesView FindFilesView(MainView view, string paneName) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == paneName)
            .GetVisualDescendants().OfType<CustomFilesView>().Single();

    [Fact]
    public void ValidateEntryName_RejectsInvalidAndPlatformForbiddenNames()
    {
        Assert.NotNull(FileNameRules.ValidateEntryName(null, isWindows: false));
        Assert.NotNull(FileNameRules.ValidateEntryName("", isWindows: false));
        Assert.NotNull(FileNameRules.ValidateEntryName("   ", isWindows: false));
        Assert.NotNull(FileNameRules.ValidateEntryName(".", isWindows: false));
        Assert.NotNull(FileNameRules.ValidateEntryName("..", isWindows: false));
        Assert.NotNull(FileNameRules.ValidateEntryName("a/b", isWindows: false));
        Assert.NotNull(FileNameRules.ValidateEntryName(@"a\b", isWindows: false));
        Assert.NotNull(FileNameRules.ValidateEntryName("bad\0name", isWindows: false));

        // POSIX allows characters Windows forbids, as well as leading/trailing spaces.
        Assert.Null(FileNameRules.ValidateEntryName("build:2026?", isWindows: false));
        Assert.Null(FileNameRules.ValidateEntryName("trail ", isWindows: false));
        Assert.Null(FileNameRules.ValidateEntryName(" lead", isWindows: false));
        Assert.Null(FileNameRules.ValidateEntryName("CON", isWindows: false));

        // ASCII control characters (< 0x20) are rejected on all platforms.
        foreach (var bad in new[] { "a\tb", "a\nb", "a\rb", "a\u001bb" })
        {
            Assert.NotNull(FileNameRules.ValidateEntryName(bad, isWindows: false));
            Assert.NotNull(FileNameRules.ValidateEntryName(bad, isWindows: true));
        }

        // Windows enforces reserved chars, trailing spaces/periods, and device names (even with spaces before '.').
        Assert.NotNull(FileNameRules.ValidateEntryName("a<b", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("a:b", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("a?b", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("trail ", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("trail.", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("...", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("CON", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("com1.txt", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("CON .txt", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("NUL   .log", isWindows: true));
        Assert.NotNull(FileNameRules.ValidateEntryName("com1 .foo", isWindows: true));
        Assert.Null(FileNameRules.ValidateEntryName("v1.2", isWindows: true));
        Assert.Null(FileNameRules.ValidateEntryName(".git", isWindows: true));
    }

    [Fact]
    public void MakeUniqueFolderName_FollowsFolderNamingConventions()
    {
        var noneTaken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("New folder", FileNameRules.MakeUniqueFolderName(null, false, noneTaken.Contains));
        Assert.Equal("New folder", FileNameRules.MakeUniqueFolderName("..", true, noneTaken.Contains));

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "New folder",
            "New folder (2)",
            "v1.2",
            ".git",
            "report",
            ".gitignore",
            "foo (2147483647)",
        };

        Assert.Equal("New folder (3)", FileNameRules.MakeUniqueFolderName(null, false, taken.Contains));
        Assert.Equal("New folder (3)", FileNameRules.MakeUniqueFolderName("New folder (2)", true, taken.Contains));
        Assert.Equal("v1.2 (2)", FileNameRules.MakeUniqueFolderName("v1.2", true, taken.Contains));
        Assert.Equal(".git (2)", FileNameRules.MakeUniqueFolderName(".git", true, taken.Contains));
        Assert.Equal("report (2)", FileNameRules.MakeUniqueFolderName("report.txt", false, taken.Contains));
        Assert.Equal(".gitignore (2)", FileNameRules.MakeUniqueFolderName(".gitignore", false, taken.Contains));
        Assert.Equal("notes", FileNameRules.MakeUniqueFolderName("notes.md", false, taken.Contains));
        Assert.Equal("archive.tar", FileNameRules.MakeUniqueFolderName("archive.tar.gz", false, taken.Contains));
        Assert.Equal("foo (2147483648)", FileNameRules.MakeUniqueFolderName("foo (2147483647)", true, taken.Contains));

        // Invalid stems derived from files fall back to "New folder".
        Assert.Equal("New folder", FileNameRules.MakeUniqueFolderName("..txt", false, noneTaken.Contains));
        Assert.Equal("New folder", FileNameRules.MakeUniqueFolderName("...txt", false, noneTaken.Contains));
        Assert.Equal("New folder", FileNameRules.MakeUniqueFolderName("CON.txt", false, noneTaken.Contains, isWindows: true));
        Assert.Equal("New folder", FileNameRules.MakeUniqueFolderName("foo .txt", false, noneTaken.Contains, isWindows: true));
        Assert.Equal("New folder", FileNameRules.MakeUniqueFolderName("foo..txt", false, noneTaken.Contains, isWindows: true));
    }

    [Fact]
    public async Task LocalFileProvider_CreateDirectory_CreatesMissingThrowsOnMissingParentAndCollisionAndInvalidName()
    {
        var provider = new LocalFileProvider();
        var parent = Path.Combine(_root, "workspace");
        System.IO.Directory.CreateDirectory(parent);
        await File.WriteAllTextAsync(Path.Combine(parent, "existing.txt"), "hi");

        var created = await provider.CreateDirectory(parent, "photos");
        Assert.True(System.IO.Directory.Exists(created));
        Assert.Equal(Path.Combine(parent, "photos"), created);

        await Assert.ThrowsAsync<PathAlreadyExistsException>(() => provider.CreateDirectory(parent, "photos"));
        await Assert.ThrowsAsync<PathAlreadyExistsException>(() => provider.CreateDirectory(parent, "existing.txt"));

        var missingParent = Path.Combine(_root, "does-not-exist");
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => provider.CreateDirectory(missingParent, "child"));
        Assert.False(System.IO.Directory.Exists(missingParent));

        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateDirectory(parent, ""));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateDirectory(parent, "a/b"));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateDirectory(parent, ".."));
    }

    [Fact]
    public async Task LocalFileProvider_CreateDirectory_HandlesCornerCases()
    {
        var provider = new LocalFileProvider();
        var parent = Path.Combine(_root, "corners");
        System.IO.Directory.CreateDirectory(parent);

        // Trailing slash parent path succeeds.
        var trailingSlashCreated = await provider.CreateDirectory(parent + Path.DirectorySeparatorChar, "trailing");
        Assert.True(System.IO.Directory.Exists(trailingSlashCreated));

        // Regular file as parent is rejected as missing directory.
        var regularFile = Path.Combine(parent, "file.txt");
        await File.WriteAllTextAsync(regularFile, "data");
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => provider.CreateDirectory(regularFile, "child"));

        // Unicode, emoji, spaces, leading dot, and multi-dot folder names.
        foreach (var special in new[] { "日本語 📁", " leading", ".hidden", "a.b.c" })
        {
            var path = await provider.CreateDirectory(parent, special);
            Assert.True(System.IO.Directory.Exists(path));
        }

        // Overlong name (> 255 bytes on POSIX / MAX_PATH) fails as filesystem IOException.
        var overlongEx = await Assert.ThrowsAnyAsync<IOException>(() =>
            provider.CreateDirectory(parent, new string('a', 300)));
        Assert.Equal(ErrorClass.Filesystem, ErrorCatalog.Classify(overlongEx));

        if (!OperatingSystem.IsWindows())
        {
            // Case-sensitive sibling on Linux (skip if underlying filesystem is case-insensitive like macOS APFS).
            if (OperatingSystem.IsLinux())
            {
                await provider.CreateDirectory(parent, "folder");
                var upper = await provider.CreateDirectory(parent, "Folder");
                Assert.True(System.IO.Directory.Exists(upper));
            }

            // Broken/dangling symlink collision throws PathAlreadyExistsException rather than generic IOException.
            var brokenLink = Path.Combine(parent, "dangling-link");
            File.CreateSymbolicLink(brokenLink, Path.Combine(parent, "no-such-target"));
            await Assert.ThrowsAsync<PathAlreadyExistsException>(() => provider.CreateDirectory(parent, "dangling-link"));

            // Valid symlink-to-directory as parent creates child inside the target directory.
            var realTarget = Path.Combine(_root, "symlink-target");
            System.IO.Directory.CreateDirectory(realTarget);
            var linkParent = Path.Combine(parent, "dir-link");
            System.IO.Directory.CreateSymbolicLink(linkParent, realTarget);
            var underLink = await provider.CreateDirectory(linkParent, "nested");
            Assert.True(System.IO.Directory.Exists(Path.Combine(realTarget, "nested")));
            Assert.True(System.IO.Directory.Exists(underLink));

            // Read-only parent directory reports UnauthorizedAccessException (when not running as root).
            if (!string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
            {
                var readOnlyParent = Path.Combine(_root, "ro-parent");
                System.IO.Directory.CreateDirectory(readOnlyParent);
                File.SetUnixFileMode(readOnlyParent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try
                {
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                        provider.CreateDirectory(readOnlyParent, "blocked"));
                }
                finally
                {
                    File.SetUnixFileMode(
                        readOnlyParent,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
        }
    }

    [Fact]
    public async Task InMemoryFileProvider_CreateDirectory_UpdatesTreeAndRejectsMissingParentOrCollision()
    {
        var provider = new InMemoryFileProvider(yamlFilePath: "nonexistent.yaml");
        var created = await provider.CreateDirectory("/", "new-folder-test");
        Assert.Equal("/new-folder-test", created);

        var rootListing = await provider.GetDirectoryListing("/");
        Assert.Contains(rootListing.Entries, e => e.Name == "new-folder-test" && e.FSTypeCase == FileOrDirectory.FSTypeOneofCase.Directory);

        await Assert.ThrowsAsync<PathAlreadyExistsException>(() => provider.CreateDirectory("/", "new-folder-test"));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => provider.CreateDirectory("/missing", "child"));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateDirectory("/", "a/b"));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateDirectory("/", "a\nb"));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateDirectory("/", "a\tb"));

        // Trailing-slash parent directory succeeds.
        var underVar = await provider.CreateDirectory("/var/", "sub");
        Assert.Equal("/var/sub", underVar);

        // Regular file as parent fails with DirectoryNotFoundException.
        var listing = await provider.GetDirectoryListing("/var/log/app-logs");
        var fileEntry = Assert.IsAssignableFrom<FileOrDirectory>(listing.Entries.First(e => e.FSTypeCase == FileOrDirectory.FSTypeOneofCase.File));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => provider.CreateDirectory(fileEntry.FullPath, "child"));
    }

    [Fact]
    public void Cancelling_NewFolderDialog_CreatesNothing()
    {
        var (dialogCount, createdCount) = _avalonia.OnUiThread(() =>
        {
            var provider = new MutableDirectoryProvider(new Dictionary<string, List<FileOrDirectory>>
            {
                ["/workspace"] = [FolderEntry("/workspace/alpha", "alpha")],
            });
            var dialogs = new ScriptedDialogService(_ => false);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/workspace", [FolderEntry("/workspace/alpha", "alpha")]);

            vm.CreateNewFolder();
            Dispatcher.UIThread.RunJobs();

            return (dialogs.ShownDialogs.Count, provider.CreatedDirectories.Count);
        });

        Assert.Equal(1, dialogCount);
        Assert.Equal(0, createdCount);
    }

    [Fact]
    public void Prefill_UsesCursorItemAndFallsBackToNewFolderAndNumberedSuffix()
    {
        var (parentDefault, dotFolder, fileItem) = _avalonia.OnUiThread(() =>
        {
            var provider = new MutableDirectoryProvider(new Dictionary<string, List<FileOrDirectory>>
            {
                ["/workspace"] =
                [
                    FolderEntry("/workspace/New folder", "New folder"),
                    FolderEntry("/workspace/v1.2", "v1.2"),
                    FileEntry("/workspace/report.txt", "report.txt"),
                ],
            });
            var dialogs = new ScriptedDialogService(_ => false);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/workspace",
            [
                FolderEntry("/workspace/New folder", "New folder"),
                FolderEntry("/workspace/v1.2", "v1.2"),
                FileEntry("/workspace/report.txt", "report.txt"),
            ]);

            // Nothing/parent focused -> "New folder (2)" since "New folder" already exists.
            vm.Left.CursorItem = vm.Left.Files.First(f => f is ParentDirectoryFileViewModel);
            vm.CreateNewFolder();
            Dispatcher.UIThread.RunJobs();
            var d1 = Assert.IsType<TextInputDialogViewModel>(dialogs.ShownDialogs[^1]).Text;

            // Folder with dot in name -> preserves full folder name.
            vm.Left.CursorItem = vm.Left.Files.First(f => f.Name == "v1.2");
            vm.CreateNewFolder();
            Dispatcher.UIThread.RunJobs();
            var d2 = Assert.IsType<TextInputDialogViewModel>(dialogs.ShownDialogs[^1]).Text;

            // File under cursor -> strips extension.
            vm.Left.CursorItem = vm.Left.Files.First(f => f.Name == "report.txt");
            vm.CreateNewFolder();
            Dispatcher.UIThread.RunJobs();
            var d3 = Assert.IsType<TextInputDialogViewModel>(dialogs.ShownDialogs[^1]).Text;

            return (d1, d2, d3);
        });

        Assert.Equal("New folder (2)", parentDefault);
        Assert.Equal("v1.2 (2)", dotFolder);
        Assert.Equal("report", fileItem);
    }

    [Fact]
    public void Confirming_NewFolder_CreatesInFocusedPane_RefreshesOppositePane_ClearsNonMatchingFilter_AndSelectsCreatedRow()
    {
        var (leftFiles, rightFiles, leftCursor, cfwCursor, cfwPicked, rightFocusedAfter, leftHistoryCount) =
            _avalonia.OnUiThread(() =>
            {
                var provider = new MutableDirectoryProvider(new Dictionary<string, List<FileOrDirectory>>
                {
                    ["/foo/bar"] =
                    [
                        FolderEntry("/foo/bar/alpha", "alpha"),
                        FileEntry("/foo/bar/notes.txt", "notes.txt"),
                    ],
                });
                var dialogs = new ScriptedDialogService(dialog =>
                {
                    if (dialog is TextInputDialogViewModel input)
                    {
                        input.Text = "zzz-new";
                        return true;
                    }

                    return false;
                });

                using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
                var view = new MainView { DataContext = vm, Width = 1000, Height = 560 };
                view.Show();

                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading
                    && vm.Left.CurrentPath == "/foo/bar" && vm.Right.CurrentPath == "/foo/bar");

                // Focus Right pane to verify F7 targets the focused pane without asking "which pane?".
                var rightCfw = FindFilesView(view, "RightPane");
                rightCfw.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.True(vm.Right.HasFocus);

                // Apply a filter on Right that does NOT match "zzz-new".
                vm.Right.HandleText("alpha");
                Assert.Single(vm.Right.Files);

                var historyBefore = vm.Right.ActiveTab.HistoryCount;

                // Press F7 in the window!
                view.KeyPress(Key.F7, RawInputModifiers.None, PhysicalKey.F7, null);

                WaitUntil(() => vm.Right.Files.Any(f => f.Name == "zzz-new")
                    && vm.Left.Files.Any(f => f.Name == "zzz-new")
                    && vm.Right.CursorItem?.Name == "zzz-new"
                    && rightCfw.CursorItem?.Name == "zzz-new");

                var seen = (
                    vm.Left.Files.Select(f => f.Name).ToArray(),
                    vm.Right.Files.Select(f => f.Name).ToArray(),
                    vm.Right.CursorItem?.Name,
                    rightCfw.CursorItem?.Name,
                    rightCfw.PickedItems.GetItems().Select(f => f.Name).ToArray(),
                    vm.Right.HasFocus,
                    vm.Right.ActiveTab.HistoryCount - historyBefore);

                Assert.Single(provider.CreatedDirectories);
                Assert.Equal(("/foo/bar", "zzz-new"), provider.CreatedDirectories[0]);
                Assert.False(vm.Right.HasFilter);

                view.Close();
                return seen;
            });

        Assert.Contains("zzz-new", leftFiles);
        Assert.Contains("zzz-new", rightFiles);
        Assert.Equal("zzz-new", leftCursor);
        Assert.Equal("zzz-new", cfwCursor);
        Assert.Equal(new[] { "zzz-new" }, cfwPicked);
        Assert.True(rightFocusedAfter);
        Assert.Equal(0, leftHistoryCount);
    }

    [Fact]
    public void Commit_Failure_ShowsErrorDialog_AndDoesNotSilentlyRename()
    {
        var (errorTitle, errorSummary, canRetry, fileNames) = _avalonia.OnUiThread(() =>
        {
            var provider = new MutableDirectoryProvider(new Dictionary<string, List<FileOrDirectory>>
            {
                ["/workspace"] = [FolderEntry("/workspace/existing", "existing")],
            });
            var dialogs = new ScriptedDialogService(dialog =>
            {
                if (dialog is TextInputDialogViewModel input)
                {
                    input.Text = "existing";
                    return true;
                }

                return true;
            });
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/workspace", [FolderEntry("/workspace/existing", "existing")]);

            vm.CreateNewFolder();
            WaitUntil(() => dialogs.ShownDialogs.OfType<ErrorDialogViewModel>().Any());

            var error = Assert.Single(dialogs.ShownDialogs.OfType<ErrorDialogViewModel>());
            return (error.Title, error.Summary, error.CanRetry, vm.Left.Files.Select(f => f.Name).ToArray());
        });

        Assert.Equal("Could not create folder", errorTitle);
        Assert.Contains("existing", errorSummary);
        Assert.False(canRetry);
        Assert.DoesNotContain(fileNames, name => name.StartsWith("existing (", StringComparison.Ordinal));
    }

    [Fact]
    public void Inline_CollisionValidation_KeepsDialogOpenOnDuplicate_AndRespectsPosixVsWindowsCaseRules()
    {
        var (posixDupBlocked, posixDupMsg, posixPreservedText, posixCaseVariantCloses, winCaseVariantBlocked) =
            _avalonia.OnUiThread(() =>
            {
                var provider = new MutableDirectoryProvider(new Dictionary<string, List<FileOrDirectory>>
                {
                    ["/workspace"] = [FolderEntry("/workspace/folder", "folder")],
                    [@"C:\workspace"] = [FolderEntry(@"C:\workspace\folder", "folder")],
                });

                TextInputDialogViewModel? capturedPosix = null;
                var posixDialogs = new ScriptedDialogService(d =>
                {
                    capturedPosix = Assert.IsType<TextInputDialogViewModel>(d);
                    return false;
                });

                using var posixVm = new MainViewModel(provider, Disposable.Empty, posixDialogs, null, null);
                WaitUntil(() => !posixVm.IsLoading && !posixVm.Left.IsLoading);
                posixVm.Left.SetListing("/workspace", [FolderEntry("/workspace/folder", "folder")]);
                posixVm.CreateNewFolder();
                Dispatcher.UIThread.RunJobs();

                Assert.NotNull(capturedPosix);
                capturedPosix!.Text = "folder";
                capturedPosix.OkCommand.Execute().Subscribe();
                var dupBlocked = capturedPosix.HasValidationError && capturedPosix.DialogResult is null;
                var dupMsg = capturedPosix.ValidationError;
                var preserved = capturedPosix.Text;

                capturedPosix.Text = "Folder";
                capturedPosix.OkCommand.Execute().Subscribe();
                var posixCaseVariant = capturedPosix.DialogResult == true && !capturedPosix.HasValidationError;

                TextInputDialogViewModel? capturedWin = null;
                var winDialogs = new ScriptedDialogService(d =>
                {
                    capturedWin = Assert.IsType<TextInputDialogViewModel>(d);
                    return false;
                });
                using var winVm = new MainViewModel(provider, Disposable.Empty, winDialogs, null, null);
                WaitUntil(() => !winVm.IsLoading && !winVm.Left.IsLoading);
                winVm.Left.SetListing(@"C:\workspace", [FolderEntry(@"C:\workspace\folder", "folder")]);
                winVm.CreateNewFolder();
                Dispatcher.UIThread.RunJobs();

                Assert.NotNull(capturedWin);
                capturedWin!.Text = "Folder";
                capturedWin.OkCommand.Execute().Subscribe();
                var winBlocked = capturedWin.HasValidationError && capturedWin.DialogResult is null;

                return (dupBlocked, dupMsg, preserved, posixCaseVariant, winBlocked);
            });

        Assert.True(posixDupBlocked);
        Assert.Equal("An item named 'folder' already exists.", posixDupMsg);
        Assert.Equal("folder", posixPreservedText);
        Assert.True(posixCaseVariantCloses);
        Assert.True(winCaseVariantBlocked);
    }

    [Fact]
    public void Transient_TransportError_OffersRetry_AndSucceedsOnRetry()
    {
        var (canRetryOffered, createdCalls, hasNewFolder) = _avalonia.OnUiThread(() =>
        {
            var attempts = 0;
            var provider = new MutableDirectoryProvider(new Dictionary<string, List<FileOrDirectory>>
            {
                ["/workspace"] = [FolderEntry("/workspace/alpha", "alpha")],
            })
            {
                FailureFactory = (_, _) => ++attempts == 1
                    ? new RpcException(new Status(StatusCode.Unavailable, "connection reset"))
                    : null,
            };

            var retried = false;
            var dialogs = new ScriptedDialogService(dialog =>
            {
                if (dialog is ErrorDialogViewModel error)
                {
                    retried = error.CanRetry;
                    error.RetryCommand.Execute().Subscribe();
                    return true;
                }

                return false;
            });

            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/workspace", [FolderEntry("/workspace/alpha", "alpha")]);

            var ok = vm.Left.CreateDirectoryAsync("retried-dir").GetAwaiter().GetResult();
            Assert.True(ok);
            WaitUntil(() => vm.Left.Files.Any(f => f.Name == "retried-dir"));

            return (retried, provider.CreatedDirectories.Count, vm.Left.Files.Any(f => f.Name == "retried-dir"));
        });

        Assert.True(canRetryOffered);
        Assert.Equal(2, createdCalls);
        Assert.True(hasNewFolder);
    }

    [Fact]
    public void Creating_Folder_AlwaysClearsActiveFilter_EvenWhenFilterMatches()
    {
        var (hasFilterAfter, filesAfter, cursorAfter) = _avalonia.OnUiThread(() =>
        {
            var provider = new MutableDirectoryProvider(new Dictionary<string, List<FileOrDirectory>>
            {
                ["/workspace"] =
                [
                    FolderEntry("/workspace/alpha", "alpha"),
                    FolderEntry("/workspace/beta", "beta"),
                ],
            });
            var dialogs = new ScriptedDialogService(_ => false);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/workspace",
            [
                FolderEntry("/workspace/alpha", "alpha"),
                FolderEntry("/workspace/beta", "beta"),
            ]);

            vm.Left.HandleText("al");
            Assert.Equal(["alpha"], vm.Left.Files.Select(f => f.Name).ToArray());

            var created = vm.Left.CreateDirectoryAsync("alpha-new").GetAwaiter().GetResult();
            Assert.True(created);
            WaitUntil(() => vm.Left.Files.Any(f => f.Name == "alpha-new"));

            return (vm.Left.HasFilter, vm.Left.Files.Select(f => f.Name).ToArray(), vm.Left.CursorItem?.Name);
        });

        Assert.False(hasFilterAfter);
        Assert.Contains("beta", filesAfter);
        Assert.Contains("alpha-new", filesAfter);
        Assert.Equal("alpha-new", cursorAfter);
    }

    [Fact]
    public void CursorSelection_PrefersExactCase_AndMatchesUnicodeNfcVsNfd()
    {
        var (selectedExactCase, selectedNfdName) = _avalonia.OnUiThread(() =>
        {
            var nfdCafe = "cafe\u0301";
            var nfcCafe = "caf\u00e9";
            var provider = new MutableDirectoryProvider(new Dictionary<string, List<FileOrDirectory>>
            {
                ["/case"] =
                [
                    FolderEntry("/case/folder", "folder"),
                ],
                ["/unicode"] =
                [
                    FolderEntry($"/unicode/{nfdCafe}", nfdCafe),
                ],
            });
            var dialogs = new ScriptedDialogService(_ => false);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.SetListing("/case", [FolderEntry("/case/folder", "folder")]);
            Assert.True(vm.Left.CreateDirectoryAsync("Folder").GetAwaiter().GetResult());
            WaitUntil(() => vm.Left.Files.Any(f => f.Name == "Folder"));
            var exact = vm.Left.CursorItem?.Name;

            vm.Left.SetListing("/unicode", [FolderEntry($"/unicode/{nfdCafe}", nfdCafe)]);
            var navMethod = typeof(PaneViewModel).GetMethod(
                "ApplyListing",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(navMethod);
            navMethod!.Invoke(
                vm.Left,
                ["/unicode", new[] { FolderEntry($"/unicode/{nfdCafe}", nfdCafe) }, "/", false, null, $"/unicode/{nfcCafe}", nfcCafe]);
            var nfd = vm.Left.CursorItem?.Name;

            return (exact, nfd);
        });

        Assert.Equal("Folder", selectedExactCase);
        Assert.Equal("cafe\u0301", selectedNfdName);
    }

    [Fact]
    public void NavigatingAway_DuringInFlightCreateDirectory_DoesNotYankPaneBack()
    {
        var (finalPath, hasTargetEntry) = _avalonia.OnUiThread(() =>
        {
            var createTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new InFlightCreateProvider(
                new Dictionary<string, List<FileOrDirectory>>
                {
                    ["/first"] = [FolderEntry("/first/item", "item")],
                    ["/second"] = [FolderEntry("/second/other", "other")],
                },
                createTcs);
            var dialogs = new ScriptedDialogService(_ => false);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);
            vm.Left.SetListing("/first", [FolderEntry("/first/item", "item")]);

            var createTask = vm.Left.CreateDirectoryAsync("slow-dir");
            vm.Left.NavigateToPath("/second");
            WaitUntil(() => vm.Left.CurrentPath == "/second" && !vm.Left.IsLoading);

            createTcs.SetResult("/first/slow-dir");
            Dispatcher.UIThread.RunJobs();
            Assert.True(createTask.GetAwaiter().GetResult());
            Dispatcher.UIThread.RunJobs();

            return (vm.Left.CurrentPath, vm.Left.Files.Any(f => f.Name == "other"));
        });

        Assert.Equal("/second", finalPath);
        Assert.True(hasTargetEntry);
    }

    [Fact]
    public void Creating_Folder_AtBottomOfLongList_ScrollsNewRowIntoViewport()
    {
        var scrollInfo = _avalonia.OnUiThread(() =>
        {
            var initialEntries = Enumerable.Range(1, 60)
                .Select(i => FolderEntry($"/foo/bar/dir-{i:D2}", $"dir-{i:D2}"))
                .ToList();
            var provider = new MutableDirectoryProvider(new Dictionary<string, List<FileOrDirectory>>
            {
                ["/foo/bar"] = initialEntries,
            });
            var dialogs = new ScriptedDialogService(dialog =>
            {
                if (dialog is TextInputDialogViewModel input)
                {
                    input.Text = "zzz-bottom";
                    return true;
                }

                return false;
            });

            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            var view = new MainView { DataContext = vm, Width = 900, Height = 360 };
            view.Show();

            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.Files.Count == 61);
            var leftCfw = FindFilesView(view, "LeftPane");
            leftCfw.Focus();
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.F7, RawInputModifiers.None, PhysicalKey.F7, null);
            WaitUntil(() => vm.Left.Files.Any(f => f.Name == "zzz-bottom") && leftCfw.CursorItem?.Name == "zzz-bottom");
            for (var i = 0; i < 4; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }

            var scrollViewer = leftCfw.FindAncestorOfType<ScrollViewer>()!;
            var idx = vm.Left.Files.ToList().FindIndex(f => f.Name == "zzz-bottom");
            var res = (leftCfw.CursorItem?.Name, scrollViewer.Offset.Y, scrollViewer.Viewport.Height, scrollViewer.Extent.Height, idx, leftCfw.RowHeight);

            view.Close();
            return res;
        });

        var (cursorName, offsetY, viewportHeight, extentHeight, cursorIndex, rowHeight) = scrollInfo;
        Assert.Equal("zzz-bottom", cursorName);
        var rowTop = cursorIndex * rowHeight;
        var rowBottom = rowTop + rowHeight;
        Assert.True(offsetY > 0,
            $"Expected ScrollViewer to scroll down, but Offset.Y={offsetY}, Viewport.H={viewportHeight}, Extent.H={extentHeight}, idx={cursorIndex}, rowH={rowHeight}.");
        Assert.True(rowTop >= offsetY && rowBottom <= offsetY + viewportHeight + 0.5,
            $"Expected row [{rowTop}, {rowBottom}] within viewport [{offsetY}, {offsetY + viewportHeight}].");
    }

    private sealed class InFlightCreateProvider : FakeFileProvider
    {
        private readonly Dictionary<string, List<FileOrDirectory>> _directories;
        private readonly TaskCompletionSource<string> _tcs;

        public InFlightCreateProvider(
            Dictionary<string, List<FileOrDirectory>> directories,
            TaskCompletionSource<string> tcs)
            : base([])
        {
            _directories = directories;
            _tcs = tcs;
        }

        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            Task.FromResult<IEnumerable<FileOrDirectory>>(
                _directories.TryGetValue(fullPath, out var entries) ? entries.ToList() : []);

        public override Task<string> CreateDirectory(
            string parentPath,
            string name,
            CancellationToken cancellationToken = default) => _tcs.Task;
    }
}

[Collection(UdsServerCollection.Name)]
public sealed class NewFolderGrpcTests : IDisposable
{
    private readonly string _root;

    public NewFolderGrpcTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.NewFolderGrpc.{Guid.NewGuid():N}");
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
    public async Task Uds_CreateDirectory_CreatesFolderAndMapsErrors()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var created = await client.CreateDirectory(_root, "grpc-folder");
        Assert.Equal(Path.Combine(_root, "grpc-folder"), created);
        Assert.True(System.IO.Directory.Exists(created));

        await Assert.ThrowsAsync<PathAlreadyExistsException>(() => client.CreateDirectory(_root, "grpc-folder"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => client.CreateDirectory(Path.Combine(_root, "missing"), "child"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateDirectory(_root, "bad/name"));

        // Regular file as parent maps to FileNotFoundException (NotFound).
        var fileParent = Path.Combine(_root, "regular.txt");
        await File.WriteAllTextAsync(fileParent, "hi");
        await Assert.ThrowsAsync<FileNotFoundException>(() => client.CreateDirectory(fileParent, "child"));

        // Overlong name maps to IOException/ArgumentException, never raw RpcException.
        var overlong = await Assert.ThrowsAnyAsync<Exception>(() =>
            client.CreateDirectory(_root, new string('a', 300)));
        Assert.True(overlong is IOException or ArgumentException, $"Unexpected exception type: {overlong.GetType()}");

        if (!OperatingSystem.IsWindows())
        {
            var dangling = Path.Combine(_root, "grpc-dangling");
            File.CreateSymbolicLink(dangling, Path.Combine(_root, "no-target"));
            await Assert.ThrowsAsync<PathAlreadyExistsException>(() => client.CreateDirectory(_root, "grpc-dangling"));

            if (!string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
            {
                var ro = Path.Combine(_root, "grpc-ro");
                System.IO.Directory.CreateDirectory(ro);
                File.SetUnixFileMode(ro, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try
                {
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.CreateDirectory(ro, "child"));
                }
                finally
                {
                    File.SetUnixFileMode(ro, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
        }
    }
}
