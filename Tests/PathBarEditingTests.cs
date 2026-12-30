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
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Server;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;
using static CrabCommander.Tests.PathBarTestHelpers;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class PathBarEditingTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;

    public PathBarEditingTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.PathBar.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    private sealed class RefusingProvider(IFileProvider inner, Func<string, Exception?> refusalForPath) : IFileProvider
    {
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => inner.GetFiles(fullPath);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath)
        {
            if (refusalForPath(fullPath) is { } ex)
            {
                return Task.FromException<DirectoryListing>(ex);
            }

            return inner.GetDirectoryListing(fullPath);
        }

        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
            => inner.TransferFiles(request, progress, cancellationToken);
        public string GetDefaultPathSync() => inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => inner.GetDefaultPath();
        public Task<string> GetHomePath(CancellationToken cancellationToken = default) => inner.GetHomePath(cancellationToken);
        public Task Connect() => inner.Connect();
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default)
            => inner.CreateDirectory(parentPath, name, cancellationToken);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default)
            => inner.Rename(sourceFullPath, newName, cancellationToken);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default)
            => inner.DeleteFiles(request, progress, cancellationToken);
    }

    private sealed class EmptyHomeProvider(IFileProvider inner) : IFileProvider
    {
        public bool ReturnEmpty { get; set; }
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => inner.GetFiles(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => inner.GetDirectoryListing(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
            => inner.GetDirectoryListing(fullPath, cancellationToken);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
            => inner.TransferFiles(request, progress, cancellationToken);
        public string GetDefaultPathSync() => ReturnEmpty ? string.Empty : inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => ReturnEmpty ? Task.FromResult(string.Empty) : inner.GetDefaultPath();
        public Task<string> GetDefaultPath(CancellationToken cancellationToken)
            => ReturnEmpty ? Task.FromResult(string.Empty) : inner.GetDefaultPath(cancellationToken);
        public Task<string> GetHomePath(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ReturnEmpty ? Task.FromResult(string.Empty) : inner.GetHomePath(cancellationToken);
        }
        public Task Connect() => inner.Connect();
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default)
            => inner.CreateDirectory(parentPath, name, cancellationToken);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default)
            => inner.Rename(sourceFullPath, newName, cancellationToken);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default)
            => inner.DeleteFiles(request, progress, cancellationToken);
    }

    private sealed class GatedDefaultPathProvider(
        IFileProvider inner,
        TaskCompletionSource<bool> releaseGate,
        Action onDefaultPathStart) : IFileProvider
    {
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => inner.GetFiles(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => inner.GetDirectoryListing(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
            => inner.GetDirectoryListing(fullPath, cancellationToken);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
            => inner.TransferFiles(request, progress, cancellationToken);
        public string GetDefaultPathSync() => inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => inner.GetDefaultPath();
        public async Task<string> GetDefaultPath(CancellationToken cancellationToken)
        {
            onDefaultPathStart();
            await releaseGate.Task.WaitAsync(cancellationToken);
            return await inner.GetDefaultPath(cancellationToken);
        }
        public Task<string> GetHomePath(CancellationToken cancellationToken = default) => inner.GetHomePath(cancellationToken);
        public Task Connect() => inner.Connect();
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default)
            => inner.CreateDirectory(parentPath, name, cancellationToken);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default)
            => inner.Rename(sourceFullPath, newName, cancellationToken);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default)
            => inner.DeleteFiles(request, progress, cancellationToken);
    }

    [Fact]
    public void EditPathCommand_IsRegisteredInCommandRegistry_AndOpensEditor()
    {
        _avalonia.OnUiThread(() =>
        {
            var provider = new InMemoryFileProvider("nonexistent.yaml");
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.Left.IsLoading);

            var descriptor = vm.Commands.Get(CommandIds.EditPath);
            Assert.Equal("Edit path", descriptor.Title);
            Assert.Equal("Navigation", descriptor.Category);
            Assert.Equal(CommandGestures.EditPath, descriptor.Gesture);
            Assert.Same(vm.EditPathCommand, descriptor.Command);

            var requested = false;
            vm.Left.PathEditRequested += (_, _) => requested = true;
            descriptor.Command.Execute(null);

            Assert.True(vm.Left.IsEditingPath);
            Assert.Equal(vm.Left.CurrentPath, vm.Left.EditablePathText);
            Assert.True(requested);
            return true;
        });
    }

    [Fact]
    public void LocalFileProvider_SupportsAbsoluteRelativeTildeQuotedAndFilePaths()
    {
        var home = System.IO.Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var docs = System.IO.Directory.CreateDirectory(Path.Combine(home, "docs")).FullName;
        var sub = System.IO.Directory.CreateDirectory(Path.Combine(docs, "nested")).FullName;
        var reportPath = Path.Combine(sub, "report.txt");
        File.WriteAllText(reportPath, "hello");

        var provider = new CustomLocalProvider(home);
        var dialogs = new RecordingDialogService();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == home);

            // Relative navigation to docs/nested/
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "docs/nested/";
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.False(vm.Left.IsEditingPath);
            Assert.Equal(sub, vm.Left.CurrentPath);

            // Relative parent '..'
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "..";
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.Equal(docs, vm.Left.CurrentPath);

            // Tilde '~' expansion
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "~/docs/nested";
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.Equal(sub, vm.Left.CurrentPath);

            // Quoted file path navigates to parent directory and selects the file
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = $"\"{reportPath}\"";
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.Equal(sub, vm.Left.CurrentPath);
            Assert.Equal("report.txt", vm.Left.CursorItem?.Name);
            Assert.Empty(dialogs.ShownDialogs);
            return true;
        });
    }

    [Fact]
    public void InMemoryFileProvider_InvalidAndFilePaths_BehaveConsistently()
    {
        var provider = new InMemoryFileProvider("nonexistent.yaml");
        var dialogs = new RecordingDialogService();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/");

            // Navigate to /var/log/app-logs via editable path bar
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "/var/log/app-logs/";
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.Equal("/var/log/app-logs", vm.Left.CurrentPath);

            // Invalid path stays in edit mode, shows non-modal banner only, preserves listing
            var previousListingCount = vm.Left.Files.Count;
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "/does/not/exist";
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.True(vm.Left.IsEditingPath);
            Assert.Equal("/does/not/exist", vm.Left.EditablePathText);
            Assert.True(vm.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);
            Assert.Equal("/var/log/app-logs", vm.Left.CurrentPath);
            Assert.Equal(previousListingCount, vm.Left.Files.Count);

            // Editing text clears the path-edit error; Escape restores CurrentPath
            vm.Left.EditablePathText = "/var/log";
            Assert.False(vm.Left.HasError);
            vm.Left.CancelEditPath(focusFileList: true);
            Assert.False(vm.Left.IsEditingPath);
            Assert.Equal("/var/log/app-logs", vm.Left.CurrentPath);
            return true;
        });
    }

    [Fact]
    public void PermissionDeniedPath_DoesNotFallBackToParent_AndShowsNonModalError()
    {
        var provider = new RefusingProvider(
            new InMemoryFileProvider("nonexistent.yaml"),
            path => string.Equals(path, "/var/secret", StringComparison.Ordinal)
                ? new UnauthorizedAccessException("Access denied.")
                : null);
        var dialogs = new RecordingDialogService();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/");

            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "/var/secret";
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.True(vm.Left.IsEditingPath);
            Assert.Equal("/var/secret", vm.Left.EditablePathText);
            Assert.Equal("/", vm.Left.CurrentPath);
            Assert.True(vm.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);
            return true;
        });
    }

    [ServerHostFact(Timeout = 30000)]
    public async Task RemoteGrpcProvider_SupportsPathNavigationErrorsAndFileSelection()
    {
        var remoteDir = System.IO.Directory.CreateDirectory(Path.Combine(_root, "remote")).FullName;
        var subDir = System.IO.Directory.CreateDirectory(Path.Combine(remoteDir, "sub")).FullName;
        var filePath = Path.Combine(subDir, "item.txt");
        await File.WriteAllTextAsync(filePath, "remote");

        using var server = ServerHandle.CreateTcpServer(0);
        await server.WaitForReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        var port = Assert.IsType<int>(server.BoundTcpPort);

        using var client = FileGrpcClient.CreateRemoteClient(
            new Uri($"https://127.0.0.1:{port}"),
            server.Certificates,
            server);
        await client.Connect();

        var expectedHome = await new LocalFileProvider().GetHomePath();
        Assert.Equal(expectedHome, await client.GetHomePath());

        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetHomePath(cancelledCts.Token));

        var dialogs = new RecordingDialogService();
        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(client, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.Left.IsLoading);

            // Navigate to remoteDir/sub
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = subDir;
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.Equal(subDir, vm.Left.CurrentPath);

            // Tilde '~' navigates to the server's home directory (distinct from GetDefaultPath '/' when available)
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "~";
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.Equal(expectedHome, vm.Left.CurrentPath);

            // Invalid remote path stays in edit mode with calm error banner (no modal dialog)
            vm.Left.BeginEditPath();
            var missing = Path.Combine(remoteDir, "missing-folder");
            vm.Left.EditablePathText = missing;
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.True(vm.Left.IsEditingPath);
            Assert.True(vm.Left.HasError);
            Assert.Empty(dialogs.ShownDialogs);

            // Pasted remote file path navigates to parent directory and selects file
            vm.Left.EditablePathText = filePath;
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.False(vm.Left.IsEditingPath);
            Assert.Equal(subDir, vm.Left.CurrentPath);
            Assert.Equal("item.txt", vm.Left.CursorItem?.Name);
            return true;
        });
    }

    [Fact]
    public void TabAutocomplete_CompletesUniqueLcpAndCyclesMatches()
    {
        System.IO.Directory.CreateDirectory(Path.Combine(_root, "Alpha"));
        System.IO.Directory.CreateDirectory(Path.Combine(_root, "Docs"));
        System.IO.Directory.CreateDirectory(Path.Combine(_root, "Downloads"));
        File.WriteAllText(Path.Combine(_root, "Dotfile"), "not a dir");

        var provider = new CustomLocalProvider(_root);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _root);

            // Unique directory match appends trailing separator
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "Al";
            Assert.True(AwaitOnUiThread(vm.Left.CompleteEditablePathAsync()));
            Assert.Equal($"Alpha{Path.DirectorySeparatorChar}", vm.Left.EditablePathText);

            // Ambiguous prefix first extends LCP ("D" -> "Do", ignoring file "Dotfile"), then cycles Docs <-> Downloads
            vm.Left.EditablePathText = "D";
            Assert.True(AwaitOnUiThread(vm.Left.CompleteEditablePathAsync()));
            Assert.Equal("Do", vm.Left.EditablePathText);

            Assert.True(AwaitOnUiThread(vm.Left.CompleteEditablePathAsync()));
            Assert.Equal("Docs", vm.Left.EditablePathText);

            Assert.True(AwaitOnUiThread(vm.Left.CompleteEditablePathAsync()));
            Assert.Equal("Downloads", vm.Left.EditablePathText);

            Assert.True(AwaitOnUiThread(vm.Left.CompleteEditablePathAsync(reverse: true)));
            Assert.Equal("Docs", vm.Left.EditablePathText);

            // No matching directory returns false without altering text
            vm.Left.EditablePathText = "Zzz";
            Assert.False(AwaitOnUiThread(vm.Left.CompleteEditablePathAsync()));
            Assert.Equal("Zzz", vm.Left.EditablePathText);
            return true;
        });
    }

    [Fact]
    public void TildeInput_WithEmptyDefaultPath_StaysInEditModeAndShowsError()
    {
        var provider = new EmptyHomeProvider(new CustomLocalProvider(_root));
        var dialogs = new RecordingDialogService();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _root);

            provider.ReturnEmpty = true;
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "~/docs";
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.True(vm.Left.IsEditingPath);
            Assert.Equal("~/docs", vm.Left.EditablePathText);
            Assert.True(vm.Left.HasError);
            Assert.Contains("~", vm.Left.ErrorMessage);
            Assert.Empty(dialogs.ShownDialogs);
            return true;
        });
    }

    [Fact]
    public void EmptyDirectory_InvalidPathAndClearError_RestoresEmptyMessage()
    {
        var emptyDir = System.IO.Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        var provider = new CustomLocalProvider(emptyDir);
        var dialogs = new RecordingDialogService();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == emptyDir);
            Assert.Equal("no files", vm.Left.EmptyMessage);

            // Failed submission shows error and clears EmptyMessage
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = Path.Combine(_root, "missing");
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.True(vm.Left.HasError);
            Assert.Equal(string.Empty, vm.Left.EmptyMessage);

            // Editing restores EmptyMessage
            vm.Left.EditablePathText = Path.Combine(_root, "other");
            Assert.False(vm.Left.HasError);
            Assert.Equal("no files", vm.Left.EmptyMessage);

            // Failed submission followed by CancelEditPath also restores EmptyMessage
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.True(vm.Left.HasError);
            Assert.Equal(string.Empty, vm.Left.EmptyMessage);

            vm.Left.CancelEditPath(focusFileList: true);
            Assert.False(vm.Left.IsEditingPath);
            Assert.False(vm.Left.HasError);
            Assert.Equal("no files", vm.Left.EmptyMessage);
            return true;
        });
    }

    [Fact]
    public void SlowSubmission_InvalidatedByEditOrCompletion_DoesNotNavigateOrCloseEditor()
    {
        var slowDir = System.IO.Directory.CreateDirectory(Path.Combine(_root, "slow")).FullName;
        var alphaDir = System.IO.Directory.CreateDirectory(Path.Combine(_root, "Alpha")).FullName;
        var gate1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started1 = false;
        var gated1 = new GatedListingProvider(
            new CustomLocalProvider(_root),
            path => string.Equals(path, slowDir, StringComparison.Ordinal),
            gate1,
            _ => started1 = true);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(gated1, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _root);

            // Editing EditablePathText while slow submission is in flight cancels/invalidates it
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = slowDir;
            var submitTask1 = vm.Left.SubmitEditablePathAsync();
            WaitUntil(() => started1);

            vm.Left.EditablePathText = "Alpha";
            gate1.TrySetResult(true);
            Assert.False(AwaitOnUiThread(submitTask1));
            Assert.True(vm.Left.IsEditingPath);
            Assert.Equal("Alpha", vm.Left.EditablePathText);
            Assert.Equal(_root, vm.Left.CurrentPath);
            Assert.False(vm.Left.HasError);
            Assert.False(vm.Left.IsLoading);
            return true;
        });

        var gate2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started2 = false;
        var missingAlDir = Path.Combine(_root, "Al");
        var gated2 = new GatedListingProvider(
            new CustomLocalProvider(_root),
            path => string.Equals(path, missingAlDir, StringComparison.Ordinal),
            gate2,
            _ => started2 = true);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(gated2, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _root);

            // Invoking CompleteEditablePathAsync directly while slow submission is in flight invalidates it
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "Al";
            var submitTask2 = vm.Left.SubmitEditablePathAsync();
            WaitUntil(() => started2);

            Assert.True(AwaitOnUiThread(vm.Left.CompleteEditablePathAsync()));
            Assert.Equal($"Alpha{Path.DirectorySeparatorChar}", vm.Left.EditablePathText);
            gate2.TrySetResult(true);
            Assert.False(AwaitOnUiThread(submitTask2));
            Assert.True(vm.Left.IsEditingPath);
            Assert.Equal(_root, vm.Left.CurrentPath);
            Assert.False(vm.Left.HasError);
            return true;
        });
    }

    [Fact]
    public void CancelEditPath_DuringNonPathBarNavigation_DoesNotClearIsLoading()
    {
        var initialDir = System.IO.Directory.CreateDirectory(Path.Combine(_root, "init")).FullName;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshStarted = false;
        var initialLoaded = false;
        var provider = new GatedListingProvider(
            new CustomLocalProvider(initialDir),
            path => initialLoaded && string.Equals(path, initialDir, StringComparison.Ordinal),
            gate,
            _ => refreshStarted = true);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == initialDir);
            initialLoaded = true;

            // Start a normal Refresh() (non-path-bar navigation) and wait until it is in flight
            vm.Left.Refresh();
            WaitUntil(() => refreshStarted && vm.Left.IsLoading);

            // Calling CancelEditPath() while not submitting a path must NOT reset IsLoading
            vm.Left.CancelEditPath(focusFileList: false);
            Assert.True(vm.Left.IsLoading);

            gate.TrySetResult(true);
            WaitUntil(() => !vm.Left.IsLoading);
            return true;
        });
    }

    [Fact]
    public async Task RealLocalFileProvider_GetHomePath_AndTildeNavigation_ResolveUserHome()
    {
        var provider = new LocalFileProvider();
        var expectedHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(expectedHome))
        {
            expectedHome = Environment.GetEnvironmentVariable("HOME");
        }
        if (string.IsNullOrWhiteSpace(expectedHome))
        {
            expectedHome = Environment.GetEnvironmentVariable("USERPROFILE");
        }
        if (string.IsNullOrWhiteSpace(expectedHome))
        {
            expectedHome = provider.GetDefaultPathSync();
        }

        Assert.Equal(expectedHome, await provider.GetHomePath());

        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetHomePath(cancelledCts.Token));

        var dialogs = new RecordingDialogService();
        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !vm.Left.IsLoading);

            // Move to temp directory first so '~' navigation must actually change CurrentPath
            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = _root;
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.Equal(_root, vm.Left.CurrentPath);

            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "~";
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.Equal(expectedHome, vm.Left.CurrentPath);
            Assert.Empty(dialogs.ShownDialogs);
            return true;
        });
    }

    [Fact]
    public async Task InMemoryFileProvider_GetHomePath_PrefersUsersNeoAndFallsBackToRoot()
    {
        var emptyProvider = new InMemoryFileProvider("nonexistent.yaml");
        Assert.Equal("/", await emptyProvider.GetHomePath());

        var yamlPath = Path.Combine(_root, "fs.yaml");
        await File.WriteAllTextAsync(yamlPath, """
            - Name: "Users"
              IsDirectory: true
              Children:
                - Name: "neo"
                  IsDirectory: true
            """);

        var yamlProvider = new InMemoryFileProvider(yamlPath);
        Assert.Equal("/Users/neo", await yamlProvider.GetHomePath());

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(yamlProvider, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == "/");

            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "~";
            Assert.True(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.Equal("/Users/neo", vm.Left.CurrentPath);
            return true;
        });
    }

    [Fact]
    public void SubmitEditablePathAsync_WhenNotEditing_ReturnsFalseWithoutSettingIsLoading()
    {
        var provider = new CustomLocalProvider(_root);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _root);

            Assert.False(vm.Left.IsEditingPath);
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.False(vm.Left.IsLoading);
            Assert.False(vm.Left.IsDelayedLoadingVisible);
            return true;
        });
    }

    [Fact]
    public void OpenNewTab_And_CloseTab_CancelActivePathEditing()
    {
        var provider = new CustomLocalProvider(_root);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _root);

            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "/tmp";
            Assert.True(vm.Left.IsEditingPath);

            vm.Left.OpenNewTab(_root);
            Assert.False(vm.Left.IsEditingPath);
            Assert.Equal(_root, vm.Left.EditablePathText);
            WaitUntil(() => !vm.Left.IsLoading);

            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "/var";
            Assert.True(vm.Left.IsEditingPath);

            Assert.True(vm.Left.CloseTab(vm.Left.ActiveTab));
            Assert.False(vm.Left.IsEditingPath);
            Assert.Equal(_root, vm.Left.EditablePathText);
            WaitUntil(() => !vm.Left.IsLoading);
            return true;
        });
    }

    [Fact]
    public void CompleteEditablePathAsync_CancelsProviderCallOnCancelOrEdit()
    {
        System.IO.Directory.CreateDirectory(Path.Combine(_root, "Alpha"));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialLoaded = false;
        var completionStarted = false;
        CancellationToken capturedToken = default;

        var provider = new GatedListingProvider(
            new CustomLocalProvider(_root),
            path => initialLoaded && string.Equals(path, _root, StringComparison.Ordinal),
            gate,
            _ => completionStarted = true,
            ct => capturedToken = ct);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == _root);
            initialLoaded = true;

            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "Al";
            var completionTask = vm.Left.CompleteEditablePathAsync();
            WaitUntil(() => completionStarted);

            Assert.True(capturedToken.CanBeCanceled);
            Assert.False(capturedToken.IsCancellationRequested);

            vm.Left.CancelEditPath(focusFileList: true);
            Assert.True(capturedToken.IsCancellationRequested);
            Assert.False(AwaitOnUiThread(completionTask));
            Assert.False(vm.Left.IsEditingPath);
            return true;
        });
    }

    [Fact]
    public void RelativePath_WhenCurrentPathIsEmpty_ShowsInlineErrorWithoutModal()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        var provider = new GatedDefaultPathProvider(
            new CustomLocalProvider(_root),
            gate,
            () => started = true);
        var dialogs = new RecordingDialogService();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => started);
            vm.Left.CancelNavigation();
            WaitUntil(() => !vm.Left.IsLoading);
            Assert.Equal(string.Empty, vm.Left.CurrentPath);

            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = "docs";
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.True(vm.Left.IsEditingPath);
            Assert.Equal("docs", vm.Left.EditablePathText);
            Assert.True(vm.Left.HasError);
            Assert.Contains("docs", vm.Left.ErrorMessage);
            Assert.Empty(dialogs.ShownDialogs);
            return true;
        });
    }

    [Fact]
    public void OpenBookmarks_CancelsActivePathEditSynchronouslyAndClearsPathEditError()
    {
        _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.BeginEditPath();
            vm.Left.EditablePathText = Path.Combine(_root, "missing-folder");
            Assert.False(AwaitOnUiThread(vm.Left.SubmitEditablePathAsync()));
            Assert.True(vm.Left.IsEditingPath);
            Assert.True(vm.Left.HasError);

            vm.Left.OpenBookmarks();

            Assert.False(vm.Left.IsEditingPath);
            Assert.Equal(vm.Left.CurrentPath, vm.Left.EditablePathText);
            Assert.False(vm.Left.HasError);
            Assert.True(vm.Bookmarks.IsOpen);
            return true;
        });
    }
}
