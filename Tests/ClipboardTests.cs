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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Services;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class ClipboardTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public ClipboardTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    private sealed class FakeFileClipboardService : IFileClipboardService
    {
        public FileClipboardPayload? CurrentInAppPayload { get; private set; }
        public List<(IReadOnlyList<string> Paths, TransferKind Kind, string ServerKey, bool WroteOs)> SetFileCalls { get; } = [];
        public List<string> CopiedTexts { get; } = [];
        public bool SetTextResult { get; set; } = true;
        public int ClearCalls { get; private set; }
        public int SubscriberCount => Changed?.GetInvocationList().Length ?? 0;

        public event EventHandler? Changed;

        public Task SetFilesAsync(IReadOnlyList<string> paths, TransferKind kind, string serverKey, bool writeToOsClipboard)
        {
            var copy = paths.ToList();
            CurrentInAppPayload = copy.Count == 0 ? null : new FileClipboardPayload(copy, kind, serverKey);
            SetFileCalls.Add((copy, kind, serverKey, writeToOsClipboard));
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task<FileClipboardPayload?> GetFilesAsync(string currentServerKey, bool readFromOsClipboard)
            => Task.FromResult(CurrentInAppPayload);

        public Task<bool> SetTextAsync(string text)
        {
            if (!SetTextResult)
            {
                return Task.FromResult(false);
            }

            CopiedTexts.Add(text);
            return Task.FromResult(true);
        }

        public string? TextToReturn { get; set; }

        public Task<string?> GetTextAsync() => Task.FromResult(TextToReturn ?? CopiedTexts.LastOrDefault());

        public Task ClearFilesAsync()
        {
            ClearCalls++;
            CurrentInAppPayload = null;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedDialogService(Func<IModalDialogViewModel, bool?> onShow) : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();

        public List<object> ShownDialogs { get; } = [];
        public IDialogManager DialogManager => _inner.DialogManager;

        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);
        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);

        public Task<bool?> ShowDialogAsync(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult(onShow(viewModel));
        }

        public Task<bool?> ShowDialogAsync<T>(INotifyPropertyChanged? ownerViewModel, IModalDialogViewModel viewModel)
        {
            ShownDialogs.Add(viewModel);
            return Task.FromResult(onShow(viewModel));
        }

        public bool Activate(INotifyPropertyChanged viewModel) => false;
        public bool Close(INotifyPropertyChanged viewModel) => false;
        public object CreateViewModel(System.Type type) => _inner.CreateViewModel(type);
        public TViewModel CreateViewModel<TViewModel>() => _inner.CreateViewModel<TViewModel>();
    }

    private class TreeFileProvider(
        IReadOnlyDictionary<string, List<FileOrDirectory>> directories,
        IEnumerable<FileOrDirectory> defaultEntries)
        : FakeFileProvider(defaultEntries)
    {
        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            directories.TryGetValue(fullPath, out var list)
                ? Task.FromResult<IEnumerable<FileOrDirectory>>(list)
                : base.GetFiles(fullPath);
    }

    private static FakeFileProvider CreateTwoDirProvider()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        var src = new List<FileOrDirectory>
        {
            new() { Name = "alpha.txt", FullPath = "/src/alpha.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
            new() { Name = "beta.txt", FullPath = "/src/beta.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 20 } },
        };
        var dst = new List<FileOrDirectory>
        {
            new() { Name = "beta.txt", FullPath = "/dst/beta.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 99 } },
        };

        return new TreeFileProvider(
            new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
            {
                ["/src"] = src,
                ["/dst"] = dst,
            },
            src);
    }

    private sealed class SimpleQueryAdaptor<T>(Func<IEnumerable<T>> getter) : IQueryAdaptor<T>
    {
        public IEnumerable<T> GetItems() => getter();
    }

    [Theory]
    [InlineData(TransferKind.Copy, ClipboardFormatCodec.DropEffectCopy)]
    [InlineData(TransferKind.Move, ClipboardFormatCodec.DropEffectMove)]
    public void ClipboardFormatCodec_WindowsDropEffect_RoundTrips(TransferKind kind, int expectedFlag)
    {
        var bytes = ClipboardFormatCodec.EncodeWindowsDropEffect(kind);
        Assert.Equal(4, bytes.Length);
        Assert.Equal(expectedFlag, BitConverter.ToInt32(bytes));
        Assert.True(ClipboardFormatCodec.TryDecodeWindowsDropEffect(bytes, out var decoded));
        Assert.Equal(kind, decoded);
    }

    [Fact]
    public void ClipboardFormatCodec_GnomeCopiedFiles_RoundTripsSpacesAndCutState()
    {
        var paths = new[] { "/tmp/my folder/hello world.txt", "/tmp/plain.txt" };
        var encoded = ClipboardFormatCodec.EncodeGnomeCopiedFiles(paths, TransferKind.Move);

        Assert.True(ClipboardFormatCodec.TryDecodeGnomeCopiedFiles(encoded, out var kind, out var decoded));
        Assert.Equal(TransferKind.Move, kind);
        Assert.Equal(paths, decoded);
    }

    [Theory]
    [InlineData(TransferKind.Copy, false)]
    [InlineData(TransferKind.Move, true)]
    public void ClipboardFormatCodec_KdeCutSelection_RoundTrips(TransferKind kind, bool expectedCut)
    {
        var encoded = ClipboardFormatCodec.EncodeKdeCutSelection(kind);
        Assert.True(ClipboardFormatCodec.TryDecodeKdeCutSelection(encoded, out var isCut));
        Assert.Equal(expectedCut, isCut);
    }

    [Fact]
    public void ClipboardFormatCodec_ParseUriList_IgnoresCommentsAndBlankLines()
    {
        var raw = "# comment\r\nfile:///tmp/one%20file.txt\r\n\r\nfile:///tmp/two.txt\n";
        var parsed = ClipboardFormatCodec.ParseUriList(raw);
        Assert.Equal(["/tmp/one file.txt", "/tmp/two.txt"], parsed);
    }

    [Fact]
    public async Task CopyAndPaste_AcrossPanes_TransfersCopyAndPreservesClipboard()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => true);
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);

        vm.Left.SetListing("/src", await provider.GetFiles("/src"));
        vm.Right.SetListing("/dst", await provider.GetFiles("/dst"));
        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "alpha.txt");

        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Copy);
        Assert.Single(clipboard.SetFileCalls);
        Assert.True(clipboard.SetFileCalls[0].WroteOs);
        Assert.False(vm.Left.IsPathCut("/src/alpha.txt"));

        await vm.Right.PasteFromClipboardAsync();

        var transfer = Assert.Single(provider.Transfers);
        Assert.Equal(TransferKind.Copy, transfer.Kind);
        Assert.Equal("/dst", transfer.TargetDirectory);
        Assert.Equal(["/src/alpha.txt"], transfer.SourcePaths);
        Assert.Equal(0, clipboard.ClearCalls);
    }

    [Fact]
    public async Task CutAndPaste_AcrossPanes_DimsCutItem_TransfersMove_AndClearsClipboard()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => true);
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);

        vm.Left.SetListing("/src", await provider.GetFiles("/src"));
        vm.Right.SetListing("/dst", await provider.GetFiles("/dst"));
        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "alpha.txt");

        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Move);
        Assert.True(vm.Left.IsPathCut("/src/alpha.txt"));
        Assert.False(vm.Left.IsPathCut("/src/beta.txt"));

        await vm.Right.PasteFromClipboardAsync();

        var transfer = Assert.Single(provider.Transfers);
        Assert.Equal(TransferKind.Move, transfer.Kind);
        Assert.Equal("/dst", transfer.TargetDirectory);
        Assert.Equal(1, clipboard.ClearCalls);
        Assert.False(vm.Left.IsPathCut("/src/alpha.txt"));
    }

    [Fact]
    public async Task PasteInSameDirectory_DuplicatesWithRenameForCopy_AndNoOpsForCut()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => true);
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);

        vm.Left.SetListing("/src", await provider.GetFiles("/src"));
        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "alpha.txt");

        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Copy);
        await vm.Left.PasteFromClipboardAsync();

        var copyTransfer = Assert.Single(provider.Transfers);
        Assert.Equal(TransferKind.Copy, copyTransfer.Kind);
        Assert.Equal(TransferCollisionPolicy.Rename, copyTransfer.Collision);
        Assert.Equal("/src", copyTransfer.TargetDirectory);

        provider.Transfers.Clear();
        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Move);
        await vm.Left.PasteFromClipboardAsync();

        Assert.Empty(provider.Transfers);
        Assert.Equal(1, clipboard.ClearCalls);
    }

    [Fact]
    public async Task PasteWithCollision_OpensTransferConfirmDialog_AndHonorsForceMove()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(model =>
        {
            if (model is TransferConfirmViewModel confirm)
            {
                confirm.SelectedCollision = TransferConfirmViewModel.RenameLabel;
                return true;
            }
            return false;
        });
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);

        vm.Left.SetListing("/src", await provider.GetFiles("/src"));
        vm.Right.SetListing("/dst", await provider.GetFiles("/dst"));
        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "beta.txt");

        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Copy);
        await vm.Right.PasteFromClipboardAsync(forceMove: true);

        Assert.IsType<TransferConfirmViewModel>(Assert.Single(dialogs.ShownDialogs));
        var transfer = Assert.Single(provider.Transfers);
        Assert.Equal(TransferKind.Move, transfer.Kind);
        Assert.Equal(TransferCollisionPolicy.Rename, transfer.Collision);
        Assert.Equal(1, clipboard.ClearCalls);
    }

    [Fact]
    public async Task RemoteClipboard_StaysInAppWithoutOsWrite_AndRejectsCrossServerPaste()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => false);
        using var remoteVm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: "ssh://box-a:22", clipboardService: clipboard);

        remoteVm.Left.SetListing("/src", await provider.GetFiles("/src"));
        remoteVm.Right.SetListing("/dst", await provider.GetFiles("/dst"));
        remoteVm.Left.CursorItem = remoteVm.Left.Files.Single(f => f.Name == "alpha.txt");

        await remoteVm.Left.CopyPickedToClipboardAsync(TransferKind.Copy);
        Assert.False(clipboard.SetFileCalls[0].WroteOs);

        await remoteVm.Right.PasteFromClipboardAsync();
        Assert.Single(provider.Transfers);

        // Now paste onto a different server: fails cleanly without calling TransferFiles.
        using var otherVm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);
        otherVm.Left.SetListing("/dst", await provider.GetFiles("/dst"));
        await otherVm.Left.PasteFromClipboardAsync();

        Assert.Single(provider.Transfers);
        var error = Assert.IsType<ErrorDialogViewModel>(Assert.Single(dialogs.ShownDialogs));
        Assert.Equal("Cannot paste across servers", error.Title);
    }

    [Fact]
    public async Task CopyPaths_CopiesSelectedPaths_ExcludingParentRow()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => false);
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);

        vm.Left.SetListing("/src", await provider.GetFiles("/src"), parentPath: "/");
        var parent = vm.Left.Files[0];
        var alpha = vm.Left.Files.Single(f => f.Name == "alpha.txt");
        var beta = vm.Left.Files.Single(f => f.Name == "beta.txt");
        vm.Left.PickedItems = new SimpleQueryAdaptor<FileViewModel>(() => [parent, alpha, beta]);

        await vm.Left.CopyPickedPathsAsync();

        var copied = Assert.Single(clipboard.CopiedTexts);
        Assert.Equal($"/src/alpha.txt{Environment.NewLine}/src/beta.txt", copied);
    }

    [Fact]
    public void ClipboardShortcuts_ActOnFocusedFilesView_AndDoNotHijackCommandPaletteTextBox()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;
        var clipboard = new FakeFileClipboardService();

        var (fileCallsAfterPaneShortcuts, fileCallsAfterPaletteShortcut) = _avalonia.OnUiThread(() =>
        {
            var provider = CreateTwoDirProvider();
            var dialogs = new ScriptedDialogService(_ => false);
            using var vm = new MainViewModel(
                provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
                serverKey: ServerScopeKey.Local, clipboardService: clipboard);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();

            try
            {
                var deadline = Environment.TickCount64 + 4000;
                while (Environment.TickCount64 < deadline && (vm.IsLoading || vm.Left.IsLoading || vm.Left.Files.Count == 0))
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(10);
                }

                vm.Left.SetListing("/src", provider.GetFiles("/src").GetAwaiter().GetResult());
                var filesView = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
                    .GetVisualDescendants().OfType<CustomFilesView>().Single();
                filesView.Focus();
                Dispatcher.UIThread.RunJobs();

                view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                view.KeyPress(Key.C, mod, PhysicalKey.C, null);
                Dispatcher.UIThread.RunJobs();
                var afterPaneCopy = clipboard.SetFileCalls.Count;

                vm.ShowCommandPaletteCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var queryBox = view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "QueryBox");
                queryBox.Text = "copy";
                queryBox.SelectAll();
                queryBox.Focus();
                Dispatcher.UIThread.RunJobs();

                view.KeyPress(Key.X, mod, PhysicalKey.X, null);
                Dispatcher.UIThread.RunJobs();
                var afterPalette = clipboard.SetFileCalls.Count;

                return (afterPaneCopy, afterPalette);
            }
            finally
            {
                view.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });

        Assert.Equal(1, fileCallsAfterPaneShortcuts);
        Assert.Equal(1, fileCallsAfterPaletteShortcut);
    }

    [Fact]
    public void ClipboardFormatCodec_UriEncoding_PreservesHashQuestionPercentAndSpaces()
    {
        var paths = new[]
        {
            "/tmp/report#1.txt",
            "/tmp/what?.txt",
            "/tmp/100%20ok.txt",
            "/tmp/my folder/a#b?c%20d.txt",
        };

        var uriList = string.Join("\r\n", paths.Select(ClipboardFormatCodec.ToFileUriString));
        Assert.Equal(paths, ClipboardFormatCodec.ParseUriList(uriList));

        var encoded = ClipboardFormatCodec.EncodeGnomeCopiedFiles(paths, TransferKind.Move);
        Assert.True(ClipboardFormatCodec.TryDecodeGnomeCopiedFiles(encoded, out var kind, out var decoded));
        Assert.Equal(TransferKind.Move, kind);
        Assert.Equal(paths, decoded);
    }

    [Fact]
    public void ClipboardFormatCodec_ToFileUriString_HandlesWindowsDriveAndUncPaths()
    {
        Assert.Equal(
            "file:///C:/Users/report%231/100%2520ok.txt",
            ClipboardFormatCodec.ToFileUriString(@"C:\Users\report#1\100%20ok.txt"));
        Assert.Equal("file:///C:/", ClipboardFormatCodec.ToFileUriString(@"C:\"));
        Assert.Equal(
            "file://server/share/dir%231/file%3F.txt",
            ClipboardFormatCodec.ToFileUriString(@"\\server\share\dir#1\file?.txt"));

        Assert.True(ClipboardFormatCodec.TryParseFileUri(
            "file:///C:/Users/report%231/100%2520ok.txt",
            isWindows: true,
            out var winLocalPath));
        Assert.Contains("report#1", winLocalPath, StringComparison.Ordinal);
        Assert.Contains("100%20ok.txt", winLocalPath, StringComparison.Ordinal);

        Assert.True(ClipboardFormatCodec.TryParseFileUri(
            "file://server/share/dir%231/file%3F.txt",
            isWindows: true,
            out var uncLocalPath));
        Assert.Contains("server", uncLocalPath, StringComparison.Ordinal);
        Assert.Contains("file?.txt", uncLocalPath, StringComparison.Ordinal);
    }

    [Fact]
    public void ClipboardFormatCodec_ParseUriList_StripsTrailingNulAndUtf8Bom()
    {
        var raw = "\uFEFF# comment\r\n\uFEFFfile:///tmp/first.txt\0\r\nfile:///tmp/second.txt\0";
        var parsed = ClipboardFormatCodec.ParseUriList(raw);
        Assert.Equal(["/tmp/first.txt", "/tmp/second.txt"], parsed);

        var gnomeBytes = Encoding.UTF8.GetBytes("\uFEFFcut\nfile:///tmp/cut%23file.txt\0");
        Assert.True(ClipboardFormatCodec.TryDecodeGnomeCopiedFiles(gnomeBytes, out var kind, out var gnomePaths));
        Assert.Equal(TransferKind.Move, kind);
        Assert.Equal(["/tmp/cut#file.txt"], gnomePaths);

        var kdeBytes = Encoding.UTF8.GetBytes("\uFEFF1\0\n");
        Assert.True(ClipboardFormatCodec.TryDecodeKdeCutSelection(kdeBytes, out var isCut));
        Assert.True(isCut);
    }

    [Fact]
    public void ClipboardFormatCodec_TryParseFileUri_RejectsNonLocalhostOnPosix_AllowsLocalhost()
    {
        Assert.False(ClipboardFormatCodec.TryParseFileUri("file://otherhost/tmp/evil.txt", isWindows: false, out _));

        Assert.True(ClipboardFormatCodec.TryParseFileUri("file://localhost/tmp/ok.txt", isWindows: false, out var localhostPath));
        Assert.Equal("/tmp/ok.txt", localhostPath);

        Assert.True(ClipboardFormatCodec.TryParseFileUri("file:///tmp/ok.txt", isWindows: false, out var emptyHostPath));
        Assert.Equal("/tmp/ok.txt", emptyHostPath);
    }

    [Fact]
    public void AvaloniaFileClipboardService_LocalSetGetSetTextAndClear_WorksEndToEnd()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc-clip-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(tempDir);
        var filePath = Path.Combine(tempDir, "alpha.txt");
        var subDirPath = Path.Combine(tempDir, "subdir");
        File.WriteAllText(filePath, "hello");
        System.IO.Directory.CreateDirectory(subDirPath);

        try
        {
            _avalonia.OnUiThread(() =>
            {
                var window = new Window();
                window.Show();
                try
                {
                    var storageProvider = TopLevel.GetTopLevel(window)!.StorageProvider;
                    var backend = new FakeClipboardBackend();
                    var service = new AvaloniaFileClipboardService(() => backend, () => storageProvider);
                    var changedCount = 0;
                    service.Changed += (_, _) => changedCount++;

                    service.SetFilesAsync([filePath, subDirPath], TransferKind.Move, ServerScopeKey.Local, writeToOsClipboard: true).GetAwaiter().GetResult();
                    Assert.Equal(1, changedCount);
                    Assert.NotNull(backend.CurrentData);

                    var readBack = service.GetFilesAsync(ServerScopeKey.Local, readFromOsClipboard: true).GetAwaiter().GetResult();
                    Assert.NotNull(readBack);
                    Assert.True(readBack.IsFromOsClipboard);
                    Assert.Equal(TransferKind.Move, readBack.Kind);
                    Assert.Equal([filePath, subDirPath], readBack.Paths);
                    Assert.Single(backend.ReturnedDataTransfers);
                    Assert.True(backend.ReturnedDataTransfers[0].IsDisposed);

                    // SetTextAsync clears OS-backed file payload and notifies subscribers.
                    Assert.True(service.SetTextAsync(filePath).GetAwaiter().GetResult());
                    Assert.Equal(2, changedCount);
                    Assert.Null(service.CurrentInAppPayload);
                    Assert.Equal(filePath, backend.LastText);
                    Assert.Null(service.GetFilesAsync(ServerScopeKey.Local, readFromOsClipboard: true).GetAwaiter().GetResult());

                    // Failure in SetTextAsync returns false without wiping state.
                    service.SetFilesAsync([filePath], TransferKind.Move, ServerScopeKey.Local, writeToOsClipboard: true).GetAwaiter().GetResult();
                    backend.ThrowOnWrite = true;
                    Assert.False(service.SetTextAsync(filePath).GetAwaiter().GetResult());
                    Assert.NotNull(service.CurrentInAppPayload);

                    // ClearFilesAsync resets in-app state and clears OS clipboard because it was written.
                    backend.ThrowOnWrite = false;
                    service.ClearFilesAsync().GetAwaiter().GetResult();
                    Assert.Equal(1, backend.ClearCalls);
                    Assert.Null(service.CurrentInAppPayload);

                    // Null TopLevel clipboard reports SetTextAsync failure cleanly.
                    var nullTopLevelService = new AvaloniaFileClipboardService(() => null);
                    Assert.False(nullTopLevelService.SetTextAsync("x").GetAwaiter().GetResult());
                    return true;
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            });
        }
        finally
        {
            if (System.IO.Directory.Exists(tempDir))
            {
                System.IO.Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AvaloniaFileClipboardService_SetTextAsync_PreservesRemoteInAppPayload_AndClearSkipsOs()
    {
        var backend = new FakeClipboardBackend();
        var service = new AvaloniaFileClipboardService(() => backend, () => null);

        await service.SetFilesAsync(["/remote/file.txt"], TransferKind.Move, "ssh://box-a:22", writeToOsClipboard: false);
        Assert.True(await service.SetTextAsync("/remote/file.txt"));
        Assert.NotNull(service.CurrentInAppPayload);
        Assert.Equal("ssh://box-a:22", service.CurrentInAppPayload.SourceServerKey);

        await service.ClearFilesAsync();
        Assert.Equal(0, backend.ClearCalls);
    }

    [Fact]
    public async Task AvaloniaFileClipboardService_ReadsExternalUriListAndCutMarkers()
    {
        var backend = new FakeClipboardBackend();
        var service = new AvaloniaFileClipboardService(() => backend, () => null);

        var external = new DataTransfer();
        var item = new DataTransferItem();
        item.Set(
            DataFormat.CreateBytesPlatformFormat(ClipboardFormatCodec.UriListFormatName),
            Encoding.UTF8.GetBytes("file:///tmp/ext%231.txt\r\n"));
        item.Set(
            DataFormat.CreateBytesPlatformFormat(ClipboardFormatCodec.KdeCutSelectionFormatName),
            ClipboardFormatCodec.EncodeKdeCutSelection(TransferKind.Move));
        external.Add(item);
        backend.SeedExternalData(external);

        var payload = await service.GetFilesAsync(ServerScopeKey.Local, readFromOsClipboard: true);
        Assert.NotNull(payload);
        Assert.True(payload.IsFromOsClipboard);
        Assert.Equal(TransferKind.Move, payload.Kind);
        Assert.Equal(["/tmp/ext#1.txt"], payload.Paths);

        // Preferred DropEffect move marker without KDE/GNOME markers.
        var winExternal = new DataTransfer();
        var winItem = new DataTransferItem();
        winItem.Set(
            DataFormat.CreateBytesPlatformFormat(ClipboardFormatCodec.UriListFormatName),
            Encoding.UTF8.GetBytes("file:///tmp/win.txt\r\n"));
        winItem.Set(
            DataFormat.CreateBytesPlatformFormat(ClipboardFormatCodec.PreferredDropEffectFormatName),
            ClipboardFormatCodec.EncodeWindowsDropEffect(TransferKind.Move));
        winExternal.Add(winItem);
        backend.SeedExternalData(winExternal);

        var winPayload = await service.GetFilesAsync(ServerScopeKey.Local, readFromOsClipboard: true);
        Assert.NotNull(winPayload);
        Assert.Equal(TransferKind.Move, winPayload.Kind);
        Assert.Equal(["/tmp/win.txt"], winPayload.Paths);

        // When OS clipboard contains matching paths without a cut marker (e.g., macOS),
        // fall back to matching in-app Move intent.
        await service.SetFilesAsync(["/tmp/macos.txt"], TransferKind.Move, ServerScopeKey.Local, writeToOsClipboard: false);
        var macExternal = new DataTransfer();
        var macItem = new DataTransferItem();
        macItem.Set(
            DataFormat.CreateBytesPlatformFormat(ClipboardFormatCodec.UriListFormatName),
            Encoding.UTF8.GetBytes("file:///tmp/macos.txt\r\n"));
        macExternal.Add(macItem);
        backend.SeedExternalData(macExternal);

        var macPayload = await service.GetFilesAsync(ServerScopeKey.Local, readFromOsClipboard: true);
        Assert.NotNull(macPayload);
        Assert.True(macPayload.IsFromOsClipboard);
        Assert.Equal(TransferKind.Move, macPayload.Kind);
        Assert.Equal(["/tmp/macos.txt"], macPayload.Paths);
    }

    private sealed class ControlledTransferFileProvider(
        IReadOnlyDictionary<string, List<FileOrDirectory>> directories,
        IEnumerable<FileOrDirectory> defaultEntries,
        Func<TransferRequest, CancellationToken, Task<TransferResult>> onTransfer)
        : TreeFileProvider(directories, defaultEntries)
    {
        public override Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Transfers.Add(request);
            return onTransfer(request, cancellationToken);
        }
    }

    [Fact]
    public async Task CutAndPaste_PreservesClipboard_WhenCancelledOrAllSkipped()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        var src = new List<FileOrDirectory>
        {
            new() { Name = "alpha.txt", FullPath = "/src/alpha.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
        };
        var dst = new List<FileOrDirectory>();
        var dirs = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/src"] = src,
            ["/dst"] = dst,
        };

        var mode = 0;
        var provider = new ControlledTransferFileProvider(dirs, src, (_, _) => mode switch
        {
            0 => Task.FromResult(new TransferResult { Cancelled = true, FilesTransferred = 0, FilesTotal = 1 }),
            1 => Task.FromException<TransferResult>(new OperationCanceledException()),
            _ => Task.FromResult(new TransferResult { FilesTransferred = 0, DirectoriesTransferred = 0, Skipped = 1, SkippedPaths = ["/src/alpha.txt"], FilesTotal = 1 }),
        });

        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => true);
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);
        vm.Left.SetListing("/src", src);
        vm.Right.SetListing("/dst", dst);
        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "alpha.txt");

        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Move);

        for (mode = 0; mode < 3; mode++)
        {
            await vm.Right.PasteFromClipboardAsync();
            Assert.Equal(0, clipboard.ClearCalls);
            Assert.True(vm.Left.IsPathCut("/src/alpha.txt"));
        }
    }

    [Fact]
    public async Task PasteFromClipboardAsync_IgnoresReentrantPasteWhileTransferring()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        var src = new List<FileOrDirectory>
        {
            new() { Name = "alpha.txt", FullPath = "/src/alpha.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
        };
        var dst = new List<FileOrDirectory>();
        var dirs = new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/src"] = src,
            ["/dst"] = dst,
        };

        var firstTcs = new TaskCompletionSource<TransferResult>();
        var provider = new ControlledTransferFileProvider(dirs, src, (_, _) => firstTcs.Task);
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => true);
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);
        vm.Left.SetListing("/src", src);
        vm.Right.SetListing("/dst", dst);
        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "alpha.txt");

        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Move);

        var firstPaste = vm.Right.PasteFromClipboardAsync();
        Assert.True(vm.Right.IsTransferring);

        await vm.Right.PasteFromClipboardAsync();
        Assert.Single(provider.Transfers);
        Assert.Equal(0, clipboard.ClearCalls);

        firstTcs.SetResult(new TransferResult { FilesTransferred = 1, FilesTotal = 1 });
        await firstPaste;

        Assert.Single(provider.Transfers);
        Assert.Equal(1, clipboard.ClearCalls);
    }

    [Fact]
    public async Task PasteWithCollision_HiddenByQuickFilter_StillOpensTransferConfirmDialog()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(model =>
        {
            if (model is TransferConfirmViewModel confirm)
            {
                confirm.SelectedCollision = TransferConfirmViewModel.RenameLabel;
                return true;
            }
            return false;
        });
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);

        vm.Left.SetListing("/src", await provider.GetFiles("/src"));
        vm.Right.SetListing("/dst", await provider.GetFiles("/dst"));
        vm.Right.HandleText("zzz");
        Assert.Empty(vm.Right.Files);

        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "beta.txt");
        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Copy);
        await vm.Right.PasteFromClipboardAsync();

        Assert.IsType<TransferConfirmViewModel>(Assert.Single(dialogs.ShownDialogs));
        var transfer = Assert.Single(provider.Transfers);
        Assert.Equal(TransferCollisionPolicy.Rename, transfer.Collision);
    }

    [Fact]
    public async Task PasteAcrossPanes_PreservesOppositePaneFilter_AndRefocusesAfterDialogs()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => false);
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);

        vm.Left.SetListing("/src", await provider.GetFiles("/src"));
        vm.Right.SetListing("/dst", await provider.GetFiles("/dst"));
        vm.Left.HandleText("alpha");
        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "alpha.txt");

        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Move);
        await vm.Right.PasteFromClipboardAsync();
        Assert.Equal("alpha", vm.Left.Filter);

        var focusCount = 0;
        vm.Right.FocusRequested += (_, _) => focusCount++;

        // Cancel collision dialog -> FocusRequested fires.
        vm.Left.HandleEscape();
        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "beta.txt");
        await vm.Left.CopyPickedToClipboardAsync(TransferKind.Copy);
        await vm.Right.PasteFromClipboardAsync();
        Assert.Equal(1, focusCount);

        // Cross-server failure dialog -> FocusRequested fires.
        await clipboard.SetFilesAsync(["/src/alpha.txt"], TransferKind.Copy, "ssh://other:22", writeToOsClipboard: false);
        await vm.Right.PasteFromClipboardAsync();
        Assert.Equal(2, focusCount);
    }

    [Fact]
    public void MainViewModel_Dispose_UnsubscribesClipboardChanged()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => false);
        var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);

        Assert.Equal(1, clipboard.SubscriberCount);
        vm.Dispose();
        Assert.Equal(0, clipboard.SubscriberCount);
    }

    [Fact]
    public async Task CopyPickedPathsAsync_FallsBackToCursorWhenPickedEmpty_AndReportsSetTextFailure()
    {
        var provider = CreateTwoDirProvider();
        var clipboard = new FakeFileClipboardService();
        var dialogs = new ScriptedDialogService(_ => false);
        using var vm = new MainViewModel(
            provider, Disposable.Empty, dialogs, settingsService: null, themeCatalog: null,
            serverKey: ServerScopeKey.Local, clipboardService: clipboard);

        vm.Left.SetListing("/src", await provider.GetFiles("/src"));
        vm.Left.PickedItems = new SimpleQueryAdaptor<FileViewModel>(() => []);
        vm.Left.CursorItem = vm.Left.Files.Single(f => f.Name == "alpha.txt");

        await vm.Left.CopyPickedPathsAsync();
        Assert.Equal("/src/alpha.txt", Assert.Single(clipboard.CopiedTexts));
        Assert.Equal("Copied path: /src/alpha.txt", vm.Left.TransferStatus);

        clipboard.SetTextResult = false;
        await vm.Left.CopyPickedPathsAsync();
        Assert.StartsWith("Error:", vm.Left.TransferStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AvaloniaFileClipboardService_SetTextAsync_And_GetTextAsync_RoundTrip()
    {
        var backend = new FakeClipboardBackend();
        var service = new AvaloniaFileClipboardService(() => backend, () => null);

        Assert.Null(await service.GetTextAsync());

        var wrote = await service.SetTextAsync("/tmp/crab-demo/README.md");
        Assert.True(wrote);
        Assert.Equal("/tmp/crab-demo/README.md", await service.GetTextAsync());

        backend.ThrowOnWrite = true;
        Assert.False(await service.SetTextAsync("/tmp/other"));
    }

    private sealed class FakeClipboardBackend : IOsClipboardBackend
    {
        public IAsyncDataTransfer? CurrentData { get; private set; }
        public string? LastText { get; private set; }
        public List<TrackingDataTransfer> ReturnedDataTransfers { get; } = [];
        public int ClearCalls { get; private set; }
        public bool ThrowOnWrite { get; set; }

        public void SeedExternalData(IAsyncDataTransfer transfer) => CurrentData = transfer;

        public Task ClearAsync()
        {
            ClearCalls++;
            CurrentData = null;
            LastText = null;
            return Task.CompletedTask;
        }

        public Task SetDataAsync(IAsyncDataTransfer dataTransfer)
        {
            if (ThrowOnWrite)
            {
                throw new InvalidOperationException("Clipboard write failed");
            }

            CurrentData = dataTransfer;
            return Task.CompletedTask;
        }

        public Task SetTextAsync(string text)
        {
            if (ThrowOnWrite)
            {
                throw new InvalidOperationException("Clipboard text write failed");
            }

            CurrentData = null;
            LastText = text;
            return Task.CompletedTask;
        }

        public Task<string?> TryGetTextAsync() => Task.FromResult(LastText);

        public Task<IAsyncDataTransfer?> TryGetDataAsync()
        {
            if (CurrentData is null)
            {
                return Task.FromResult<IAsyncDataTransfer?>(null);
            }

            var wrapper = new TrackingDataTransfer(CurrentData);
            ReturnedDataTransfers.Add(wrapper);
            return Task.FromResult<IAsyncDataTransfer?>(wrapper);
        }
    }

    private sealed class TrackingDataTransfer(IAsyncDataTransfer inner) : IAsyncDataTransfer
    {
        public bool IsDisposed { get; private set; }
        public IReadOnlyList<DataFormat> Formats => inner.Formats;
        public IReadOnlyList<IAsyncDataTransferItem> Items => inner.Items;

        public void Dispose() => IsDisposed = true;
    }
}
