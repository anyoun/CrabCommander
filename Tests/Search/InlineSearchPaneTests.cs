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
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.gRpc;
using CrabCommander.Common.Search;
using CrabCommander.Common.Server;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Models;
using CrabCommander.UI.Services;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;
using DomainSearch = CrabCommander.Common.Search;
using SearchHistoryEntry = CrabCommander.UI.Models.SearchHistoryEntry;

namespace CrabCommander.Tests.Search;

/// <summary>
/// Unit and headless UI acceptance tests for <see cref="PaneListingMode.InlineSearch"/>,
/// regular listing fidelity, grouped content matches, in-place mutations, read-only guards,
/// duplicate-basename transfers, relative folder preservation, and <see cref="CustomFilesView"/>.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class InlineSearchPaneTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _tempDir;
    private readonly string _dbPath;

    public InlineSearchPaneTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _tempDir = Path.Combine(Path.GetTempPath(), $"CrabCommander.InlineSearch.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "settings.db");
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void FilenameSearch_SetsInlineSearchMode_UsesFileSearchColumns_OmitsParentRow_AndFormatsLocations()
    {
        var inner = CreateSampleWorkspaceProvider();
        var spy = new SpyInMemoryProvider(inner);

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(spy);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var spec = new PaneSearchSpec("/workspace", "ext:cs", IsContentMode: false);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(spec));

            Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);
            Assert.True(vm.Left.IsInlineSearchMode);
            Assert.Equal(spec, vm.Left.SearchContext.ActiveSpec);
            Assert.False(vm.Left.SearchContext.IsSearching);
            Assert.False(vm.Left.SearchContext.IsCachedSnapshot);
            Assert.Equal(FileColumns.FileSearchColumns, vm.Left.Columns);
            Assert.DoesNotContain(vm.Left.Files, f => f is ParentDirectoryFileViewModel);

            var results = vm.Left.Files.OfType<SearchResultFileViewModel>().ToList();
            Assert.Equal(3, results.Count);
            Assert.Equal(results.Count, vm.Left.Files.Count);

            var rootItem = results.Single(r => r.FullPath == "/workspace/Root.cs");
            Assert.Equal(".", rootItem.Location);
            Assert.False(rootItem.IsGroupedContentRow);

            var nestedItem = results.Single(r => r.FullPath == "/workspace/src/nested/Deep.cs");
            Assert.StartsWith("src/nested", nestedItem.Location, StringComparison.Ordinal);

            return true;
        });
    }

    [Fact]
    public void ContentSearch_UsesContentSearchColumns_GroupsMatches_TogglesExpand_AndSortsKeepingChildrenAttached()
    {
        var inner = CreateSampleWorkspaceProvider();
        var spy = new SpyInMemoryProvider(inner);

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(spy);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var spec = new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(spec));

            Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);
            Assert.Equal(FileColumns.ContentSearchColumns, vm.Left.Columns);
            Assert.DoesNotContain(vm.Left.Files, f => f is ParentDirectoryFileViewModel);

            var parents = vm.Left.Files.OfType<SearchResultFileViewModel>().ToList();
            var matchLines = vm.Left.Files.OfType<SearchMatchLineFileViewModel>().ToList();
            Assert.Equal(2, parents.Count);
            Assert.True(matchLines.Count >= 3);
            Assert.All(parents, p =>
            {
                Assert.True(p.IsGroupedContentRow);
                Assert.True(p.HitCount > 0);
                Assert.True(p.IsExpanded);
            });
            Assert.All(matchLines, line =>
            {
                Assert.Equal(line.ParentResult.FullPath, line.FullPath);
                Assert.NotEmpty(line.Submatches);
            });

            // Collapse one parent via ToggleSearchResultExpanded -> hides only its child match lines.
            var targetParent = parents.Single(p => p.FullPath == "/workspace/src/App.cs");
            var targetChildCount = vm.Left.Files.OfType<SearchMatchLineFileViewModel>()
                .Count(m => ReferenceEquals(m.ParentResult, targetParent));
            Assert.True(targetChildCount >= 2);

            vm.Left.ToggleSearchResultExpanded(targetParent);
            Assert.False(targetParent.IsExpanded);
            Assert.DoesNotContain(vm.Left.Files.OfType<SearchMatchLineFileViewModel>(),
                m => ReferenceEquals(m.ParentResult, targetParent));
            Assert.Contains(vm.Left.Files.OfType<SearchMatchLineFileViewModel>(),
                m => !ReferenceEquals(m.ParentResult, targetParent));

            // Re-expand restores its child match lines immediately underneath it.
            vm.Left.ToggleSearchResultExpanded(targetParent);
            Assert.True(targetParent.IsExpanded);
            Assert.Equal(targetChildCount, vm.Left.Files.OfType<SearchMatchLineFileViewModel>()
                .Count(m => ReferenceEquals(m.ParentResult, targetParent)));

            // Sorting grouped entries by every column & direction keeps child match lines attached beneath their parent.
            var snapshot = vm.Left.Files.ToList();
            foreach (var col in FileColumns.ContentSearchColumns)
            {
                foreach (var dir in new[] { SortDirection.Ascending, SortDirection.Descending })
                {
                    var sorted = FileColumnSorter.Sort(snapshot, new TabSortSpec(col.Id, dir), FileColumns.ContentSearchColumns);
                    Assert.DoesNotContain(sorted, f => f is ParentDirectoryFileViewModel);
                    Assert.Equal(snapshot.Count, sorted.Count);

                    SearchResultFileViewModel? currentParent = null;
                    foreach (var entry in sorted)
                    {
                        if (entry is SearchResultFileViewModel sr)
                        {
                            currentParent = sr;
                        }
                        else if (entry is SearchMatchLineFileViewModel line)
                        {
                            Assert.NotNull(currentParent);
                            Assert.Same(currentParent, line.ParentResult);
                        }
                    }
                }
            }

            return true;
        });
    }

    [Theory]
    [InlineData(PaneViewMode.Thumbnails)]
    [InlineData(PaneViewMode.ThumbnailsOverlay)]
    public void ThumbnailsViewMode_ForcesDetailsLayoutDuringInlineSearch_AndRestoresOnExit(PaneViewMode initialMode)
    {
        var inner = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(inner);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            vm.Left.SetViewMode(initialMode);
            Assert.True(vm.Left.IsThumbnailView);
            Assert.False(vm.Left.IsDetailsView);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "ext:cs", IsContentMode: false)));
            Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);
            Assert.True(vm.Left.IsDetailsView);
            Assert.False(vm.Left.IsThumbnailView);
            Assert.Equal(FileColumns.FileSearchColumns, vm.Left.Columns);

            vm.Left.ExitInlineSearch();
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.Directory && !vm.Left.IsLoading);

            Assert.Equal("/workspace", vm.Left.CurrentPath);
            Assert.Equal(initialMode, vm.Left.ViewMode);
            Assert.True(vm.Left.IsThumbnailView);
            Assert.Equal(FileColumns.DefaultColumns, vm.Left.Columns);
            return true;
        });
    }

    [Fact]
    public void HandleBackspace_InInlineSearch_IsNoOpWithoutFilter_AndTrimsFilterWhenFiltered()
    {
        var inner = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(inner);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace/src");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace/src" && !vm.Left.IsLoading);

            var spec = new PaneSearchSpec("/workspace", "ext:cs", IsContentMode: false);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(spec));
            DrainUi();
            Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);
            Assert.False(vm.Left.HasFilter);
            Assert.True(vm.Left.Files.Count >= 2);

            var leftList = FindFilesView(view, "LeftPane");
            leftList.Focus();
            DrainUi();

            // Move cursor past row 0 and mark row 1, then press Key.Back via CustomFilesView.
            view.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            DrainUi();
            var markedBefore = leftList.MarkedItems.GetItems().ToList();
            var cursorBefore = leftList.CursorItem;
            Assert.Single(markedBefore);
            Assert.Same(vm.Left.Files[1], cursorBefore);

            // Backspace with no quick filter must NOT navigate up, exit InlineSearch, reset cursor, or clear marks.
            view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            DrainUi();
            Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);
            Assert.Equal(spec, vm.Left.SearchContext.ActiveSpec);
            Assert.Same(cursorBefore, leftList.CursorItem);
            Assert.Single(leftList.MarkedItems.GetItems());

            // With a quick filter, Backspace trims filter text while staying in InlineSearch.
            Assert.True(vm.Left.HandleText("ap"));
            Assert.True(vm.Left.HasFilter);
            Assert.Equal("ap", vm.Left.Filter);

            Assert.True(vm.Left.HandleBackspace());
            Assert.Equal("a", vm.Left.Filter);
            Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);

            Assert.True(vm.Left.HandleBackspace());
            Assert.False(vm.Left.HasFilter);
            Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);
            view.Close();
            return true;
        });
    }

    [Fact]
    public void HistoryAndCtrlR_RestoreCachedSnapshotOnAltLeftRight_AndRequeryOnRefreshWithoutGetDirectoryListing()
    {
        var inner = CreateSampleWorkspaceProvider();
        var spy = new SpyInMemoryProvider(inner);

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(spy);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var leftList = FindFilesView(view, "LeftPane");
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "*.cs", IsContentMode: false)));
            Assert.Equal(1, spy.SearchFilesCalls);
            Assert.False(vm.Left.SearchContext.IsCachedSnapshot);

            // Alt+Left back to /workspace, then Alt+Right forward -> cached snapshot, zero new SearchFiles calls.
            view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.Directory && !vm.Left.IsLoading);

            var listingCallsBeforeForward = spy.GetDirectoryListingCalls;
            view.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.InlineSearch && !vm.Left.IsLoading);

            Assert.True(vm.Left.SearchContext.IsCachedSnapshot);
            Assert.Equal(1, spy.SearchFilesCalls);
            Assert.Equal(listingCallsBeforeForward, spy.GetDirectoryListingCalls);

            // Ctrl+R re-runs active search and never calls GetDirectoryListing.
            view.KeyPress(Key.R, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.R, null);
            WaitUntil(() => !vm.Left.SearchContext.IsSearching && !vm.Left.SearchContext.IsCachedSnapshot);

            Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);
            Assert.Equal(2, spy.SearchFilesCalls);
            Assert.Equal(listingCallsBeforeForward, spy.GetDirectoryListingCalls);

            view.Close();
            return true;
        });
    }

    [Fact]
    public void TabSessionAndSwitching_PersistOriginPath_AndPreserveInlineSearchAcrossSelectAndDuplicateTab()
    {
        var settings = CreateSettingsService();
        var inner = CreateSampleWorkspaceProvider();
        var spy = new SpyInMemoryProvider(inner);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(spy, Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var searchTab = vm.Left.ActiveTab;
            var spec = new PaneSearchSpec("/workspace", "ext:cs", IsContentMode: false);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(spec));

            // CaptureTabsSnapshot persists OriginPath ("/workspace"), not ephemeral search state.
            var savedTabs = vm.Left.CaptureTabsSnapshot();
            var savedTab = Assert.Single(savedTabs);
            Assert.Equal("/workspace", savedTab.Path);

            var sessionStore = new TabSessionStore(settings.DbContextFactory);
            sessionStore.Save(ServerScopeKey.Local, new SavedPaneTabs(savedTabs, vm.Right.CaptureTabsSnapshot(), LeftIsFocused: true));
            Assert.Equal("/workspace", sessionStore.Load(ServerScopeKey.Local)!.Left[0].Path);

            // Switch to a second tab in /other, then SelectTab back to searchTab -> restores InlineSearch state.
            vm.Left.OpenNewTab("/other");
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.Directory
                           && vm.Left.CurrentPath == "/other"
                           && !vm.Left.IsLoading);

            var searchesBeforeSwitch = spy.SearchFilesCalls;
            var listingsBeforeSwitch = spy.GetDirectoryListingCalls;
            vm.Left.SelectTab(searchTab);
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.InlineSearch && !vm.Left.IsLoading);

            Assert.Equal(spec, vm.Left.SearchContext.ActiveSpec);
            Assert.Equal(3, vm.Left.Files.Count);
            Assert.Equal(searchesBeforeSwitch, spy.SearchFilesCalls);
            Assert.Equal(listingsBeforeSwitch, spy.GetDirectoryListingCalls);

            // DuplicateTab preserves InlineSearch state on the duplicated tab.
            var duplicated = vm.Left.DuplicateTab(searchTab);
            WaitUntil(() => ReferenceEquals(vm.Left.ActiveTab, duplicated)
                           && vm.Left.ListingMode == PaneListingMode.InlineSearch
                           && !vm.Left.IsLoading);
            Assert.Equal(PaneListingMode.InlineSearch, duplicated.SavedListingMode);
            Assert.Equal(spec, duplicated.SavedSearchSpec);
            Assert.Equal(spec, vm.Left.SearchContext.ActiveSpec);
            return true;
        });
    }

    [Fact]
    public void InPlaceMutations_RenameDeleteAndMove_UpdateResultsAndCachedSnapshotWithoutGetDirectoryListing()
    {
        var inner = CreateSampleWorkspaceProvider();
        var spy = new SpyInMemoryProvider(inner);

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(spy);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            vm.Right.NavigateToPath("/other");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace"
                           && vm.Right.CurrentPath == "/other"
                           && !vm.Left.IsLoading
                           && !vm.Right.IsLoading);

            // Search all entries under /workspace (includes files and src/ folder).
            var spec = new PaneSearchSpec("/workspace", "*", IsContentMode: false);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(spec));

            var listingsBeforeMutations = spy.GetDirectoryListingCalls;
            var filesBeforeMutations = spy.GetFilesCalls;

            // 1. In-place file rename updates Name, FullPath, Location, and CachedSnapshot.
            var appRow = vm.Left.Files.OfType<SearchResultFileViewModel>().Single(f => f.FullPath == "/workspace/src/App.cs");
            Assert.True(RunTaskOnUi(vm.Left.RenameEntryAsync(appRow, "AppRenamed.cs")));
            Assert.Equal("AppRenamed.cs", appRow.Name);
            Assert.Equal("/workspace/src/AppRenamed.cs", appRow.FullPath);
            Assert.Equal(listingsBeforeMutations, spy.GetDirectoryListingCalls);
            Assert.Equal(filesBeforeMutations, spy.GetFilesCalls);

            // 2. In-place folder rename updates the folder AND its descendant search results.
            var nestedDirRow = vm.Left.Files.OfType<SearchResultFileViewModel>().Single(f => f.FullPath == "/workspace/src/nested");
            Assert.True(RunTaskOnUi(vm.Left.RenameEntryAsync(nestedDirRow, "nested2")));
            Assert.Equal("/workspace/src/nested2", nestedDirRow.FullPath);
            var deepRow = vm.Left.Files.OfType<SearchResultFileViewModel>().Single(f => f.Name == "Deep.cs");
            Assert.Equal("/workspace/src/nested2/Deep.cs", deepRow.FullPath);
            Assert.Contains("nested2", deepRow.Location, StringComparison.Ordinal);

            var snapshotAfterRename = Assert.IsType<SearchHistoryEntry>(vm.Left.ActiveTab.CurrentHistoryEntry).CachedSnapshot;
            Assert.NotNull(snapshotAfterRename);
            Assert.Contains(snapshotAfterRename!.Items, i => i.Entry.FullPath == "/workspace/src/AppRenamed.cs");
            Assert.Contains(snapshotAfterRename.Items, i => i.Entry.FullPath == "/workspace/src/nested2/Deep.cs");

            // 3. In-place DeleteItemsAsync removes deleted item from listing and CachedSnapshot without GetDirectoryListing.
            Assert.True(RunTaskOnUi(vm.Left.DeleteItemsAsync([appRow], useTrash: false)));
            Assert.DoesNotContain(vm.Left.Files, f => f.FullPath == "/workspace/src/AppRenamed.cs");
            var snapshotAfterDelete = Assert.IsType<SearchHistoryEntry>(vm.Left.ActiveTab.CurrentHistoryEntry).CachedSnapshot!;
            Assert.DoesNotContain(snapshotAfterDelete.Items, i => i.Entry.FullPath == "/workspace/src/AppRenamed.cs");
            Assert.Equal(listingsBeforeMutations, spy.GetDirectoryListingCalls);
            Assert.Equal(filesBeforeMutations, spy.GetFilesCalls);

            // 4. In-place F6 Move removes moved source item from search pane without calling GetDirectoryListing on source.
            var rootCs = vm.Left.Files.OfType<SearchResultFileViewModel>().Single(f => f.FullPath == "/workspace/Root.cs");
            var moveResult = RunTaskOnUi(vm.Left.Transfer(
                vm.Right,
                TransferKind.Move,
                "/other",
                TransferCollisionPolicy.Skip,
                [rootCs.FullPath]));
            Assert.NotNull(moveResult);
            Assert.Equal(1, moveResult!.FilesTransferred);
            Assert.DoesNotContain(vm.Left.Files, f => f.FullPath == "/workspace/Root.cs");
            var snapshotAfterMove = Assert.IsType<SearchHistoryEntry>(vm.Left.ActiveTab.CurrentHistoryEntry).CachedSnapshot!;
            Assert.DoesNotContain(snapshotAfterMove.Items, i => i.Entry.FullPath == "/workspace/Root.cs");
            Assert.Equal(PaneListingMode.InlineSearch, vm.Left.ListingMode);
            return true;
        });
    }

    [Fact]
    public void ReadOnlyTargetGuards_BlockTransfersIntoSearchPane_AndBlockCreationAndPasteInSearchPane()
    {
        var inner = CreateSampleWorkspaceProvider();
        var spy = new SpyInMemoryProvider(inner);
        var clipboard = new StubClipboardService
        {
            Payload = new FileClipboardPayload(["/other/extra.txt"], TransferKind.Copy, ServerScopeKey.Local),
        };
        var dialogs = new RecordingDialogService();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                spy,
                Disposable.Empty,
                dialogs,
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local,
                clipboardService: clipboard);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            vm.Right.NavigateToPath("/other");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace"
                           && vm.Right.CurrentPath == "/other"
                           && !vm.Left.IsLoading
                           && !vm.Right.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "*.cs", IsContentMode: false)));

            // Active pane is in InlineSearch: F7 New Folder, Shift+F4 New File, Ctrl+V Paste are blocked.
            vm.Left.HasFocus = true;
            vm.Right.HasFocus = false;
            Assert.False(vm.NewFolderCommand.CanExecute(null));
            Assert.False(vm.NewFileAndEditCommand.CanExecute(null));
            Assert.False(vm.ClipboardPasteCommand.CanExecute(null));
            Assert.False(vm.ClipboardPasteMoveCommand.CanExecute(null));

            RunTaskOnUi(vm.Left.PromptNewFolder());
            RunTaskOnUi(vm.Left.PromptNewFileAndEditAsync());
            RunTaskOnUi(vm.Left.PasteFromClipboardAsync(forceMove: false));
            Assert.Empty(spy.CreatedDirectories);
            Assert.Empty(spy.Transfers);
            Assert.Empty(dialogs.ShownDialogs);

            // Active pane is Directory (/other) and target opposite pane (Left) is InlineSearch: F5/F6 blocked!
            vm.Left.HasFocus = false;
            vm.Right.HasFocus = true;
            vm.Right.CursorItem = vm.Right.Files.First(f => !f.IsDirectory);

            Assert.False(vm.CopyFilesCommand.CanExecute(null));
            Assert.False(vm.MoveFilesCommand.CanExecute(null));
            vm.CopyFiles();
            vm.MoveFiles();
            RunTaskOnUi(vm.Right.PromptTransfer(vm.Left, TransferKind.Copy));
            Assert.Empty(spy.Transfers);
            Assert.Empty(dialogs.ShownDialogs);
            Assert.False(string.IsNullOrWhiteSpace(vm.Right.TransferStatus));
            return true;
        });
    }

    [Fact]
    public async Task DuplicateBasenamesAndPreserveRelativeStructure_WorkAcrossViewModelPlanAndProviders()
    {
        // 1. TransferConfirmViewModel properties & guards
        var vmWithDup = new TransferConfirmViewModel(new TransferOptions
        {
            SourcePaths = ["/root/a/dup.txt", "/root/b/dup.txt"],
            DestinationDirectory = "/target",
            Kind = TransferKind.Copy,
            HasDuplicateBasenames = true,
            DuplicateBasenameExample = "dup.txt",
            RelativeRootDirectory = "/root",
        });
        Assert.True(vmWithDup.HasDuplicateBasenames);
        Assert.Contains("dup.txt", vmWithDup.DuplicateBasenameWarning, StringComparison.Ordinal);
        Assert.True(vmWithDup.CanPreserveRelativeStructure);
        Assert.Null(vmWithDup.EffectiveRelativeRootDirectory);
        vmWithDup.PreserveRelativeStructure = true;
        Assert.Equal("/root", vmWithDup.EffectiveRelativeRootDirectory);

        var vmComputerRoot = new TransferConfirmViewModel(new TransferOptions
        {
            SourcePaths = [@"C:\a\dup.txt"],
            DestinationDirectory = @"D:\target",
            RelativeRootDirectory = FileSystemPath.ComputerRootPath,
        });
        Assert.False(vmComputerRoot.CanPreserveRelativeStructure);
        vmComputerRoot.PreserveRelativeStructure = true;
        Assert.Null(vmComputerRoot.EffectiveRelativeRootDirectory);

        // 2. TransferPlan.Create relative path resolution and unsafe-root fallback (.. traversal, computer://, outside root)
        var plan = TransferPlan.Create(
            new TransferRequest
            {
                SourcePaths = ["/root/a/dup.txt", "/root/b/sub/dup.txt", "/outside/other.txt"],
                TargetDirectory = "/target",
                RelativeRootDirectory = "/root",
            },
            exists: p => p is "/root/a/dup.txt" or "/root/b/sub/dup.txt" or "/outside/other.txt",
            isDirectory: _ => false,
            normalize: TransferPaths.Normalize);

        Assert.Equal(
            ["/target/a/dup.txt", "/target/b/sub/dup.txt", "/target/other.txt"],
            plan.Items.Select(i => i.Destination).ToArray());

        foreach (var badRoot in new[] { "/root/../etc", FileSystemPath.ComputerRootPath, "/unrelated" })
        {
            var fallbackPlan = TransferPlan.Create(
                new TransferRequest
                {
                    SourcePaths = ["/root/a/dup.txt"],
                    TargetDirectory = "/target",
                    RelativeRootDirectory = badRoot,
                },
                exists: p => p == "/root/a/dup.txt",
                isDirectory: _ => false,
                normalize: TransferPaths.Normalize);
            Assert.Equal("/target/dup.txt", Assert.Single(fallbackPlan.Items).Destination);
        }

        // 3. LocalFileProvider.TransferFiles creates nested destination dirs when RelativeRootDirectory is set
        var localSrc = Path.Combine(_tempDir, "local-src");
        var localDst = Path.Combine(_tempDir, "local-dst");
        System.IO.Directory.CreateDirectory(Path.Combine(localSrc, "teamA"));
        System.IO.Directory.CreateDirectory(Path.Combine(localSrc, "teamB", "nested"));
        System.IO.Directory.CreateDirectory(localDst);
        var fA = Path.Combine(localSrc, "teamA", "report.txt");
        var fB = Path.Combine(localSrc, "teamB", "nested", "report.txt");
        await File.WriteAllTextAsync(fA, "from A");
        await File.WriteAllTextAsync(fB, "from B");

        var localResult = await new LocalFileProvider().TransferFiles(new TransferRequest
        {
            SourcePaths = [fA, fB],
            TargetDirectory = localDst,
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Skip,
            RelativeRootDirectory = localSrc,
        });
        Assert.Equal(2, localResult.FilesTransferred);
        Assert.Equal("from A", await File.ReadAllTextAsync(Path.Combine(localDst, "teamA", "report.txt")));
        Assert.Equal("from B", await File.ReadAllTextAsync(Path.Combine(localDst, "teamB", "nested", "report.txt")));

        // 4. InMemoryFileProvider.TransferFiles resolves per-item nested parent directories
        var mem = CreateDuplicateBasenameWorkspaceProvider();
        var memResult = await mem.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/workspace/a/dup.txt", "/workspace/b/sub/dup.txt"],
            TargetDirectory = "/other",
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Skip,
            RelativeRootDirectory = "/workspace",
        });
        Assert.Equal(2, memResult.FilesTransferred);
        Assert.True(mem.TryGetNode("/other/a/dup.txt", out var memA));
        Assert.True(mem.TryGetNode("/other/b/sub/dup.txt", out var memB));
        Assert.Equal("alpha-dup", Encoding.UTF8.GetString(memA!.BackingBytes!));
        Assert.Equal("beta-dup", Encoding.UTF8.GetString(memB!.BackingBytes!));

        // 5. PromptTransfer from InlineSearch surfaces duplicate-basename warning + RelativeRootDirectory
        var dialogs = new RecordingDialogService();
        _avalonia.OnUiThread(() =>
        {
            using var mainVm = new MainViewModel(mem, Disposable.Empty, dialogs, null, null);
            WaitUntil(() => !mainVm.IsLoading && !mainVm.Left.IsLoading && !mainVm.Right.IsLoading);

            mainVm.Left.NavigateToPath("/workspace");
            mainVm.Right.NavigateToPath("/other");
            WaitUntil(() => mainVm.Left.CurrentPath == "/workspace" && mainVm.Right.CurrentPath == "/other");

            RunTaskOnUi(mainVm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "dup.txt", IsContentMode: false)));
            var view = new MainView { DataContext = mainVm, Width = 960, Height = 540 };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            mainVm.Left.SelectAll();
            Dispatcher.UIThread.RunJobs();
            RunTaskOnUi(mainVm.Left.PromptTransfer(mainVm.Right, TransferKind.Copy));

            var confirmVm = Assert.IsType<TransferConfirmViewModel>(Assert.Single(dialogs.ShownDialogs));
            Assert.True(confirmVm.HasDuplicateBasenames);
            Assert.Contains("dup.txt", confirmVm.DuplicateBasenameWarning, StringComparison.Ordinal);
            Assert.Equal("/workspace", confirmVm.RelativeRootDirectory);
            Assert.True(confirmVm.CanPreserveRelativeStructure);
            view.Close();
            return true;
        });
    }

    [Fact]
    public void CustomFilesView_SelectItemByPath_ChevronClick_PickedDeduplication_AndHeadlessRendering()
    {
        var inner = CreateSampleWorkspaceProvider();
        var opener = new RecordingShellFileOpener();

        var result = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                inner,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local,
                shellFileOpener: opener);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var leftList = FindFilesView(view, "LeftPane");
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true)));
            DrainUi();

            // SelectItemByPath selects SearchResultFileViewModel (not match line) and returns false on miss.
            Assert.True(leftList.SelectItemByPath("/workspace/src/App.cs"));
            Dispatcher.UIThread.RunJobs();
            var selectedParent = Assert.IsType<SearchResultFileViewModel>(leftList.CursorItem);
            Assert.Equal("/workspace/src/App.cs", selectedParent.FullPath);
            Assert.False(leftList.SelectItemByPath("/workspace/does-not-exist.cs"));

            // Capture screenshot of grouped content search in DetailsListLayout (chevron + indented match lines).
            var searchShot = MainUiScreenshotTests.CaptureWindow(view, "inline-search-content-grouped");
            var listBounds = BoundsInWindow(leftList, view);

            // Multi-select a parent row and two of its SearchMatchLineFileViewModel child rows -> GetPickedItems deduplicates to 1 ParentResult!
            var parentIdx = vm.Left.Files.ToList().FindIndex(f => ReferenceEquals(f, selectedParent));
            Assert.True(parentIdx >= 0);
            var firstLineIdx = parentIdx + 1;
            var secondLineIdx = parentIdx + 2;
            Assert.IsType<SearchMatchLineFileViewModel>(vm.Left.Files[firstLineIdx]);
            Assert.IsType<SearchMatchLineFileViewModel>(vm.Left.Files[secondLineIdx]);

            var mod = HeadlessAvaloniaFixture.CommandRawModifier;
            foreach (var idx in new[] { parentIdx, firstLineIdx, secondLineIdx })
            {
                var pt = RowPointInWindow(leftList, idx, 180, view);
                view.MouseDown(pt, MouseButton.Left, mod);
                view.MouseUp(pt, MouseButton.Left, mod);
            }
            Dispatcher.UIThread.RunJobs();
            var pickedParents = leftList.PickedItems.GetItems().ToList();
            Assert.Single(pickedParents);
            Assert.Same(selectedParent, pickedParents[0]);

            // Clicking a match line alone preserves LineNumber/AbsoluteByteOffset on CursorItem while PickedItems maps to ParentResult.
            var linePt = RowPointInWindow(leftList, firstLineIdx, 180, view);
            view.MouseDown(linePt, MouseButton.Left);
            view.MouseUp(linePt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var cursorLine = Assert.IsType<SearchMatchLineFileViewModel>(leftList.CursorItem);
            Assert.True(cursorLine.LineNumber > 0);
            Assert.Same(selectedParent, Assert.Single(leftList.PickedItems.GetItems()));

            // Clicking the chevron hit-test zone on the grouped parent toggles expand/collapse without opening the file.
            Assert.True(selectedParent.IsExpanded);
            var chevronPt = RowPointInWindow(leftList, parentIdx, 10, view);
            view.MouseDown(chevronPt, MouseButton.Left);
            view.MouseUp(chevronPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var expandedAfterFirstClick = selectedParent.IsExpanded;
            var linesWhileCollapsed = vm.Left.Files.OfType<SearchMatchLineFileViewModel>()
                .Count(m => ReferenceEquals(m.ParentResult, selectedParent));

            view.MouseDown(chevronPt, MouseButton.Left);
            view.MouseUp(chevronPt, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var expandedAfterSecondClick = selectedParent.IsExpanded;

            view.Close();

            // Render TransferConfirmView with duplicate-basename banner + PreserveRelativeStructure checkbox -> OK/Cancel unclipped.
            var confirmVm = new TransferConfirmViewModel(new TransferOptions
            {
                SourcePaths = ["/workspace/a/dup.txt", "/workspace/b/dup.txt"],
                DestinationDirectory = "/other",
                Kind = TransferKind.Copy,
                HasDuplicateBasenames = true,
                DuplicateBasenameExample = "dup.txt",
                RelativeRootDirectory = "/workspace",
            });
            var confirmView = new TransferConfirmView { DataContext = confirmVm };
            confirmView.Show();
            DrainUi();

            var warningBanner = confirmView.FindControl<Border>("DuplicateBasenameWarningBanner")!;
            var preserveBox = confirmView.FindControl<CheckBox>("PreserveRelativeStructureCheckBox")!;
            var okButton = confirmView.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == "OK");
            var cancelButton = confirmView.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == "Cancel");
            var confirmShot = MainUiScreenshotTests.CaptureWindow(confirmView, "transfer-confirm-duplicate-warning");

            var bannerVisible = warningBanner.IsVisible;
            var preserveVisible = preserveBox.IsVisible;
            var okBottom = okButton.TranslatePoint(new Point(0, okButton.Bounds.Height), confirmView)?.Y ?? double.MaxValue;
            var cancelBottom = cancelButton.TranslatePoint(new Point(0, cancelButton.Bounds.Height), confirmView)?.Y ?? double.MaxValue;
            var confirmHeight = confirmView.Bounds.Height;
            confirmView.Close();

            return (
                searchShot,
                listBounds,
                expandedAfterFirstClick,
                linesWhileCollapsed,
                expandedAfterSecondClick,
                confirmShot,
                bannerVisible,
                preserveVisible,
                okBottom,
                cancelBottom,
                confirmHeight);
        });

        Assert.Empty(opener.OpenedPaths);
        Assert.False(result.expandedAfterFirstClick);
        Assert.Equal(0, result.linesWhileCollapsed);
        Assert.True(result.expandedAfterSecondClick);

        Assert.True(File.Exists(result.searchShot.SavedPath));
        Assert.True(result.searchShot.CountDistinctColors(result.listBounds) > 15,
            "Grouped inline search DetailsListLayout should render icons, chevrons, text, and match highlights.");

        Assert.True(File.Exists(result.confirmShot.SavedPath));
        Assert.True(result.bannerVisible);
        Assert.True(result.preserveVisible);
        Assert.True(result.okBottom <= result.confirmHeight + 1, "OK button must not be clipped below TransferConfirmView.");
        Assert.True(result.cancelBottom <= result.confirmHeight + 1, "Cancel button must not be clipped below TransferConfirmView.");
    }

    [Fact]
    public void SelectTab_AndDuplicateTab_PreserveLocationAndHitsSortOnInlineSearchTabs()
    {
        var inner = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(inner);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var nameAsc = new TabSortSpec(FileColumnIds.Name, SortDirection.Ascending);
            vm.Left.SetSort(nameAsc);

            var searchTab = vm.Left.ActiveTab;
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true)));
            Assert.Equal(TabSortSpec.None, vm.Left.ActiveSort);

            var hitsDesc = new TabSortSpec(FileColumnIds.Hits, SortDirection.Descending);
            vm.Left.SetSort(hitsDesc);
            Assert.Equal(hitsDesc, vm.Left.ActiveSort);
            Assert.Equal(hitsDesc, searchTab.Sort);

            // Switch away to a directory tab and back -> Hits sort survives on the search tab,
            // while OpenNewTab inherits the pre-search directory sort.
            vm.Left.OpenNewTab("/other");
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.Directory
                           && vm.Left.CurrentPath == "/other"
                           && !vm.Left.IsLoading);
            Assert.Equal(nameAsc, vm.Left.ActiveSort);

            vm.Left.SelectTab(searchTab);
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.InlineSearch && !vm.Left.IsLoading);
            Assert.Equal(hitsDesc, vm.Left.ActiveSort);
            Assert.Equal(hitsDesc, searchTab.Sort);
            var parentsAfterSelect = vm.Left.Files.OfType<SearchResultFileViewModel>().ToList();
            Assert.True(parentsAfterSelect[0].HitCount >= parentsAfterSelect[1].HitCount);

            // Switch to Location sort and DuplicateTab -> duplicated search tab preserves Location sort.
            var locationAsc = new TabSortSpec(FileColumnIds.Location, SortDirection.Ascending);
            vm.Left.SetSort(locationAsc);
            var dupTab = vm.Left.DuplicateTab(searchTab);
            WaitUntil(() => ReferenceEquals(vm.Left.ActiveTab, dupTab)
                           && vm.Left.ListingMode == PaneListingMode.InlineSearch
                           && !vm.Left.IsLoading);
            Assert.Equal(locationAsc, dupTab.Sort);
            Assert.Equal(locationAsc, vm.Left.ActiveSort);
            return true;
        });
    }

    [Fact]
    public void ContentSearch_WithQuotedFacetValues_DoesNotMisclassifyFacetsAsContentTerms()
    {
        var pathSpec = new PaneSearchSpec("/workspace", "path:\"sub dir\" needle", IsContentMode: true);
        var pathAnalyzed = PaneSearchViewModel.AnalyzeSpec(pathSpec);
        Assert.True(pathAnalyzed.UseContentSearch);
        Assert.Equal("needle", pathAnalyzed.EffectiveContentPattern);
        Assert.Equal(["sub dir"], pathAnalyzed.Parsed.IncludePathPrefixes);
        Assert.Empty(pathAnalyzed.Parsed.NameTermGroups);

        var nameOrSpec = new PaneSearchSpec("/workspace", "name:\"a.cs\" OR \"b.cs\" needle", IsContentMode: true);
        var nameOrAnalyzed = PaneSearchViewModel.AnalyzeSpec(nameOrSpec);
        Assert.True(nameOrAnalyzed.UseContentSearch);
        Assert.Equal("needle", nameOrAnalyzed.EffectiveContentPattern);
        Assert.Equal([["a.cs", "b.cs"]], nameOrAnalyzed.Parsed.NameTermGroups);

        var yamlPath = Path.Combine(_tempDir, $"quoted-facets-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(yamlPath, """
            - Name: workspace
              IsDirectory: true
              Children:
                - Name: sub dir
                  IsDirectory: true
                  Children:
                    - Name: a.cs
                      IsDirectory: false
                      Size: 20
                    - Name: c.cs
                      IsDirectory: false
                      Size: 20
                - Name: other dir
                  IsDirectory: true
                  Children:
                    - Name: b.cs
                      IsDirectory: false
                      Size: 20
            """);
        var provider = new InMemoryFileProvider(yamlPath);
        SetNodeContent(provider, "/workspace/sub dir/a.cs", "var x = \"needle\";\n");
        SetNodeContent(provider, "/workspace/sub dir/c.cs", "var x = \"needle\";\n");
        SetNodeContent(provider, "/workspace/other dir/b.cs", "var x = \"needle\";\n");

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(pathSpec));
            var pathHits = vm.Left.Files.OfType<SearchResultFileViewModel>().Select(f => f.FullPath).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            Assert.Equal(["/workspace/sub dir/a.cs", "/workspace/sub dir/c.cs"], pathHits);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(nameOrSpec));
            var nameOrHits = vm.Left.Files.OfType<SearchResultFileViewModel>().Select(f => f.FullPath).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            Assert.Equal(["/workspace/other dir/b.cs", "/workspace/sub dir/a.cs"], nameOrHits);
            return true;
        });
    }

    [Fact]
    public void GetPreviewCandidate_OnSearchMatchLine_UnwrapsParentResultMetadata()
    {
        var inner = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(inner);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true)));

            var matchLine = vm.Left.Files.OfType<SearchMatchLineFileViewModel>()
                .First(m => m.ParentResult.FullPath == "/workspace/src/App.cs");
            Assert.Equal(-1L, matchLine.SizeBytes);
            Assert.Equal(matchLine.LineText, matchLine.Name);

            vm.Left.CursorItem = matchLine;
            var candidate = vm.Left.GetPreviewCandidate();
            Assert.Same(matchLine.ParentResult, candidate);
            Assert.Equal("App.cs", candidate!.Name);
            Assert.Equal("/workspace/src/App.cs", candidate.FullPath);
            Assert.True(candidate.SizeBytes > 0);

            // Also works via PickedItems fallback when CursorItem is null.
            vm.Left.CursorItem = null;
            vm.Left.PickedItems = new StaticQueryAdaptor([matchLine]);
            var pickedCandidate = vm.Left.GetPreviewCandidate();
            Assert.Same(matchLine.ParentResult, pickedCandidate);
            return true;
        });
    }

    [Fact]
    public void NonCurrentSearchHistorySnapshots_UpdateOnRenameDeleteAndMove_AndRestoreOnAltLeft()
    {
        var inner = CreateSampleWorkspaceProvider();
        var spy = new SpyInMemoryProvider(inner);

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(spy);
            var view = new MainView { DataContext = vm, Width = 960, Height = 540 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftList = FindFilesView(view, "LeftPane");
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            // Build history on Left: [0] / -> [1] /workspace -> [2] Search1 ("*") -> [3] /other -> [4] Search2 ("ext:cs") -> step back to [3] /other.
            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "*", IsContentMode: false)));

            vm.Left.NavigateToPath("/other");
            WaitUntil(() => vm.Left.CurrentPath == "/other" && !vm.Left.IsLoading);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "ext:cs", IsContentMode: false)));
            var forwardSearchIndex = vm.Left.ActiveTab.HistoryIndex;

            // Step back to /other so [2] is a non-current BACK SearchHistoryEntry and forwardSearchIndex is a non-current FORWARD SearchHistoryEntry.
            view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.Directory
                           && vm.Left.CurrentPath == "/other"
                           && !vm.Left.IsLoading);

            // Navigate Right to /workspace/src and mutate: Rename App.cs -> AppV2.cs, Delete Deep.cs, Move Root.cs -> /other.
            vm.Right.NavigateToPath("/workspace/src");
            WaitUntil(() => vm.Right.CurrentPath == "/workspace/src" && !vm.Right.IsLoading);

            var appFile = vm.Right.Files.Single(f => f.FullPath == "/workspace/src/App.cs");
            Assert.True(RunTaskOnUi(vm.Right.RenameEntryAsync(appFile, "AppV2.cs")));

            vm.Right.NavigateToPath("/workspace/src/nested");
            WaitUntil(() => vm.Right.CurrentPath == "/workspace/src/nested" && !vm.Right.IsLoading);
            var deepFile = vm.Right.Files.Single(f => f.FullPath == "/workspace/src/nested/Deep.cs");
            Assert.True(RunTaskOnUi(vm.Right.DeleteItemsAsync([deepFile], useTrash: false)));

            vm.Right.NavigateToPath("/workspace");
            WaitUntil(() => vm.Right.CurrentPath == "/workspace" && !vm.Right.IsLoading);
            var rootFile = vm.Right.Files.Single(f => f.FullPath == "/workspace/Root.cs");
            var moveResult = RunTaskOnUi(vm.Right.Transfer(vm.Left, TransferKind.Move, "/other", TransferCollisionPolicy.Skip, [rootFile.FullPath]));
            Assert.NotNull(moveResult);
            Assert.Equal(1, moveResult!.FilesTransferred);

            // Verify forward SearchHistoryEntry was updated in-place while non-current.
            Assert.True(vm.Left.ActiveTab.TryGetHistoryEntryAt(forwardSearchIndex, out var fwdRaw));
            var fwdEntry = Assert.IsType<SearchHistoryEntry>(fwdRaw);
            var fwdPaths = fwdEntry.CachedSnapshot!.Items.Select(i => i.Entry.FullPath).ToArray();
            Assert.Contains("/workspace/src/AppV2.cs", fwdPaths);
            Assert.DoesNotContain("/workspace/src/App.cs", fwdPaths);
            Assert.DoesNotContain("/workspace/src/nested/Deep.cs", fwdPaths);
            Assert.DoesNotContain("/workspace/Root.cs", fwdPaths);

            // Alt+Left restores back SearchHistoryEntry [2] on Left with updated snapshot (zero extra SearchFiles calls).
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();
            var searchCallsBeforeAltLeft = spy.SearchFilesCalls;
            view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.InlineSearch && !vm.Left.IsLoading);

            Assert.True(vm.Left.SearchContext.IsCachedSnapshot);
            Assert.Equal(searchCallsBeforeAltLeft, spy.SearchFilesCalls);
            var restoredPaths = vm.Left.Files.Select(f => f.FullPath).ToArray();
            Assert.Contains("/workspace/src/AppV2.cs", restoredPaths);
            Assert.DoesNotContain("/workspace/src/App.cs", restoredPaths);
            Assert.DoesNotContain("/workspace/src/nested/Deep.cs", restoredPaths);
            Assert.DoesNotContain("/workspace/Root.cs", restoredPaths);

            view.Close();
            return true;
        });
    }

    [Fact]
    public async Task PartialMoveFailure_InMemoryRelativeCollision_AndWindowsCaseCollisionPlan_BehaveSafely()
    {
        // 1. Partial directory F6 move failure must NOT prune the directory or failed descendant from InlineSearch.
        var inner = CreateSampleWorkspaceProvider();
        var partialProvider = new PartialMoveFailProvider(inner, failingDescendantPath: "/workspace/src/App.cs");

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(partialProvider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            vm.Right.NavigateToPath("/other");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && vm.Right.CurrentPath == "/other");

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "*", IsContentMode: false)));

            var result = RunTaskOnUi(vm.Left.Transfer(
                vm.Right,
                TransferKind.Move,
                "/other",
                TransferCollisionPolicy.Skip,
                ["/workspace/Root.cs", "/workspace/src"]));

            Assert.NotNull(result);
            Assert.True(result!.Failed);
            Assert.Equal(1, result.FilesTransferred);
            // Succeeded sibling Root.cs is pruned, while /workspace/src and failing /workspace/src/App.cs remain!
            Assert.DoesNotContain(vm.Left.Files, f => f.FullPath == "/workspace/Root.cs");
            Assert.Contains(vm.Left.Files, f => f.FullPath == "/workspace/src");
            Assert.Contains(vm.Left.Files, f => f.FullPath == "/workspace/src/App.cs");
            return true;
        });

        // 2. InMemoryFileProvider.TransferFiles returns a clean TransferFailure when RelativeRootDirectory
        //    tries to create a subfolder under an existing regular file at the destination.
        var mem = CreateDuplicateBasenameWorkspaceProvider();
        var blockingYaml = Path.Combine(_tempDir, $"blocking-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(blockingYaml, """
            - Name: workspace
              IsDirectory: true
              Children:
                - Name: a
                  IsDirectory: true
                  Children:
                    - Name: dup.txt
                      IsDirectory: false
                      Size: 5
            - Name: other
              IsDirectory: true
              Children:
                - Name: a
                  IsDirectory: false
                  Size: 4
            """);
        var blockedMem = new InMemoryFileProvider(blockingYaml);
        var blockedResult = await blockedMem.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/workspace/a/dup.txt"],
            TargetDirectory = "/other",
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Skip,
            RelativeRootDirectory = "/workspace",
        });
        Assert.True(blockedResult.Failed);
        var failure = Assert.Single(blockedResult.Failures);
        Assert.Equal("/workspace/a/dup.txt", failure.Source);
        Assert.Contains("already exists", failure.Message, StringComparison.OrdinalIgnoreCase);

        // 3. TransferPlan.Create enforces Windows case-insensitive basename collision on any host OS.
        var winRenamePlan = TransferPlan.Create(
            new TransferRequest
            {
                SourcePaths = [@"C:\a\Readme.txt", @"C:\b\readme.txt"],
                TargetDirectory = @"D:\target",
                Kind = TransferKind.Copy,
                Collision = TransferCollisionPolicy.Rename,
            },
            exists: p => p is "C:/a/Readme.txt" or "C:/b/readme.txt",
            isDirectory: _ => false,
            normalize: TransferPaths.Normalize);
        Assert.Equal(["D:/target/Readme.txt", "D:/target/readme (1).txt"],
            winRenamePlan.Items.Select(i => i.Destination).ToArray());

        var winSkipPlan = TransferPlan.Create(
            new TransferRequest
            {
                SourcePaths = [@"C:\a\Readme.txt", @"C:\b\readme.txt"],
                TargetDirectory = @"D:\target",
                Kind = TransferKind.Copy,
                Collision = TransferCollisionPolicy.Skip,
            },
            exists: p => p is "C:/a/Readme.txt" or "C:/b/readme.txt",
            isDirectory: _ => false,
            normalize: TransferPaths.Normalize);
        Assert.Single(winSkipPlan.Items);
        Assert.Single(winSkipPlan.SkippedPaths);
    }

    [Fact]
    public void ComputerRootDuplicateBasenames_AndCountPatternMatches_HandleCaseAndSkipMatchLines()
    {
        // 1. PromptTransfer from a computer:// InlineSearch detects Windows case-insensitive duplicate basenames
        //    and keeps RelativeRootDirectory disabled (CanPreserveRelativeStructure == false).
        var dialogs = new RecordingDialogService();
        var winSearchProvider = new FakeWindowsSearchProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(winSearchProvider, Disposable.Empty, dialogs, null, null, ServerScopeKey.Local);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Right.NavigateToPath(@"D:\target");
            WaitUntil(() => vm.Right.CurrentPath == @"D:\target" && !vm.Right.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec(FileSystemPath.ComputerRootPath, "*.txt", IsContentMode: false)));
            var resultItems = vm.Left.Files.OfType<SearchResultFileViewModel>().ToList();
            Assert.Equal(2, resultItems.Count);
            vm.Left.PickedItems = new StaticQueryAdaptor(resultItems);

            RunTaskOnUi(vm.Left.PromptTransfer(vm.Right, TransferKind.Copy));
            var confirmVm = Assert.IsType<TransferConfirmViewModel>(Assert.Single(dialogs.ShownDialogs));
            Assert.True(confirmVm.HasDuplicateBasenames);
            Assert.Contains("readme.txt", confirmVm.DuplicateBasenameWarning, StringComparison.OrdinalIgnoreCase);
            Assert.False(confirmVm.CanPreserveRelativeStructure);
            return true;
        });

        // 2. CountPatternMatches and CountMarkedPatternMatches skip SearchMatchLineFileViewModel rows.
        var sample = CreateSampleWorkspaceProvider();
        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(sample);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true)));
            var parentCount = vm.Left.Files.Count(f => f is SearchResultFileViewModel);
            var matchLineCount = vm.Left.Files.Count(f => f is SearchMatchLineFileViewModel);
            Assert.Equal(2, parentCount);
            Assert.True(matchLineCount >= 3);

            Assert.Equal(2, vm.Left.CountPatternMatches("*", includeFolders: true, caseSensitive: false));
            vm.Left.PickedItems = new StaticQueryAdaptor(vm.Left.Files.ToList());
            vm.Left.MarkedItems = new StaticQueryAdaptor(vm.Left.Files.ToList());
            Assert.Equal(2, vm.Left.CountMarkedPatternMatches("*", includeFolders: true, caseSensitive: false));
            return true;
        });
    }

    [Fact]
    public void InlineSearch_PreservesRankScoreStreamOrderByDefault_AndRestoresDirectorySortOnExit()
    {
        var rankedProvider = new FakeRankedSearchProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(rankedProvider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var dirSort = new TabSortSpec(FileColumnIds.Size, SortDirection.Descending);
            vm.Left.SetSort(dirSort);
            Assert.Equal(dirSort, vm.Left.ActiveSort);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "z", IsContentMode: false)));
            Assert.Equal(TabSortSpec.None, vm.Left.ActiveSort);

            // Stream order (RankScore 100 -> 50 -> 10) must NOT be overridden by alphabetical Name sort.
            Assert.Equal(
                ["/workspace/z_top.txt", "/workspace/m_mid.txt", "/workspace/a_low.txt"],
                vm.Left.Files.Select(f => f.FullPath).ToArray());

            // Exiting inline search restores the saved pre-search directory sort.
            vm.Left.ExitInlineSearch();
            WaitUntil(() => !vm.Left.IsInlineSearchMode && !vm.Left.IsLoading);
            Assert.Equal(dirSort, vm.Left.ActiveSort);
            return true;
        });
    }

    [Fact]
    public void CancelSearchMidFlight_FinalizesSearchingStatusAndCachesPartialSnapshot()
    {
        var streamingProvider = new GatedStreamingSearchProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(streamingProvider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var spec = new PaneSearchSpec("/workspace", "*.cs", IsContentMode: false);
            var searchTask = vm.Left.StartInlineSearchAsync(spec);
            WaitUntil(() => streamingProvider.FirstBatchDelivered && vm.Left.Files.Count == 1);
            Assert.True(vm.Left.SearchContext.IsSearching);

            vm.Left.Search.CancelSearch();
            RunTaskOnUi(searchTask);

            Assert.False(vm.Left.SearchContext.IsSearching);
            Assert.Equal("Cancelled · 1 result", vm.Left.SearchContext.StatusSummaryText);
            Assert.Equal(string.Empty, vm.Left.EmptyMessage);
            Assert.NotNull(vm.Left.ActiveTab.SavedSearchSnapshot);
            Assert.Single(vm.Left.ActiveTab.SavedSearchSnapshot!.Items);
            return true;
        });
    }

    [Fact]
    public async Task TransferPlanAndProviders_AncestorDirectoryWithDescendantFile_UnderRelativeRoot_Succeeds()
    {
        // 1. TransferPlan.Create skips descendant covered by a selected ancestor directory inside RelativeRootDirectory.
        var plan = TransferPlan.Create(
            new TransferRequest
            {
                SourcePaths = ["/workspace/src", "/workspace/src/App.cs", "/workspace/src/nested/Deep.cs"],
                TargetDirectory = "/target",
                Kind = TransferKind.Copy,
                Collision = TransferCollisionPolicy.Skip,
                RelativeRootDirectory = "/workspace",
            },
            exists: p => p.StartsWith("/workspace", StringComparison.Ordinal),
            isDirectory: p => p is "/workspace/src" or "/workspace/src/nested" or "/target",
            normalize: TransferPaths.Normalize);

        var plannedItem = Assert.Single(plan.Items);
        Assert.Equal("/workspace/src", plannedItem.Source);
        Assert.Equal("/target/src", plannedItem.Destination);

        // 2. LocalFileProvider Copy & Move with both ancestor directory and descendant file succeed without collision failure.
        var local = new LocalFileProvider();
        var srcRoot = Path.Combine(_tempDir, "rel-src");
        var sub = Path.Combine(srcRoot, "src");
        var nested = Path.Combine(sub, "nested");
        System.IO.Directory.CreateDirectory(nested);
        var appFile = Path.Combine(sub, "App.cs");
        var deepFile = Path.Combine(nested, "Deep.cs");
        await File.WriteAllTextAsync(appFile, "app");
        await File.WriteAllTextAsync(deepFile, "deep");

        var copyTarget = Path.Combine(_tempDir, "rel-copy-dst");
        System.IO.Directory.CreateDirectory(copyTarget);
        var copyRes = await local.TransferFiles(new TransferRequest
        {
            SourcePaths = [sub, appFile, deepFile],
            TargetDirectory = copyTarget,
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Skip,
            RelativeRootDirectory = srcRoot,
        });
        Assert.False(copyRes.Failed);
        Assert.Equal("app", await File.ReadAllTextAsync(Path.Combine(copyTarget, "src", "App.cs")));
        Assert.Equal("deep", await File.ReadAllTextAsync(Path.Combine(copyTarget, "src", "nested", "Deep.cs")));

        var moveTarget = Path.Combine(_tempDir, "rel-move-dst");
        System.IO.Directory.CreateDirectory(moveTarget);
        var moveRes = await local.TransferFiles(new TransferRequest
        {
            SourcePaths = [sub, appFile, deepFile],
            TargetDirectory = moveTarget,
            Kind = TransferKind.Move,
            Collision = TransferCollisionPolicy.Skip,
            RelativeRootDirectory = srcRoot,
        });
        Assert.False(moveRes.Failed);
        Assert.False(System.IO.Directory.Exists(sub));
        Assert.Equal("app", await File.ReadAllTextAsync(Path.Combine(moveTarget, "src", "App.cs")));
        Assert.Equal("deep", await File.ReadAllTextAsync(Path.Combine(moveTarget, "src", "nested", "Deep.cs")));

        // 3. InMemoryFileProvider Copy & Move with both ancestor directory and descendant file succeed cleanly.
        var memCopy = CreateSampleWorkspaceProvider();
        var memCopyRes = await memCopy.TransferFiles(new TransferRequest
        {
            SourcePaths = ["/workspace/src", "/workspace/src/App.cs", "/workspace/src/nested/Deep.cs"],
            TargetDirectory = "/other",
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Skip,
            RelativeRootDirectory = "/workspace",
        });
        Assert.False(memCopyRes.Failed);
        Assert.True(memCopy.TryGetNode("/other/src/App.cs", out _));
        Assert.True(memCopy.TryGetNode("/other/src/nested/Deep.cs", out _));
    }

    [Fact]
    public void NotifyPathsDeletedAsync_ReconcilesActiveAndInactiveInlineSearchTabs()
    {
        var provider = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            // Tab 0 (will become inactive): inline search rooted in /workspace/src
            vm.Left.NavigateToPath("/workspace/src");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace/src" && !vm.Left.IsLoading);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace/src", "*.cs", IsContentMode: false)));
            var inactiveSearchTab = vm.Left.ActiveTab;

            // Tab 1 (active): inline search rooted in /workspace/src/nested
            var activeSearchTab = vm.Left.OpenNewTab("/workspace/src/nested");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace/src/nested" && !vm.Left.IsLoading);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace/src/nested", "*.cs", IsContentMode: false)));

            // Delete /workspace/src -> both tabs' search roots are under the deleted subtree.
            RunTaskOnUi(provider.DeleteFiles(new DeleteRequest { FullPaths = ["/workspace/src"], UseTrash = false }));
            RunTaskOnUi(vm.NotifyPathsDeletedAsync(vm.Right, "/workspace", ["/workspace/src"]));

            // Inactive InlineSearch tab resets cleanly to Directory mode at surviving ancestor /workspace.
            Assert.Equal("/workspace", inactiveSearchTab.Path);
            Assert.Equal(PaneListingMode.Directory, inactiveSearchTab.SavedListingMode);
            Assert.Null(inactiveSearchTab.SavedSearchSpec);
            Assert.Null(inactiveSearchTab.SavedSearchSnapshot);

            // Active InlineSearch tab updates its OriginPath to /workspace so ExitInlineSearch returns to /workspace.
            Assert.True(vm.Left.IsInlineSearchMode);
            Assert.Equal("/workspace", activeSearchTab.Path);
            vm.Left.ExitInlineSearch();
            WaitUntil(() => !vm.Left.IsInlineSearchMode && !vm.Left.IsLoading);
            Assert.Equal("/workspace", vm.Left.CurrentPath);
            return true;
        });
    }

    [Fact]
    public void CustomFilesView_SelectAllAndInvertSelection_SkipSearchMatchLineRows()
    {
        var provider = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            var view = new MainView { DataContext = vm, Width = 1024, Height = 640 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true)));
            DrainUi();

            var filesView = FindFilesView(view, "LeftPane");
            filesView.SelectAll();
            DrainUi();

            var markedAfterSelectAll = filesView.MarkedItems.GetItems().ToList();
            Assert.Equal(2, markedAfterSelectAll.Count);
            Assert.DoesNotContain(markedAfterSelectAll, f => f is SearchMatchLineFileViewModel);

            // InvertSelection with all parents marked must clear selection cleanly without leaving child match lines marked.
            filesView.InvertSelection();
            DrainUi();
            Assert.Empty(filesView.MarkedItems.GetItems());

            // Mark one parent and invert -> marks only the other parent.
            var firstParentIdx = vm.Left.Files.ToList().FindIndex(f => f is SearchResultFileViewModel);
            var firstParent = vm.Left.Files[firstParentIdx];
            filesView.SelectItemByPath(firstParent.FullPath);
            filesView.ToggleSelectionAndAdvance();
            filesView.InvertSelection();
            DrainUi();

            var inverted = filesView.MarkedItems.GetItems().ToList();
            Assert.Single(inverted);
            Assert.IsType<SearchResultFileViewModel>(inverted[0]);
            Assert.NotSame(firstParent, inverted[0]);

            view.Close();
            return true;
        });
    }

    [Fact]
    public void RevealInFolder_WhenNavigationFails_PreservesInlineSearchResultsAndSnapshot()
    {
        var inner = CreateSampleWorkspaceProvider();
        var failingNavProvider = new FailingDirectoryProvider(inner, "/workspace/src");

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(failingNavProvider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var spec = new PaneSearchSpec("/workspace", "App.cs", IsContentMode: false);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(spec));
            var hit = Assert.IsType<SearchResultFileViewModel>(Assert.Single(vm.Left.Files));
            var priorSnapshot = vm.Left.ActiveTab.SavedSearchSnapshot;

            RunTaskOnUi(vm.Left.RevealInFolder(hit));

            Assert.True(vm.Left.IsInlineSearchMode);
            Assert.Equal(spec, vm.Left.SearchContext.ActiveSpec);
            Assert.Same(priorSnapshot, vm.Left.ActiveTab.SavedSearchSnapshot);
            Assert.Single(vm.Left.Files);
            return true;
        });
    }

    [Fact]
    public void StreamingGroupedContentSearch_PreservesUserCollapsedNodeAcrossSubsequentBatches()
    {
        var streamingProvider = new GatedContentStreamingProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(streamingProvider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var searchTask = vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "hit", IsContentMode: true, IsGrouped: true));
            WaitUntil(() => streamingProvider.Batch1Delivered && vm.Left.Files.OfType<SearchResultFileViewModel>().Count() == 1);

            var firstParent = vm.Left.Files.OfType<SearchResultFileViewModel>().Single();
            vm.Left.ToggleSearchResultExpanded(firstParent);
            Assert.False(firstParent.IsExpanded);
            Assert.Empty(vm.Left.Files.OfType<SearchMatchLineFileViewModel>());

            streamingProvider.ReleaseBatch2();
            RunTaskOnUi(searchTask);

            var parents = vm.Left.Files.OfType<SearchResultFileViewModel>().ToList();
            Assert.Equal(2, parents.Count);
            var collapsed = parents.Single(p => p.FullPath == firstParent.FullPath);
            var expanded = parents.Single(p => p.FullPath != firstParent.FullPath);
            Assert.False(collapsed.IsExpanded);
            Assert.True(expanded.IsExpanded);
            Assert.DoesNotContain(vm.Left.Files.OfType<SearchMatchLineFileViewModel>(),
                m => ReferenceEquals(m.ParentResult, collapsed));
            Assert.Contains(vm.Left.Files.OfType<SearchMatchLineFileViewModel>(),
                m => ReferenceEquals(m.ParentResult, expanded));
            return true;
        });
    }

    [Fact]
    public void SetColumnsDuringInlineSearchMode_DoesNotOverwriteDirectoryColumns()
    {
        var provider = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);
            Assert.Equal(FileColumns.DefaultColumns, vm.Left.Columns);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "ext:cs", IsContentMode: false)));
            Assert.Equal(FileColumns.FileSearchColumns, vm.Left.Columns);

            // Customize columns while inside InlineSearchMode.
            vm.Left.SetColumns([FileColumns.Name, FileColumns.Location]);
            Assert.Equal([FileColumns.Name, FileColumns.Location], vm.Left.Columns);

            // Exiting back to directory mode must use DefaultColumns rather than the search columns.
            vm.Left.ExitInlineSearch();
            WaitUntil(() => !vm.Left.IsInlineSearchMode && !vm.Left.IsLoading);
            Assert.Equal(FileColumns.DefaultColumns, vm.Left.Columns);
            return true;
        });
    }

    [Fact]
    public void TransferConfirmViewModel_UpdatesDuplicateBasenameWarningForMoveAndPreserveRelativeStructure()
    {
        var moveVm = new TransferConfirmViewModel(new TransferOptions
        {
            SourcePaths = ["/workspace/a/dup.txt", "/workspace/b/dup.txt"],
            DestinationDirectory = "/other",
            Kind = TransferKind.Move,
            HasDuplicateBasenames = true,
            DuplicateBasenameExample = "dup.txt",
            RelativeRootDirectory = "/workspace",
        });

        Assert.Contains("Moving flat", moveVm.DuplicateBasenameWarning, StringComparison.Ordinal);
        Assert.DoesNotContain("Copying flat", moveVm.DuplicateBasenameWarning, StringComparison.Ordinal);
        Assert.True(moveVm.ShowDuplicateBasenameWarning);

        var notified = new List<string?>();
        moveVm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
        moveVm.PreserveRelativeStructure = true;

        Assert.False(moveVm.ShowDuplicateBasenameWarning);
        Assert.Contains(nameof(TransferConfirmViewModel.ShowDuplicateBasenameWarning), notified);

        moveVm.PreserveRelativeStructure = false;
        Assert.True(moveVm.ShowDuplicateBasenameWarning);
    }

    [Fact]
    public void NavigateBackToCachedSearchSnapshotMidFlight_DoesNotOverwriteRestoredSnapshot()
    {
        var streamingProvider = new CachedBackRaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(streamingProvider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            // First search completes and caches a SearchHistoryEntry.
            var spec1 = new PaneSearchSpec("/workspace", "Alpha", IsContentMode: false);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(spec1));
            Assert.False(vm.Left.SearchContext.IsSearching);
            var firstHit = Assert.IsType<SearchResultFileViewModel>(Assert.Single(vm.Left.Files));
            Assert.Equal("Alpha.cs", firstHit.Name);

            // Second search streams batch 1 ("Beta.cs") and blocks waiting for cancellation.
            var spec2 = new PaneSearchSpec("/workspace", "Beta", IsContentMode: false);
            var slowTask = vm.Left.StartInlineSearchAsync(spec2);
            WaitUntil(() => streamingProvider.SecondSearchBlocked && vm.Left.SearchContext.IsSearching);

            // Mid-stream Alt+Left / GoBack restores the cached snapshot for spec1.
            Assert.True(vm.Left.CanGoBack);
            vm.Left.GoBack();
            RunTaskOnUi(slowTask);
            DrainUi();

            Assert.True(vm.Left.IsInlineSearchMode);
            Assert.Equal(spec1, vm.Left.SearchContext.ActiveSpec);
            Assert.True(vm.Left.SearchContext.IsCachedSnapshot);
            Assert.False(vm.Left.SearchContext.IsSearching);
            Assert.StartsWith("Cached", vm.Left.SearchContext.StatusSummaryText, StringComparison.Ordinal);
            var restoredHit = Assert.IsType<SearchResultFileViewModel>(Assert.Single(vm.Left.Files));
            Assert.Equal("Alpha.cs", restoredHit.Name);
            return true;
        });
    }

    [Fact]
    public void NotifyPathsDeletedAsync_InactiveInlineSearchTab_RestoresPreSearchViewModeAndSort()
    {
        var provider = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace/src");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace/src" && !vm.Left.IsLoading);

            var sizeDesc = new TabSortSpec(FileColumnIds.Size, SortDirection.Descending);
            vm.Left.SetViewMode(PaneViewMode.Thumbnails);
            vm.Left.SetSort(sizeDesc);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace/src", "*.cs", IsContentMode: false)));
            var inactiveSearchTab = vm.Left.ActiveTab;

            // Open second tab so tab 0 becomes inactive.
            vm.Left.OpenNewTab("/other");
            WaitUntil(() => vm.Left.CurrentPath == "/other" && !vm.Left.IsLoading);

            RunTaskOnUi(provider.DeleteFiles(new DeleteRequest { FullPaths = ["/workspace/src"], UseTrash = false }));
            RunTaskOnUi(vm.NotifyPathsDeletedAsync(vm.Right, "/workspace", ["/workspace/src"]));

            Assert.Equal("/workspace", inactiveSearchTab.Path);
            Assert.Equal(PaneListingMode.Directory, inactiveSearchTab.SavedListingMode);

            // Selecting the reconciled tab restores its pre-search Thumbnails view mode and Size Descending sort.
            vm.Left.SelectTab(inactiveSearchTab);
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);
            Assert.Equal(PaneListingMode.Directory, vm.Left.ListingMode);
            Assert.Equal(PaneViewMode.Thumbnails, vm.Left.ViewMode);
            Assert.Equal(sizeDesc, vm.Left.ActiveSort);
            return true;
        });
    }

    [Fact]
    public void NotifyPathsDeletedAsync_ActiveInlineSearchTab_ReconcilesOriginAndRootIndependently()
    {
        var provider = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            // Tab originates in /other, then runs a saved/scoped search rooted in /workspace/src.
            vm.Left.NavigateToPath("/other");
            WaitUntil(() => vm.Left.CurrentPath == "/other" && !vm.Left.IsLoading);
            var tab = vm.Left.ActiveTab;

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace/src", "*.cs", IsContentMode: false)));
            Assert.Equal("/other", vm.Left.GetTabOriginPath(tab));
            Assert.Equal("/workspace/src", vm.Left.SearchContext.ActiveSpec?.RootPath);

            // Deleting /workspace/src reconciles SearchRoot -> /workspace while leaving OriginPath == /other.
            RunTaskOnUi(provider.DeleteFiles(new DeleteRequest { FullPaths = ["/workspace/src"], UseTrash = false }));
            RunTaskOnUi(vm.NotifyPathsDeletedAsync(vm.Right, "/workspace", ["/workspace/src"]));

            Assert.True(vm.Left.IsInlineSearchMode);
            Assert.Equal("/workspace", vm.Left.CurrentPath);
            Assert.Equal("/workspace", vm.Left.SearchContext.ActiveSpec?.RootPath);
            Assert.Equal("/other", vm.Left.GetTabOriginPath(tab));
            Assert.Equal("/workspace", tab.SavedSearchSnapshot?.Spec.RootPath);
            Assert.Equal("/workspace", Assert.IsType<SearchHistoryEntry>(tab.CurrentHistoryEntry).Spec.RootPath);

            // Deleting /other reconciles OriginPath -> / while keeping RootPath == /workspace.
            RunTaskOnUi(provider.DeleteFiles(new DeleteRequest { FullPaths = ["/other"], UseTrash = false }));
            RunTaskOnUi(vm.NotifyPathsDeletedAsync(vm.Right, "/", ["/other"]));

            Assert.True(vm.Left.IsInlineSearchMode);
            Assert.Equal("/", vm.Left.GetTabOriginPath(tab));
            Assert.Equal("/workspace", vm.Left.CurrentPath);
            Assert.Equal("/workspace", vm.Left.SearchContext.ActiveSpec?.RootPath);

            // Exiting search and navigating back must restore the reconciled /workspace root, not deleted /workspace/src.
            vm.Left.ExitInlineSearch();
            WaitUntil(() => !vm.Left.IsInlineSearchMode && !vm.Left.IsLoading);
            Assert.True(vm.Left.CanGoBack);
            vm.Left.GoBack();
            WaitUntil(() => vm.Left.IsInlineSearchMode && !vm.Left.IsLoading);
            Assert.Equal("/workspace", vm.Left.CurrentPath);
            Assert.Equal("/workspace", vm.Left.SearchContext.ActiveSpec?.RootPath);
            return true;
        });
    }

    [Fact]
    public void CustomFilesView_GroupedContentSearch_NeverMarksMatchLineRowsViaSpaceInsertOrShiftSelection()
    {
        var provider = CreateUxShowcaseWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            var view = new MainView { DataContext = vm, Width = 1100, Height = 640 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);
            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true)));
            DrainUi();

            var leftList = FindFilesView(view, "LeftPane");
            leftList.Focus();
            DrainUi();

            var matchIdx = vm.Left.Files.ToList().FindIndex(f => f is SearchMatchLineFileViewModel);
            Assert.True(matchIdx > 0);
            var matchPt = RowPointInWindow(leftList, matchIdx, 180, view);
            view.MouseDown(matchPt, MouseButton.Left);
            view.MouseUp(matchPt, MouseButton.Left);
            DrainUi();
            Assert.IsType<SearchMatchLineFileViewModel>(leftList.CursorItem);

            // Space and Insert on a match line must never mark it.
            view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            view.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
            DrainUi();
            Assert.Empty(leftList.MarkedItems.GetItems());

            // Ctrl/Cmd+Click and Shift+Click on a match line must never mark it.
            var mod = HeadlessAvaloniaFixture.CommandRawModifier;
            view.MouseDown(matchPt, MouseButton.Left, mod);
            view.MouseUp(matchPt, MouseButton.Left, mod);
            view.MouseDown(matchPt, MouseButton.Left, RawInputModifiers.Shift);
            view.MouseUp(matchPt, MouseButton.Left, RawInputModifiers.Shift);
            DrainUi();
            Assert.DoesNotContain(leftList.MarkedItems.GetItems(), f => f is SearchMatchLineFileViewModel);

            // Shift+Down across parent and nested match lines must mark only parent SearchResultFileViewModel rows.
            var firstParentIdx = vm.Left.Files.ToList().FindIndex(f => f is SearchResultFileViewModel);
            var firstParentPt = RowPointInWindow(leftList, firstParentIdx, 180, view);
            view.MouseDown(firstParentPt, MouseButton.Left);
            view.MouseUp(firstParentPt, MouseButton.Left);
            for (var i = 0; i < vm.Left.Files.Count; i++)
            {
                view.KeyPress(Key.Down, RawInputModifiers.Shift, PhysicalKey.ArrowDown, null);
            }
            DrainUi();
            var marked = leftList.MarkedItems.GetItems().ToList();
            Assert.NotEmpty(marked);
            Assert.All(marked, item => Assert.IsType<SearchResultFileViewModel>(item));

            view.Close();
            return true;
        });
    }

    [Fact]
    public async Task LocalFileProvider_TransferWithRelativeRoot_RejectsIntermediateSymlinkInDestination()
    {
        var sourceRoot = Path.Combine(_tempDir, "sym-src");
        var sourceSub = Path.Combine(sourceRoot, "sub");
        var destRoot = Path.Combine(_tempDir, "sym-dst");
        var outsideDir = Path.Combine(_tempDir, "sym-outside");
        System.IO.Directory.CreateDirectory(sourceSub);
        System.IO.Directory.CreateDirectory(destRoot);
        System.IO.Directory.CreateDirectory(outsideDir);

        var sourceFile = Path.Combine(sourceSub, "file.txt");
        await File.WriteAllTextAsync(sourceFile, "payload");

        var symlinkSub = Path.Combine(destRoot, "sub");
        SymlinkTestHelper.CreateDirectorySymlinkOrJunction(symlinkSub, outsideDir);

        try
        {
            var provider = new LocalFileProvider();
            var result = await provider.TransferFiles(new TransferRequest
            {
                SourcePaths = [sourceFile],
                TargetDirectory = destRoot,
                Kind = TransferKind.Copy,
                Collision = TransferCollisionPolicy.Skip,
                RelativeRootDirectory = sourceRoot,
            });

            Assert.True(result.Failed);
            Assert.Equal(0, result.FilesTransferred);
            Assert.Contains(result.Failures, f => f.Message.Contains("symbolic link", StringComparison.OrdinalIgnoreCase));
            Assert.False(File.Exists(Path.Combine(outsideDir, "file.txt")));
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(symlinkSub))
                {
                    System.IO.Directory.Delete(symlinkSub, recursive: false);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void StreamingContentSearch_PreservesMidStreamToggleGroupModeAndPrunedResultsAcrossSubsequentBatches()
    {
        var streamingProvider = new GatedContentStreamingProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(streamingProvider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var searchTask = vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "hit", IsContentMode: true, IsGrouped: true));
            WaitUntil(() => streamingProvider.Batch1Delivered && vm.Left.Files.OfType<SearchResultFileViewModel>().Count() == 1);

            // Switch grouped -> flat and prune One.cs mid-stream before batch 2 arrives.
            vm.Left.ToggleSearchGroupMode();
            vm.Left.PruneSearchResultsInPlace(["/workspace/One.cs"]);
            Assert.False(vm.Left.SearchContext.IsGrouped);
            Assert.Empty(vm.Left.Files.OfType<SearchResultFileViewModel>());

            streamingProvider.ReleaseBatch2();
            RunTaskOnUi(searchTask);

            Assert.False(vm.Left.SearchContext.IsGrouped);
            Assert.False(vm.Left.ActiveTab.SavedSearchSnapshot?.Spec.IsGrouped);
            Assert.DoesNotContain(vm.Left.Files, f => f.FullPath == "/workspace/One.cs");
            var remaining = Assert.IsType<SearchResultFileViewModel>(Assert.Single(vm.Left.Files));
            Assert.Equal("/workspace/Two.cs", remaining.FullPath);
            Assert.False(remaining.IsGroupedContentRow);
            Assert.Empty(vm.Left.Files.OfType<SearchMatchLineFileViewModel>());
            return true;
        });
    }

    [Fact]
    public void BuildTabContextMenuSpecs_OnActiveInlineSearchTab_NewTabUsesOriginPathInsteadOfSearchRoot()
    {
        var provider = CreateSampleWorkspaceProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/other");
            WaitUntil(() => vm.Left.CurrentPath == "/other" && !vm.Left.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace/src", "*.cs", IsContentMode: false)));
            Assert.Equal("/workspace/src", vm.Left.CurrentPath);

            var newTabItem = vm.Left.BuildTabContextMenuSpecs().Single(i => i.Header == "New Tab");
            newTabItem.Command!.Execute(null);
            WaitUntil(() => vm.Left.ListingMode == PaneListingMode.Directory
                           && vm.Left.CurrentPath == "/other"
                           && !vm.Left.IsLoading);

            Assert.Equal("/other", vm.Left.CurrentPath);
            Assert.Equal(PaneListingMode.Directory, vm.Left.ListingMode);
            return true;
        });
    }

    [Fact]
    public void StreamingGroupedContentSearch_MidStreamRenameOfCollapsedResult_KeepsResultCollapsed()
    {
        var streamingProvider = new GatedContentStreamingProvider();

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(streamingProvider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            var searchTask = vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "hit", IsContentMode: true, IsGrouped: true));
            WaitUntil(() => streamingProvider.Batch1Delivered && vm.Left.Files.OfType<SearchResultFileViewModel>().Count() == 1);

            var firstParent = vm.Left.Files.OfType<SearchResultFileViewModel>().Single();
            vm.Left.ToggleSearchResultExpanded(firstParent);
            Assert.False(firstParent.IsExpanded);

            // Rename collapsed entry mid-stream before batch 2 arrives.
            vm.Left.ApplyRenameInPlaceInSearch("/workspace/One.cs", "/workspace/RenamedOne.cs");
            Assert.False(firstParent.IsExpanded);

            streamingProvider.ReleaseBatch2();
            RunTaskOnUi(searchTask);

            var renamedParent = vm.Left.Files.OfType<SearchResultFileViewModel>()
                .Single(p => p.FullPath == "/workspace/RenamedOne.cs");
            Assert.False(renamedParent.IsExpanded);
            Assert.DoesNotContain(vm.Left.Files.OfType<SearchMatchLineFileViewModel>(),
                m => ReferenceEquals(m.ParentResult, renamedParent));
            return true;
        });
    }

    [Fact]
    public void RenderSearchSuiteUxReviewScreenshots()
    {
        const long GiB = 1024L * 1024 * 1024;
        var themes = new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);
        var uxWorkspace = CreateUxShowcaseWorkspaceProvider();
        var captures = new List<MainUiScreenshotTests.CapturedScreenshot>();

        _avalonia.OnUiThread(() =>
        {
            // 1-2. Windows synthetic This PC (computer://) root in Light & Dark themes.
            var winProvider = CreateUxWindowsTreeProvider(
            [
                MakeUxDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", totalBytes: 512 * GiB, freeBytes: 184 * GiB),
                MakeUxDriveEntry(@"D:\", "Projects (D:)", "Projects", "Fixed", "NTFS", totalBytes: 1024 * GiB, freeBytes: 640 * GiB),
                MakeUxDriveEntry(@"E:\", "ArchiveUSB (E:)", "ArchiveUSB", "Removable", "exFAT", totalBytes: 128 * GiB, freeBytes: 42 * GiB),
                MakeUxDriveEntry(@"F:\", "BackupDisc (F:)", "BackupDisc", "CDRom", "UDF", totalBytes: 4 * GiB, freeBytes: 0),
                MakeUxDriveEntry(@"Z:\", @"Share (Z:)", "Share", "Network", "SMB", totalBytes: 4096 * GiB, freeBytes: 1520 * GiB),
            ]);

            using (var winVm = new MainViewModel(winProvider, Disposable.Empty, new DialogService(), null, themes, ServerScopeKey.Local))
            {
                var winView = new MainView { DataContext = winVm, Width = 1200, Height = 720 };
                winView.Show();
                WaitUntil(() => !winVm.IsLoading && !winVm.Left.IsLoading && !winVm.Right.IsLoading);

                winVm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
                winVm.Right.NavigateToPath(@"C:\");
                WaitUntil(() => winVm.Left.CurrentPath == FileSystemPath.ComputerRootPath
                               && winVm.Right.CurrentPath == @"C:\"
                               && !winVm.Left.IsLoading
                               && !winVm.Right.IsLoading);
                winVm.Left.RequestFocus();
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(winView, "01-this-pc-root-light", subdirectory: "search-suite-ux"));

                winVm.Themes.Preview("dark");
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(winView, "02-this-pc-root-dark", subdirectory: "search-suite-ux"));

                winView.Close();
            }

            // 3-12. Main workspace showcase views (file search, grouped/flat content search, Quick View, cached/cancelled, Bookmarks, Command Palette).
            var settings = CreateSettingsService();
            using (var vm = new MainViewModel(uxWorkspace, Disposable.Empty, new DialogService(), settings, themes, ServerScopeKey.Local))
            {
                var view = new MainView { DataContext = vm, Width = 1200, Height = 720 };
                view.Show();
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

                vm.Left.NavigateToPath("/workspace");
                vm.Right.NavigateToPath("/other");
                WaitUntil(() => vm.Left.CurrentPath == "/workspace" && vm.Right.CurrentPath == "/other" && !vm.Left.IsLoading && !vm.Right.IsLoading);

                var leftList = FindFilesView(view, "LeftPane");
                leftList.Focus();
                DrainUi();

                // 3. File Search Results (Name | Location | Size | Modified)
                RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "Search", IsContentMode: false)));
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(view, "03-inline-search-file-results-light", subdirectory: "search-suite-ux"));

                // 4. Grouped Content Search (one parent expanded with highlighted lines, second collapsed, match line selected)
                RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true)));
                DrainUi();
                var groupedParents = vm.Left.Files.OfType<SearchResultFileViewModel>().ToList();
                Assert.True(groupedParents.Count >= 2);
                vm.Left.ToggleSearchResultExpanded(groupedParents[1]);
                DrainUi();
                var firstMatchIdx = vm.Left.Files.ToList().FindIndex(f => f is SearchMatchLineFileViewModel);
                Assert.True(firstMatchIdx >= 0);
                var matchPt = RowPointInWindow(leftList, firstMatchIdx, 180, view);
                view.MouseDown(matchPt, MouseButton.Left);
                view.MouseUp(matchPt, MouseButton.Left);
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(view, "04-inline-search-content-grouped-light", subdirectory: "search-suite-ux"));

                // 5. Grouped Content Search in Dark theme
                vm.Themes.Preview("dark");
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(view, "05-inline-search-content-grouped-dark", subdirectory: "search-suite-ux"));
                vm.Themes.Preview("light");
                DrainUi();

                // 6. Flat Content Search (IsGrouped: false)
                vm.Left.ToggleSearchGroupMode();
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(view, "06-inline-search-content-flat-light", subdirectory: "search-suite-ux"));
                vm.Left.ToggleSearchGroupMode();
                DrainUi();

                // 7. Quick View (Ctrl+Q) while a SearchMatchLineFileViewModel is selected -> previews ParentResult file in right pane
                settings.Current.AllowUnsandboxedPreview = true;
                var matchIdxForQuickView = vm.Left.Files.ToList().FindIndex(f => f is SearchMatchLineFileViewModel);
                Assert.True(matchIdxForQuickView >= 0);
                var qvMatchPt = RowPointInWindow(leftList, matchIdxForQuickView, 180, view);
                view.MouseDown(qvMatchPt, MouseButton.Left);
                view.MouseUp(qvMatchPt, MouseButton.Left);
                DrainUi();
                vm.Preview.ToggleQuickView();
                WaitUntil(() => vm.Preview.IsQuickViewOpen);
                for (var step = 0; step < 30; step++)
                {
                    DrainUi();
                    Thread.Sleep(30);
                }
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(view, "07-inline-search-quick-preview-light", subdirectory: "search-suite-ux"));
                vm.Preview.ToggleQuickView();
                WaitUntil(() => !vm.Preview.IsQuickViewOpen);
                settings.Current.AllowUnsandboxedPreview = false;
                DrainUi();

                // 8. Cached history snapshot restoration ("Cached · Ctrl+R to refresh")
                vm.Left.ExitInlineSearch();
                WaitUntil(() => vm.Left.ListingMode == PaneListingMode.Directory && !vm.Left.IsLoading);
                Assert.True(vm.Left.CanGoBack);
                vm.Left.GoBack();
                WaitUntil(() => vm.Left.ListingMode == PaneListingMode.InlineSearch && vm.Left.SearchContext.IsCachedSnapshot);
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(view, "08-inline-search-cached-history-light", subdirectory: "search-suite-ux"));

                // 10-11. Bookmarks overlay showing starred directories and magnifying-glass saved searches
                vm.Bookmarks.ToggleBookmark("/workspace/src");
                vm.Bookmarks.ToggleBookmark("/other");
                vm.Bookmarks.ToggleSavedSearchBookmark(
                    new PaneSearchSpec("/workspace", "ext:cs content:NEEDLE", IsContentMode: true, IsGrouped: true),
                    "Code Needles (C#)");
                vm.Bookmarks.Open(vm.Left);
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(view, "10-bookmarks-overlay-saved-searches-light", subdirectory: "search-suite-ux"));

                vm.Themes.Preview("dark");
                vm.Bookmarks.SelectedIndex = 2;
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(view, "11-bookmarks-overlay-saved-searches-dark", subdirectory: "search-suite-ux"));
                vm.Themes.Preview("light");
                vm.Bookmarks.Close();
                DrainUi();

                // 12. Command Palette showing search / reveal / bookmark commands
                leftList.Focus();
                DrainUi();
                view.KeyPress(Key.P, HeadlessAvaloniaFixture.CommandRawModifier | RawInputModifiers.Shift, PhysicalKey.P, "p");
                DrainUi();
                view.KeyTextInput("reveal");
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(view, "12-command-palette-search-commands", subdirectory: "search-suite-ux"));
                view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                DrainUi();

                view.Close();
            }

            // 9. Cancelled mid-flight search ("Cancelled · N results")
            var gatedProvider = new GatedStreamingSearchProvider();
            using (var cancelVm = new MainViewModel(gatedProvider, Disposable.Empty, new DialogService(), null, themes, ServerScopeKey.Local))
            {
                var cancelView = new MainView { DataContext = cancelVm, Width = 1200, Height = 720 };
                cancelView.Show();
                WaitUntil(() => !cancelVm.IsLoading && !cancelVm.Left.IsLoading);

                cancelVm.Left.NavigateToPath("/workspace");
                WaitUntil(() => cancelVm.Left.CurrentPath == "/workspace" && !cancelVm.Left.IsLoading);

                var pending = cancelVm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "*.cs", IsContentMode: false));
                WaitUntil(() => gatedProvider.FirstBatchDelivered && cancelVm.Left.Files.Count == 1);
                cancelVm.Left.Search.CancelSearch();
                RunTaskOnUi(pending);
                DrainUi();
                captures.Add(MainUiScreenshotTests.CaptureWindow(cancelView, "09-inline-search-cancelled-light", subdirectory: "search-suite-ux"));

                cancelView.Close();
            }

            // 13-15. TransferConfirmView duplicate-basename warning & Preserve relative folder structure states
            var copyVm = new TransferConfirmViewModel(new TransferOptions
            {
                SourcePaths = ["/workspace/a/dup.txt", "/workspace/b/sub/dup.txt"],
                DestinationDirectory = "/other",
                Kind = TransferKind.Copy,
                HasDuplicateBasenames = true,
                DuplicateBasenameExample = "dup.txt",
                RelativeRootDirectory = "/workspace",
            });
            var copyView = new TransferConfirmView { DataContext = copyVm };
            copyView.Show();
            DrainUi();
            captures.Add(MainUiScreenshotTests.CaptureWindow(copyView, "13-transfer-confirm-copy-duplicate-warning", subdirectory: "search-suite-ux"));
            copyView.Close();

            var moveVm = new TransferConfirmViewModel(new TransferOptions
            {
                SourcePaths = ["/workspace/a/dup.txt", "/workspace/b/sub/dup.txt"],
                DestinationDirectory = "/other",
                Kind = TransferKind.Move,
                HasDuplicateBasenames = true,
                DuplicateBasenameExample = "dup.txt",
                RelativeRootDirectory = "/workspace",
            });
            var moveView = new TransferConfirmView { DataContext = moveVm };
            moveView.Show();
            DrainUi();
            captures.Add(MainUiScreenshotTests.CaptureWindow(moveView, "14-transfer-confirm-move-duplicate-warning", subdirectory: "search-suite-ux"));
            moveView.Close();

            copyVm.PreserveRelativeStructure = true;
            var checkedView = new TransferConfirmView { DataContext = copyVm };
            checkedView.Show();
            DrainUi();
            captures.Add(MainUiScreenshotTests.CaptureWindow(checkedView, "15-transfer-confirm-preserve-structure-checked", subdirectory: "search-suite-ux"));
            checkedView.Close();

            return true;
        });

        Assert.Equal(15, captures.Count);
        foreach (var shot in captures)
        {
            Assert.True(File.Exists(shot.SavedPath), $"Expected screenshot at {shot.SavedPath}");
            Assert.True(new FileInfo(shot.SavedPath).Length > 5_000, $"Screenshot unexpectedly small: {shot.SavedPath}");
            Assert.True(shot.CountDistinctColors(shot.FullRect) > 10, $"Screenshot looks blank: {shot.SavedPath}");
        }
    }

    [Fact]
    public void UxReviewFixes_H1_H3_H5_M1_M2_M3_M5_M6_M7_M8_AreEnforced()
    {
        // M1: Distinct drive-type icons
        Assert.Equal(UiIcons.HardDrive, new DriveFileViewModel(MakeUxDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", 100, 50)).Icon);
        Assert.Equal(UiIcons.SdCard, new DriveFileViewModel(MakeUxDriveEntry(@"E:\", "USB (E:)", "USB", "Removable", "exFAT", 100, 50)).Icon);
        Assert.Equal(UiIcons.NetworkWired, new DriveFileViewModel(MakeUxDriveEntry(@"Z:\", "Share (Z:)", "Share", "Network", "SMB", 100, 50)).Icon);
        Assert.Equal(UiIcons.CompactDisc, new DriveFileViewModel(MakeUxDriveEntry(@"F:\", "Disc (F:)", "Disc", "CDRom", "UDF", 100, 0)).Icon);
        Assert.Equal(UiIcons.Memory, new DriveFileViewModel(MakeUxDriveEntry(@"R:\", "RAM (R:)", "RAM", "RamDisk", "FAT32", 100, 50)).Icon);

        // M3: Parent row pointing to computer:// advertises <This PC>
        var pcParent = new ParentDirectoryFileViewModel(new FileOrDirectory
        {
            Name = "This PC",
            FullPath = FileSystemPath.ComputerRootPath,
            LastWriteTime = Timestamp.FromDateTime(DateTime.UnixEpoch),
            Directory = new CrabCommander.Directory(),
        });
        Assert.Equal("..", pcParent.Name);
        Assert.Equal("<This PC>", pcParent.Size);
        Assert.Equal("This PC", pcParent.TypeName);

        // M8: TransferConfirmViewModel labels & warning link to checkbox
        var moveConfirm = new TransferConfirmViewModel(new TransferOptions
        {
            SourcePaths = ["/workspace/a/dup.txt", "/workspace/b/dup.txt"],
            DestinationDirectory = "/other",
            Kind = TransferKind.Move,
            HasDuplicateBasenames = true,
            DuplicateBasenameExample = "dup.txt",
            RelativeRootDirectory = "/workspace",
        });
        Assert.Contains("move link targets", moveConfirm.FollowSymlinksLabel, StringComparison.Ordinal);
        Assert.Equal("Preserve folder structure relative to /workspace", moveConfirm.PreserveRelativeStructureLabel);
        Assert.Contains("Enable 'Preserve folder structure' above", moveConfirm.DuplicateBasenameWarning, StringComparison.Ordinal);

        // H1: Space marks grouped content row without collapsing; Left/Right & chevron click preserve existing marks
        var uxWorkspace = CreateUxShowcaseWorkspaceProvider();
        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(uxWorkspace);
            var view = new MainView { DataContext = vm, Width = 1100, Height = 640 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            // H3: Track CanExecuteChanged notifications on pane mode transitions
            var canExecuteEvents = 0;
            vm.NewFolderCommand.CanExecuteChanged += (_, _) => canExecuteEvents++;
            vm.CopyFilesCommand.CanExecuteChanged += (_, _) => canExecuteEvents++;
            vm.DeleteFilesCommand.CanExecuteChanged += (_, _) => canExecuteEvents++;
            vm.EditFileCommand.CanExecuteChanged += (_, _) => canExecuteEvents++;

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);
            vm.Left.SetViewMode(PaneViewMode.Thumbnails);
            Assert.True(vm.Left.CanSwitchToGridView);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true)));
            DrainUi();
            Assert.True(canExecuteEvents > 0);
            Assert.False(vm.NewFolderCommand.CanExecute(null));
            Assert.False(vm.Left.CanSwitchToGridView);

            // H5: SetViewMode during InlineSearch must not overwrite pre-search Thumbnails mode
            vm.Left.SetViewMode(PaneViewMode.ThumbnailsOverlay);
            Assert.True(vm.Left.IsDetailsView);

            // M6: Reveal in Folder & Reveal in Opposite Pane promoted right after Open with gestures
            var leftList = FindFilesView(view, "LeftPane");
            leftList.Focus();
            DrainUi();
            var parents = vm.Left.Files.OfType<SearchResultFileViewModel>().ToList();
            Assert.True(parents.Count >= 2);
            var contextMenu = vm.Left.BuildItemContextMenuSpecs(hasClipboardItems: false);
            Assert.Equal("Open", contextMenu[0].Header);
            Assert.Equal("Reveal in Folder", contextMenu[1].Header);
            Assert.Equal(CommandGestures.RevealInFolder, contextMenu[1].InputGestureText);
            Assert.Equal("Reveal in Opposite Pane", contextMenu[2].Header);
            Assert.Equal(CommandGestures.RevealInOppositePane, contextMenu[2].InputGestureText);

            // H1a: Space marks parent 0 without collapsing it
            Assert.True(leftList.SelectItemByPath(parents[0].FullPath));
            view.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            DrainUi();
            Assert.True(parents[0].IsExpanded);
            Assert.Contains(parents[0], leftList.MarkedItems.GetItems());

            // H1b: Chevron click on parent 1 toggles expand/collapse while preserving mark on parent 0
            var parent1Idx = vm.Left.Files.ToList().FindIndex(f => ReferenceEquals(f, parents[1]));
            var chevronPt = RowPointInWindow(leftList, parent1Idx, 10, view);
            view.MouseDown(chevronPt, MouseButton.Left);
            view.MouseUp(chevronPt, MouseButton.Left);
            DrainUi();
            Assert.False(parents[1].IsExpanded);
            Assert.Contains(parents[0], leftList.MarkedItems.GetItems());

            // H1c: Right/Left expand & collapse parent 1 while preserving mark on parent 0
            view.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            DrainUi();
            Assert.True(parents[1].IsExpanded);
            Assert.Contains(parents[0], leftList.MarkedItems.GetItems());

            // M7: Bookmarks distinguish content search vs filename search subtitles
            var settings = CreateSettingsService();
            using var bmVm = new MainViewModel(uxWorkspace, Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);
            bmVm.Bookmarks.ToggleSavedSearchBookmark(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true), "Content Hit");
            bmVm.Bookmarks.ToggleSavedSearchBookmark(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: false, IsGrouped: false), "File Hit");
            bmVm.Bookmarks.Open(vm.Left);
            Assert.Contains(bmVm.Bookmarks.FilteredItems, i => i.Subtitle == "Content search in /workspace: NEEDLE");
            Assert.Contains(bmVm.Bookmarks.FilteredItems, i => i.Subtitle == "Search in /workspace: NEEDLE");
            Assert.Equal("Content search in /workspace: NEEDLE", bmVm.Bookmarks.CurrentPanePath);

            // H5 exit check: pre-search Thumbnails (not ThumbnailsOverlay) is restored
            vm.Left.ExitInlineSearch();
            WaitUntil(() => !vm.Left.IsInlineSearchMode && !vm.Left.IsLoading);
            Assert.Equal(PaneViewMode.Thumbnails, vm.Left.ViewMode);

            // M5: Cached status summary surfaces in StatusBarViewModel.FormatSelectionSummary
            Assert.True(vm.Left.CanGoBack);
            vm.Left.GoBack();
            WaitUntil(() => vm.Left.IsInlineSearchMode && vm.Left.SearchContext.IsCachedSnapshot);
            var cachedBar = StatusBarViewModel.FormatSelectionSummary(vm.Left);
            Assert.StartsWith("Cached · Ctrl+R to refresh", cachedBar, StringComparison.Ordinal);

            view.Close();
            return true;
        });

        // M2: PathDisplayToolTip & refusal wording use "This PC" instead of "computer://"
        var winProvider = CreateUxWindowsTreeProvider([MakeUxDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", 100, 50)]);
        _avalonia.OnUiThread(() =>
        {
            using var winVm = new MainViewModel(winProvider, Disposable.Empty, new DialogService(), null, null, ServerScopeKey.Local);
            WaitUntil(() => !winVm.IsLoading && !winVm.Left.IsLoading);
            winVm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => winVm.Left.IsComputerRoot && !winVm.Left.IsLoading);
            Assert.Equal("This PC", winVm.Left.PathDisplayToolTip);
            Assert.False(winVm.NewFolderCommand.CanExecute(null));
            Assert.False(winVm.DeleteFilesCommand.CanExecute(null));
            Assert.False(winVm.CopyFilesCommand.CanExecute(null));
            Assert.False(winVm.MoveFilesCommand.CanExecute(null));
            Assert.False(winVm.EditFileCommand.CanExecute(null));
            RunTaskOnUi(winVm.Left.PromptNewFolder());
            Assert.Contains("This PC", winVm.Left.TransferStatus, StringComparison.Ordinal);
            Assert.DoesNotContain("computer://", winVm.Left.TransferStatus, StringComparison.OrdinalIgnoreCase);
            return true;
        });
    }

    [Fact]
    public void ToggleSearchGroupPreservingSelection_PreservesScrollOffsetWhenScrolledDown()
    {
        var yamlBuilder = new StringBuilder();
        yamlBuilder.AppendLine("- Name: workspace");
        yamlBuilder.AppendLine("  IsDirectory: true");
        yamlBuilder.AppendLine("  Children:");
        const int fileCount = 35;
        for (var i = 0; i < fileCount; i++)
        {
            yamlBuilder.AppendLine($"    - Name: file_{i:D2}.txt");
            yamlBuilder.AppendLine("      IsDirectory: false");
            yamlBuilder.AppendLine("      Size: 40");
        }

        var yamlPath = Path.Combine(_tempDir, $"scroll-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(yamlPath, yamlBuilder.ToString());
        var provider = new InMemoryFileProvider(yamlPath);
        for (var i = 0; i < fileCount; i++)
        {
            SetNodeContent(provider, $"/workspace/file_{i:D2}.txt", "line1 NEEDLE\nline2 middle\nline3 NEEDLE\n");
        }

        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            var view = new MainView { DataContext = vm, Width = 1000, Height = 400 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            vm.Left.NavigateToPath("/workspace");
            WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true)));
            DrainUi();

            var leftList = FindFilesView(view, "LeftPane");
            var scrollViewer = leftList.FindAncestorOfType<ScrollViewer>();
            Assert.NotNull(scrollViewer);

            var parents = vm.Left.Files.OfType<SearchResultFileViewModel>().ToList();
            Assert.True(parents.Count >= 30);
            var targetParent = parents[25];

            Assert.True(leftList.TrySelectItem(targetParent));
            DrainUi();

            Assert.True(scrollViewer.Offset.Y > 0, $"Expected scrolled offset > 0, got {scrollViewer.Offset.Y}");
            Assert.True(targetParent.IsExpanded);

            leftList.Focus();
            DrainUi();

            // Collapse via Left arrow -> cursor stays on targetParent and viewport does not snap back to (0, 0).
            view.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            DrainUi();

            Assert.False(targetParent.IsExpanded);
            Assert.Same(targetParent, vm.Left.CursorItem);
            Assert.True(scrollViewer.Offset.Y > 0, $"Expected scroll offset > 0 after collapse, got {scrollViewer.Offset.Y}");
            var collapsedIdx = vm.Left.Files.IndexOf(targetParent);
            Assert.True(collapsedIdx >= 0);
            var collapsedTop = collapsedIdx * leftList.RowHeight;
            var collapsedBottom = collapsedTop + leftList.RowHeight;
            Assert.True(
                collapsedTop >= scrollViewer.Offset.Y && collapsedBottom <= scrollViewer.Offset.Y + scrollViewer.Viewport.Height,
                $"Collapsed row [{collapsedTop}, {collapsedBottom}] outside viewport [{scrollViewer.Offset.Y}, {scrollViewer.Offset.Y + scrollViewer.Viewport.Height}].");

            // Expand via Right arrow -> cursor stays on targetParent and viewport remains around it.
            view.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            DrainUi();

            Assert.True(targetParent.IsExpanded);
            Assert.Same(targetParent, vm.Left.CursorItem);
            Assert.True(scrollViewer.Offset.Y > 0, $"Expected scroll offset > 0 after expand, got {scrollViewer.Offset.Y}");
            var expandedIdx = vm.Left.Files.IndexOf(targetParent);
            Assert.True(expandedIdx >= 0);
            var expandedTop = expandedIdx * leftList.RowHeight;
            var expandedBottom = expandedTop + leftList.RowHeight;
            Assert.True(
                expandedTop >= scrollViewer.Offset.Y && expandedBottom <= scrollViewer.Offset.Y + scrollViewer.Viewport.Height,
                $"Expanded row [{expandedTop}, {expandedBottom}] outside viewport [{scrollViewer.Offset.Y}, {scrollViewer.Offset.Y + scrollViewer.Viewport.Height}].");

            view.Close();
            return true;
        });
    }

    [Fact]
    public void InlineSearchRootedAtComputerRoot_DisablesOpenTerminalHereUnlessRealFolderSelected()
    {
        var provider = new ComputerRootSearchProvider();
        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.IsComputerRoot && !vm.Left.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec(FileSystemPath.ComputerRootPath, "Item", IsContentMode: false)));
            WaitUntil(() => vm.Left.IsInlineSearchMode && !vm.Left.SearchContext.IsSearching);

            var fileResult = vm.Left.Files.OfType<SearchResultFileViewModel>().Single(r => !r.IsDirectory);
            var folderResult = vm.Left.Files.OfType<SearchResultFileViewModel>().Single(r => r.IsDirectory);

            vm.Left.HasFocus = true;
            vm.Right.HasFocus = false;
            vm.Left.CursorItem = fileResult;

            Assert.False(vm.OpenTerminalHereCommand.CanExecute(null));

            var commandsMenu = vm.BuildMenuBarSpecs().Single(m => m.Header == "Commands");
            var menuBarTerminal = commandsMenu.Children.Single(c => !c.IsSeparator && c.Header == "Open Terminal Here");
            Assert.False(menuBarTerminal.IsEnabled);

            var emptyTerminal = vm.Left.BuildEmptySpaceContextMenuSpecs(
                    hasClipboardItems: false,
                    isCompactMenuBarSupported: true,
                    showMenuBar: true)
                .Single(s => !s.IsSeparator && s.Header == "Open Terminal Here");
            Assert.False(emptyTerminal.IsEnabled);

            var pathBarTerminal = vm.Left.BuildPathBarContextMenuSpecs(hasClipboardText: false)
                .Single(s => !s.IsSeparator && s.Header == "Open Terminal Here");
            Assert.False(pathBarTerminal.IsEnabled);

            var fileItemTerminal = vm.Left.BuildItemContextMenuSpecs(hasClipboardItems: false)
                .Single(s => !s.IsSeparator && s.Header == "Open Terminal Here");
            Assert.False(fileItemTerminal.IsEnabled);

            // Selecting a real folder search result enables item context menu "Open Terminal Here"
            // while the pane-level command remains disabled because CurrentPath is still computer://.
            vm.Left.CursorItem = folderResult;
            var folderItemTerminal = vm.Left.BuildItemContextMenuSpecs(hasClipboardItems: false)
                .Single(s => !s.IsSeparator && s.Header == "Open Terminal Here");
            Assert.True(folderItemTerminal.IsEnabled);
            Assert.False(vm.OpenTerminalHereCommand.CanExecute(null));

            return true;
        });
    }

    [Fact]
    public void NavigationHistoryItems_DisplayThisPcInsteadOfComputerRootScheme()
    {
        var provider = new ComputerRootSearchProvider();
        _avalonia.OnUiThread(() =>
        {
            using var vm = CreateMainVm(provider);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            vm.Left.NavigateToPath(FileSystemPath.ComputerRootPath);
            WaitUntil(() => vm.Left.IsComputerRoot && !vm.Left.IsLoading);

            RunTaskOnUi(vm.Left.StartInlineSearchAsync(new PaneSearchSpec(FileSystemPath.ComputerRootPath, "Item", IsContentMode: false)));
            WaitUntil(() => vm.Left.IsInlineSearchMode && !vm.Left.SearchContext.IsSearching);

            vm.Left.RefreshHistoryMenu();
            var computerHistoryItems = vm.Left.HistoryItems
                .Where(h => h.Path == FileSystemPath.ComputerRootPath)
                .ToList();

            Assert.True(computerHistoryItems.Count >= 2, $"Expected directory and search visits for computer://, found {computerHistoryItems.Count}.");
            Assert.All(computerHistoryItems, item =>
            {
                Assert.Equal(FileSystemPath.ComputerRootDisplayName, item.DisplayPath);
                Assert.DoesNotContain(FileSystemPath.ComputerRootPath, item.DisplayPath, StringComparison.OrdinalIgnoreCase);
            });

            return true;
        });
    }

    private sealed class ComputerRootSearchProvider : IFileProvider
    {
        private static readonly Timestamp Now = Timestamp.FromDateTime(new DateTime(2026, 12, 17, 10, 30, 0, DateTimeKind.Utc));
        private static readonly IReadOnlyList<DriveVolume> Drives =
        [
            new(@"C:\", @"C:\", "Windows", "Fixed", 100, 50, true, "NTFS"),
        ];

        public Task Connect() => Task.CompletedTask;
        public string GetDefaultPathSync() => @"C:\";
        public Task<string> GetDefaultPath() => Task.FromResult(@"C:\");
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => Task.FromResult(@"C:\");
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => Task.FromResult(Drives);
        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken) => Task.FromResult(Drives);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath)
        {
            if (FileSystemPath.IsComputerRoot(fullPath))
            {
                var driveEntry = MakeUxDriveEntry(@"C:\", "Windows (C:)", "Windows", "Fixed", "NTFS", 100, 50);
                return Task.FromResult(new DirectoryListing(FileSystemPath.ComputerRootPath, null, [driveEntry]));
            }

            return Task.FromResult(new DirectoryListing(fullPath, FileSystemPath.ComputerRootPath, []));
        }

        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            GetDirectoryListing(fullPath);

        public async Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => (await GetDirectoryListing(fullPath)).Entries;
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TransferResult());
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => Task.FromResult(parentPath);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => Task.FromResult(sourceFullPath);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new DeleteResult());
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TreeSizeSummary(0, 0, 0, Completed: true));

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new SearchFilesBatch(
                [
                    new DomainSearch.SearchFileHit(
                        new FileOrDirectory { Name = "Item.txt", FullPath = @"C:\a\Item.txt", LastWriteTime = Now, File = new PlainFile { SizeBytes = 10 } },
                        100,
                        []),
                    new DomainSearch.SearchFileHit(
                        new FileOrDirectory { Name = "ItemDir", FullPath = @"C:\a\ItemDir", LastWriteTime = Now, Directory = new CrabCommander.Directory() },
                        90,
                        []),
                ],
                new DomainSearch.SearchProgressStats { EntriesScanned = 2, MatchesFound = 2 },
                IsFinal: true);
        }
    }

    private InMemoryFileProvider CreateUxShowcaseWorkspaceProvider()
    {
        var yamlPath = Path.Combine(_tempDir, $"ux-workspace-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(yamlPath, """
            - Name: workspace
              IsDirectory: true
              Children:
                - Name: Readme.md
                  IsDirectory: false
                  Size: 410
                - Name: SearchConfig.json
                  IsDirectory: false
                  Size: 280
                - Name: src
                  IsDirectory: true
                  Children:
                    - Name: App.cs
                      IsDirectory: false
                      Size: 1240
                    - Name: SearchEngine.cs
                      IsDirectory: false
                      Size: 2850
                    - Name: search-notes
                      IsDirectory: true
                      Children:
                        - Name: SearchDesign.md
                          IsDirectory: false
                          Size: 640
            - Name: other
              IsDirectory: true
              Children:
                - Name: deploy.sh
                  IsDirectory: false
                  Size: 120
                - Name: release-notes.md
                  IsDirectory: false
                  Size: 340
            """);

        var provider = new InMemoryFileProvider(yamlPath);
        SetNodeContent(provider, "/workspace/Readme.md", "# CrabCommander Workspace\nOverview of search components.\n");
        SetNodeContent(provider, "/workspace/SearchConfig.json", "{\n  \"maxResults\": 2000,\n  \"respectGitIgnore\": true\n}\n");
        SetNodeContent(provider, "/workspace/src/App.cs",
            "using CrabCommander.Search;\n" +
            "var first = FindNEEDLE(\"NEEDLE\", caseSensitive: true);\n" +
            "// Skip irrelevant header comments\n" +
            "var backup = FallbackNEEDLE(first, \"NEEDLE\");\n" +
            "return backup.Count;\n");
        SetNodeContent(provider, "/workspace/src/SearchEngine.cs",
            "namespace CrabCommander.Search;\n" +
            "public sealed class SearchEngine\n" +
            "{\n" +
            "    public string DefaultToken => \"NEEDLE\";\n" +
            "    public bool Matches(string text) => text.Contains(\"NEEDLE\", StringComparison.Ordinal);\n" +
            "}\n");
        SetNodeContent(provider, "/workspace/src/search-notes/SearchDesign.md", "# Search Design\nInline pane details.\n");
        SetNodeContent(provider, "/other/deploy.sh", "#!/bin/sh\necho deploy\n");
        SetNodeContent(provider, "/other/release-notes.md", "# Release Notes\n");
        return provider;
    }

    private static FileOrDirectory MakeUxDriveEntry(
        string rootPath,
        string displayName,
        string label,
        string driveType,
        string fileSystem,
        long? totalBytes,
        long? freeBytes,
        bool isReady = true)
    {
        var info = new DriveVolumeMetadata
        {
            Label = label,
            DriveType = driveType,
            FileSystem = fileSystem,
            IsReady = isReady,
        };
        if (totalBytes.HasValue)
        {
            info.TotalBytes = totalBytes.Value;
        }
        if (freeBytes.HasValue)
        {
            info.FreeBytes = freeBytes.Value;
        }

        return new FileOrDirectory
        {
            Name = displayName,
            FullPath = rootPath,
            LastWriteTime = Timestamp.FromDateTime(DateTime.UnixEpoch),
            Directory = new CrabCommander.Directory { DriveInfo = info },
        };
    }

    private static IFileProvider CreateUxWindowsTreeProvider(IReadOnlyList<FileOrDirectory> computerEntries)
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 17, 10, 30, 0, DateTimeKind.Utc));
        IReadOnlyList<DriveVolume> drives =
        [
            new(@"C:\", @"C:\", "Windows", "Fixed", 512L * 1024 * 1024 * 1024, 184L * 1024 * 1024 * 1024, true, "NTFS"),
            new(@"D:\", @"D:\", "Projects", "Fixed", 1024L * 1024 * 1024 * 1024, 640L * 1024 * 1024 * 1024, true, "NTFS"),
            new(@"E:\", @"E:\", "ArchiveUSB", "Removable", 128L * 1024 * 1024 * 1024, 42L * 1024 * 1024 * 1024, true, "exFAT"),
            new(@"F:\", @"F:\", "BackupDisc", "CDRom", 4L * 1024 * 1024 * 1024, 0, true, "UDF"),
            new(@"Z:\", @"Z:\", "Share", "Network", 4096L * 1024 * 1024 * 1024, 1520L * 1024 * 1024 * 1024, true, "SMB"),
        ];

        var listings = new Dictionary<string, DirectoryListing>(StringComparer.OrdinalIgnoreCase)
        {
            [FileSystemPath.ComputerRootPath] = new(FileSystemPath.ComputerRootPath, null, computerEntries),
            [@"C:\"] = new(@"C:\", FileSystemPath.ComputerRootPath,
            [
                new FileOrDirectory { Name = "Users", FullPath = @"C:\Users", LastWriteTime = now, Directory = new CrabCommander.Directory() },
                new FileOrDirectory { Name = "Program Files", FullPath = @"C:\Program Files", LastWriteTime = now, Directory = new CrabCommander.Directory() },
            ]),
            [@"C:\Users"] = new(@"C:\Users", @"C:\",
            [
                new FileOrDirectory { Name = "dev", FullPath = @"C:\Users\dev", LastWriteTime = now, Directory = new CrabCommander.Directory() },
                new FileOrDirectory { Name = "notes.txt", FullPath = @"C:\Users\notes.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 2048 } },
            ]),
        };

        return new UxWindowsTreeProvider(listings, drives);
    }

    private sealed class UxWindowsTreeProvider(
        IReadOnlyDictionary<string, DirectoryListing> listings,
        IReadOnlyList<DriveVolume> drives) : IFileProvider
    {
        public Task Connect() => Task.CompletedTask;
        public string GetDefaultPathSync() => @"C:\Users";
        public Task<string> GetDefaultPath() => Task.FromResult(@"C:\Users");
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => Task.FromResult(@"C:\Users");
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => Task.FromResult(drives);
        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken) => Task.FromResult(drives);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) =>
            Task.FromResult(FileSystemPath.IsComputerRoot(fullPath) && listings.TryGetValue(FileSystemPath.ComputerRootPath, out var pc)
                ? pc
                : (listings.TryGetValue(fullPath, out var listing)
                    ? listing
                    : new DirectoryListing(fullPath, FileSystemPath.GetParentDirectory(fullPath), [])));
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) => GetDirectoryListing(fullPath);
        public async Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => (await GetDirectoryListing(fullPath)).Entries;
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TransferResult());
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => Task.FromResult(parentPath);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => Task.FromResult(sourceFullPath);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new DeleteResult());
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TreeSizeSummary(0, 0, 0, Completed: true));
        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(DriveVolumeMatcher.ResolveVolumeSpaceFromDrives(path, drives));
    }

    private sealed class CachedBackRaceProvider : IFileProvider
    {
        public bool SecondSearchBlocked { get; private set; }
        public Task Connect() => Task.CompletedTask;
        public string GetDefaultPathSync() => "/workspace";
        public Task<string> GetDefaultPath() => Task.FromResult("/workspace");
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => Task.FromResult("/workspace");
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => Task.FromResult<IEnumerable<FileOrDirectory>>([]);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => Task.FromResult(new DirectoryListing(fullPath, null, []));
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) => GetDirectoryListing(fullPath);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TransferResult());
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => Task.FromResult(parentPath);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => Task.FromResult(sourceFullPath);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new DeleteResult());
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TreeSizeSummary(0, 0, 0, Completed: true));

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var now = Timestamp.FromDateTime(new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc));
            if (string.Equals(query.Query, "Alpha", StringComparison.OrdinalIgnoreCase))
            {
                yield return new SearchFilesBatch(
                    [new DomainSearch.SearchFileHit(new FileOrDirectory { Name = "Alpha.cs", FullPath = "/workspace/Alpha.cs", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } }, 100, [])],
                    new DomainSearch.SearchProgressStats { EntriesScanned = 1, MatchesFound = 1 },
                    IsFinal: true);
                yield break;
            }

            yield return new SearchFilesBatch(
                [new DomainSearch.SearchFileHit(new FileOrDirectory { Name = "Beta.cs", FullPath = "/workspace/Beta.cs", LastWriteTime = now, File = new PlainFile { SizeBytes = 20 } }, 100, [])],
                new DomainSearch.SearchProgressStats { EntriesScanned = 1, MatchesFound = 1 },
                IsFinal: false);
            SecondSearchBlocked = true;
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private sealed class FakeRankedSearchProvider : IFileProvider
    {
        public Task Connect() => Task.CompletedTask;
        public string GetDefaultPathSync() => "/workspace";
        public Task<string> GetDefaultPath() => Task.FromResult("/workspace");
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => Task.FromResult("/workspace");
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => Task.FromResult<IEnumerable<FileOrDirectory>>([]);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => Task.FromResult(new DirectoryListing(fullPath, null, []));
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) => GetDirectoryListing(fullPath);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TransferResult());
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => Task.FromResult(parentPath);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => Task.FromResult(sourceFullPath);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new DeleteResult());
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TreeSizeSummary(0, 0, 0, Completed: true));

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            var now = Timestamp.FromDateTime(new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc));
            yield return new SearchFilesBatch(
                [
                    new DomainSearch.SearchFileHit(new FileOrDirectory { Name = "z_top.txt", FullPath = "/workspace/z_top.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } }, 100, []),
                    new DomainSearch.SearchFileHit(new FileOrDirectory { Name = "m_mid.txt", FullPath = "/workspace/m_mid.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 20 } }, 50, []),
                    new DomainSearch.SearchFileHit(new FileOrDirectory { Name = "a_low.txt", FullPath = "/workspace/a_low.txt", LastWriteTime = now, File = new PlainFile { SizeBytes = 30 } }, 10, []),
                ],
                new DomainSearch.SearchProgressStats(),
                IsFinal: true);
        }
    }

    private sealed class GatedStreamingSearchProvider : IFileProvider
    {
        public bool FirstBatchDelivered { get; private set; }
        public Task Connect() => Task.CompletedTask;
        public string GetDefaultPathSync() => "/workspace";
        public Task<string> GetDefaultPath() => Task.FromResult("/workspace");
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => Task.FromResult("/workspace");
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => Task.FromResult<IEnumerable<FileOrDirectory>>([]);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => Task.FromResult(new DirectoryListing(fullPath, null, []));
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) => GetDirectoryListing(fullPath);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TransferResult());
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => Task.FromResult(parentPath);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => Task.FromResult(sourceFullPath);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new DeleteResult());
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TreeSizeSummary(0, 0, 0, Completed: true));

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var now = Timestamp.FromDateTime(new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc));
            yield return new SearchFilesBatch(
                [new DomainSearch.SearchFileHit(new FileOrDirectory { Name = "First.cs", FullPath = "/workspace/First.cs", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } }, 10, [])],
                new DomainSearch.SearchProgressStats { EntriesScanned = 1, MatchesFound = 1 },
                IsFinal: false);
            FirstBatchDelivered = true;
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private sealed class GatedContentStreamingProvider : IFileProvider
    {
        private readonly TaskCompletionSource _releaseBatch2 = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Batch1Delivered { get; private set; }
        public void ReleaseBatch2() => _releaseBatch2.TrySetResult();
        public Task Connect() => Task.CompletedTask;
        public string GetDefaultPathSync() => "/workspace";
        public Task<string> GetDefaultPath() => Task.FromResult("/workspace");
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => Task.FromResult("/workspace");
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => Task.FromResult<IEnumerable<FileOrDirectory>>([]);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => Task.FromResult(new DirectoryListing(fullPath, null, []));
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) => GetDirectoryListing(fullPath);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TransferResult());
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) => Task.FromResult(parentPath);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) => Task.FromResult(sourceFullPath);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new DeleteResult());
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult(new TreeSizeSummary(0, 0, 0, Completed: true));

        public async IAsyncEnumerable<SearchContentBatch> SearchContent(
            SearchContentQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var now = Timestamp.FromDateTime(new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc));
            yield return new SearchContentBatch(
                [
                    new DomainSearch.SearchContentFileResult(
                        new FileOrDirectory { Name = "One.cs", FullPath = "/workspace/One.cs", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
                        [new DomainSearch.ContentLineMatch(1, 0, "hit one", false, false, [new DomainSearch.SubmatchSpan(0, 3)])],
                        1, false, null),
                ],
                new DomainSearch.SearchProgressStats { EntriesScanned = 1, MatchesFound = 1 },
                IsFinal: false);
            Batch1Delivered = true;
            await _releaseBatch2.Task.WaitAsync(cancellationToken);

            yield return new SearchContentBatch(
                [
                    new DomainSearch.SearchContentFileResult(
                        new FileOrDirectory { Name = "Two.cs", FullPath = "/workspace/Two.cs", LastWriteTime = now, File = new PlainFile { SizeBytes = 10 } },
                        [new DomainSearch.ContentLineMatch(1, 0, "hit two", false, false, [new DomainSearch.SubmatchSpan(0, 3)])],
                        1, false, null),
                ],
                new DomainSearch.SearchProgressStats { EntriesScanned = 2, MatchesFound = 2 },
                IsFinal: true);
        }
    }

    private sealed class FailingDirectoryProvider(InMemoryFileProvider inner, string failingDirectory) : IFileProvider
    {
        public Task Connect() => inner.Connect();
        public string GetDefaultPathSync() => inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => inner.GetDefaultPath();
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => inner.GetDefaultPath(cancellationToken);
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => inner.GetDrives();
        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken) => inner.GetDrives(cancellationToken);
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => inner.GetFiles(fullPath);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath) =>
            FileSystemPath.IsSameOrDescendantPath(fullPath, failingDirectory)
                ? Task.FromException<DirectoryListing>(new UnauthorizedAccessException($"Denied: {fullPath}"))
                : inner.GetDirectoryListing(fullPath);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            GetDirectoryListing(fullPath);

        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            inner.TransferFiles(request, progress, cancellationToken);
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) =>
            inner.CreateDirectory(parentPath, name, cancellationToken);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            inner.Rename(sourceFullPath, newName, cancellationToken);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) =>
            inner.DeleteFiles(request, progress, cancellationToken);
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) =>
            inner.CalculateSize(fullPaths, progress, cancellationToken);
        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            inner.GetVolumeSpace(path, cancellationToken);
        public Task<FileRangeResult> ReadFileRange(string fullPath, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.ReadFileRange(fullPath, offset, length, cancellationToken);
        public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default) =>
            inner.GetSearchCapabilities(cancellationToken);
        public IAsyncEnumerable<SearchFilesBatch> SearchFiles(SearchFilesQuery query, CancellationToken cancellationToken = default) =>
            inner.SearchFiles(query, cancellationToken);
        public IAsyncEnumerable<SearchContentBatch> SearchContent(SearchContentQuery query, CancellationToken cancellationToken = default) =>
            inner.SearchContent(query, cancellationToken);
    }

    private SettingsService CreateSettingsService()
    {
        var service = new SettingsService(() => new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options));
        service.Load();
        return service;
    }

    private static MainViewModel CreateMainVm(IFileProvider provider) =>
        new(provider, Disposable.Empty, new DialogService(), settingsService: null, themeCatalog: null, serverKey: ServerScopeKey.Local);

    private InMemoryFileProvider CreateSampleWorkspaceProvider()
    {
        var yamlPath = Path.Combine(_tempDir, $"workspace-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(yamlPath, """
            - Name: workspace
              IsDirectory: true
              Children:
                - Name: Root.cs
                  IsDirectory: false
                  Size: 30
                - Name: Notes.md
                  IsDirectory: false
                  Size: 20
                - Name: src
                  IsDirectory: true
                  Children:
                    - Name: App.cs
                      IsDirectory: false
                      Size: 80
                    - Name: nested
                      IsDirectory: true
                      Children:
                        - Name: Deep.cs
                          IsDirectory: false
                          Size: 60
            - Name: other
              IsDirectory: true
              Children:
                - Name: extra.txt
                  IsDirectory: false
                  Size: 12
            """);

        var provider = new InMemoryFileProvider(yamlPath);
        SetNodeContent(provider, "/workspace/Root.cs", "class Root { /* NEEDLE one */ }\n");
        SetNodeContent(provider, "/workspace/Notes.md", "# Just notes\n");
        SetNodeContent(provider, "/workspace/src/App.cs", "var first = \"NEEDLE\";\nvar ok = 1;\nvar second = \"NEEDLE\";\n");
        SetNodeContent(provider, "/workspace/src/nested/Deep.cs", "class Deep {}\n");
        SetNodeContent(provider, "/other/extra.txt", "extra\n");
        return provider;
    }

    private InMemoryFileProvider CreateDuplicateBasenameWorkspaceProvider()
    {
        var yamlPath = Path.Combine(_tempDir, $"dup-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(yamlPath, """
            - Name: workspace
              IsDirectory: true
              Children:
                - Name: a
                  IsDirectory: true
                  Children:
                    - Name: dup.txt
                      IsDirectory: false
                      Size: 9
                - Name: b
                  IsDirectory: true
                  Children:
                    - Name: sub
                      IsDirectory: true
                      Children:
                        - Name: dup.txt
                          IsDirectory: false
                          Size: 8
            - Name: other
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(yamlPath);
        SetNodeContent(provider, "/workspace/a/dup.txt", "alpha-dup");
        SetNodeContent(provider, "/workspace/b/sub/dup.txt", "beta-dup");
        return provider;
    }

    private static void SetNodeContent(InMemoryFileProvider provider, string fullPath, string content)
    {
        if (provider.TryGetNode(fullPath, out var node) && node is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            node.BackingBytes = bytes;
            node.Size = bytes.LongLength;
        }
    }

    private static CustomFilesView FindFilesView(MainView view, string paneName) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == paneName)
            .GetVisualDescendants().OfType<CustomFilesView>().Single();

    private static Point RowPointInWindow(CustomFilesView filesView, int rowIndex, double xOffset, Window window)
    {
        var y = (rowIndex + 0.5) * filesView.RowHeight;
        var x = Math.Min(xOffset, Math.Max(4, filesView.Bounds.Width - 4));
        return filesView.TranslatePoint(new Point(x, y), window)
            ?? throw new InvalidOperationException("CustomFilesView is not attached to window.");
    }

    private static Rect BoundsInWindow(Visual visual, Window window)
    {
        var topLeft = visual.TranslatePoint(new Point(0, 0), window)
            ?? throw new InvalidOperationException($"Visual {visual.GetType().Name} is not attached to window.");
        return new Rect(topLeft, visual.Bounds.Size);
    }

    private static void RunTaskOnUi(Task task, int timeoutMs = 5000)
    {
        WaitUntil(() => task.IsCompleted, timeoutMs);
        task.GetAwaiter().GetResult();
    }

    private static T RunTaskOnUi<T>(Task<T> task, int timeoutMs = 5000)
    {
        WaitUntil(() => task.IsCompleted, timeoutMs);
        return task.GetAwaiter().GetResult();
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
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

    private static void DrainUi()
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class RecordingShellFileOpener : IShellFileOpener
    {
        public List<string> OpenedPaths { get; } = [];
        public void Open(string fullPath) => OpenedPaths.Add(fullPath);
    }

    private sealed class RecordingDialogService : IDialogService
    {
        private readonly IDialogService _inner = new DialogService();
        public List<object> ShownDialogs { get; } = [];
        public IDialogManager DialogManager => _inner.DialogManager;
        public void Show(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);
        public void Show<T>(INotifyPropertyChanged? ownerViewModel, INotifyPropertyChanged viewModel) => ShownDialogs.Add(viewModel);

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

    private sealed class StubClipboardService : IFileClipboardService
    {
        public FileClipboardPayload? Payload { get; set; }
        public FileClipboardPayload? CurrentInAppPayload => Payload;
        public string? Text { get; set; }
        public event EventHandler? Changed;

        public Task SetFilesAsync(IReadOnlyList<string> paths, TransferKind kind, string serverKey, bool writeToOsClipboard)
        {
            Payload = new FileClipboardPayload(paths, kind, serverKey);
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task<FileClipboardPayload?> GetFilesAsync(string currentServerKey, bool readFromOsClipboard) =>
            Task.FromResult(Payload);

        public Task<bool> SetTextAsync(string text)
        {
            Text = text;
            return Task.FromResult(true);
        }

        public Task<string?> GetTextAsync() => Task.FromResult(Text);

        public Task ClearFilesAsync()
        {
            Payload = null;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
    }

    private sealed class SpyInMemoryProvider(InMemoryFileProvider inner) : IFileProvider
    {
        public int GetFilesCalls { get; private set; }
        public int GetDirectoryListingCalls { get; private set; }
        public int SearchFilesCalls { get; private set; }
        public int SearchContentCalls { get; private set; }
        public List<TransferRequest> Transfers { get; } = [];
        public List<(string ParentPath, string Name)> CreatedDirectories { get; } = [];

        public Task Connect() => inner.Connect();
        public string GetDefaultPathSync() => inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => inner.GetDefaultPath();
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => inner.GetDefaultPath(cancellationToken);
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => inner.GetDrives();
        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken) => inner.GetDrives(cancellationToken);

        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath)
        {
            GetFilesCalls++;
            return inner.GetFiles(fullPath);
        }

        public Task<DirectoryListing> GetDirectoryListing(string fullPath)
        {
            GetDirectoryListingCalls++;
            return inner.GetDirectoryListing(fullPath);
        }

        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken)
        {
            GetDirectoryListingCalls++;
            return inner.GetDirectoryListing(fullPath, cancellationToken);
        }

        public Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Transfers.Add(request);
            return inner.TransferFiles(request, progress, cancellationToken);
        }

        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default)
        {
            CreatedDirectories.Add((parentPath, name));
            return inner.CreateDirectory(parentPath, name, cancellationToken);
        }

        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            inner.Rename(sourceFullPath, newName, cancellationToken);

        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) =>
            inner.DeleteFiles(request, progress, cancellationToken);

        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) =>
            inner.CalculateSize(fullPaths, progress, cancellationToken);

        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            inner.GetVolumeSpace(path, cancellationToken);

        public Task<FileRangeResult> ReadFileRange(string fullPath, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.ReadFileRange(fullPath, offset, length, cancellationToken);

        public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default) =>
            inner.GetSearchCapabilities(cancellationToken);

        public IAsyncEnumerable<SearchFilesBatch> SearchFiles(SearchFilesQuery query, CancellationToken cancellationToken = default)
        {
            SearchFilesCalls++;
            return inner.SearchFiles(query, cancellationToken);
        }

        public IAsyncEnumerable<SearchContentBatch> SearchContent(SearchContentQuery query, CancellationToken cancellationToken = default)
        {
            SearchContentCalls++;
            return inner.SearchContent(query, cancellationToken);
        }
    }

    private sealed class StaticQueryAdaptor(IEnumerable<FileViewModel> items) : IQueryAdaptor<FileViewModel>
    {
        private readonly IReadOnlyList<FileViewModel> _items = items.ToList();
        public IEnumerable<FileViewModel> GetItems() => _items;
    }

    private sealed class PartialMoveFailProvider(InMemoryFileProvider inner, string failingDescendantPath) : IFileProvider
    {
        public Task Connect() => inner.Connect();
        public string GetDefaultPathSync() => inner.GetDefaultPathSync();
        public Task<string> GetDefaultPath() => inner.GetDefaultPath();
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => inner.GetDefaultPath(cancellationToken);
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => inner.GetDrives();
        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken) => inner.GetDrives(cancellationToken);
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => inner.GetFiles(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => inner.GetDirectoryListing(fullPath);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            inner.GetDirectoryListing(fullPath, cancellationToken);
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) =>
            inner.CreateDirectory(parentPath, name, cancellationToken);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            inner.Rename(sourceFullPath, newName, cancellationToken);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) =>
            inner.DeleteFiles(request, progress, cancellationToken);
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) =>
            inner.CalculateSize(fullPaths, progress, cancellationToken);
        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            inner.GetVolumeSpace(path, cancellationToken);
        public Task<FileRangeResult> ReadFileRange(string fullPath, long offset, int length, CancellationToken cancellationToken = default) =>
            inner.ReadFileRange(fullPath, offset, length, cancellationToken);
        public Task<SearchCapabilities> GetSearchCapabilities(CancellationToken cancellationToken = default) =>
            inner.GetSearchCapabilities(cancellationToken);
        public IAsyncEnumerable<SearchFilesBatch> SearchFiles(SearchFilesQuery query, CancellationToken cancellationToken = default) =>
            inner.SearchFiles(query, cancellationToken);
        public IAsyncEnumerable<SearchContentBatch> SearchContent(SearchContentQuery query, CancellationToken cancellationToken = default) =>
            inner.SearchContent(query, cancellationToken);

        public Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new TransferResult
            {
                FilesTransferred = 1,
                FilesTotal = 2,
                Failures =
                [
                    new TransferFailure(failingDescendantPath, "/other/src/App.cs", "Simulated partial failure"),
                ],
            });
        }
    }

    private sealed class FakeWindowsSearchProvider : IFileProvider
    {
        public Task Connect() => Task.CompletedTask;
        public string GetDefaultPathSync() => @"C:\";
        public Task<string> GetDefaultPath() => Task.FromResult(@"C:\");
        public Task<string> GetDefaultPath(CancellationToken cancellationToken) => Task.FromResult(@"C:\");
        public Task<IReadOnlyList<DriveVolume>> GetDrives() => Task.FromResult<IReadOnlyList<DriveVolume>>([]);
        public Task<IReadOnlyList<DriveVolume>> GetDrives(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DriveVolume>>([]);
        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            Task.FromResult<IEnumerable<FileOrDirectory>>([]);
        public Task<DirectoryListing> GetDirectoryListing(string fullPath) =>
            Task.FromResult(new DirectoryListing(fullPath, null, []));
        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            GetDirectoryListing(fullPath);
        public Task<TransferResult> TransferFiles(TransferRequest request, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TransferResult());
        public Task<string> CreateDirectory(string parentPath, string name, CancellationToken cancellationToken = default) =>
            Task.FromResult(parentPath);
        public Task<string> Rename(string sourceFullPath, string newName, CancellationToken cancellationToken = default) =>
            Task.FromResult(sourceFullPath);
        public Task<DeleteResult> DeleteFiles(DeleteRequest request, IProgress<DeleteProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeleteResult());
        public Task<TreeSizeSummary> CalculateSize(IReadOnlyList<string> fullPaths, IProgress<TreeSizeSummary>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TreeSizeSummary(0, 0, 0, Completed: true));
        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<VolumeSpaceInfo?>(null);
        public Task<FileRangeResult> ReadFileRange(string fullPath, long offset, int length, CancellationToken cancellationToken = default) =>
            Task.FromResult(new FileRangeResult([], 0, Eof: true, 0));

        public async IAsyncEnumerable<SearchFilesBatch> SearchFiles(
            SearchFilesQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            var now = Timestamp.FromDateTime(new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc));
            var hits = new List<CrabCommander.Common.Search.SearchFileHit>
            {
                new(new FileOrDirectory
                {
                    Name = "Readme.txt",
                    FullPath = @"C:\a\Readme.txt",
                    LastWriteTime = now,
                    File = new PlainFile { SizeBytes = 10 },
                }, 10, []),
                new(new FileOrDirectory
                {
                    Name = "readme.txt",
                    FullPath = @"D:\b\readme.txt",
                    LastWriteTime = now,
                    File = new PlainFile { SizeBytes = 12 },
                }, 10, []),
            };
            yield return new SearchFilesBatch(hits, new CrabCommander.Common.Search.SearchProgressStats(), IsFinal: true);
        }
    }
}

/// <summary>
/// End-to-end gRPC round-trip tests for <see cref="TransferFilesRequest.RelativeRootDirectory"/>.
/// </summary>
[Collection(UdsServerCollection.Name)]
public class GrpcRelativeTransferTests : IDisposable
{
    private readonly string _root;

    public GrpcRelativeTransferTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.GrpcRelTransfer.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(_root))
            {
                System.IO.Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task FileGrpcServer_TransferFiles_PreservesRelativeRootDirectory()
    {
        var sourceRoot = Path.Combine(_root, "src");
        var subA = Path.Combine(sourceRoot, "alpha");
        var subB = Path.Combine(sourceRoot, "beta", "deep");
        var target = Path.Combine(_root, "dst");
        System.IO.Directory.CreateDirectory(subA);
        System.IO.Directory.CreateDirectory(subB);
        System.IO.Directory.CreateDirectory(target);

        var fileA = Path.Combine(subA, "dup.txt");
        var fileB = Path.Combine(subB, "dup.txt");
        await File.WriteAllTextAsync(fileA, "A");
        await File.WriteAllTextAsync(fileB, "B");

        var grpcServer = new FileGrpcServer(new LocalFileProvider());
        var writer = new RecordingStreamWriter<TransferFilesProgress>();
        await grpcServer.TransferFiles(
            new TransferFilesRequest
            {
                SourceFullPaths = { fileA, fileB },
                TargetDirectory = target,
                Move = false,
                Collision = TransferCollision.Skip,
                RelativeRootDirectory = sourceRoot,
            },
            writer,
            new StubServerCallContext());

        Assert.NotEmpty(writer.Messages);
        Assert.True(writer.Messages[^1].Completed);
        Assert.Equal(2, writer.Messages[^1].FilesDone);
        Assert.Equal("A", await File.ReadAllTextAsync(Path.Combine(target, "alpha", "dup.txt")));
        Assert.Equal("B", await File.ReadAllTextAsync(Path.Combine(target, "beta", "deep", "dup.txt")));
    }

    [ServerHostFact(Timeout = 90000)]
    public async Task Uds_TransferFiles_PreservesRelativeRootDirectoryRoundTrip()
    {
        using var server = ServerHandle.CreateLocalServer();
        using var client = FileGrpcClient.CreateLocalClient(server.Certificates);
        await client.Connect();

        var sourceRoot = Path.Combine(_root, "uds-src");
        var subA = Path.Combine(sourceRoot, "one");
        var subB = Path.Combine(sourceRoot, "two");
        var target = Path.Combine(_root, "uds-dst");
        System.IO.Directory.CreateDirectory(subA);
        System.IO.Directory.CreateDirectory(subB);
        System.IO.Directory.CreateDirectory(target);

        var fileA = Path.Combine(subA, "item.txt");
        var fileB = Path.Combine(subB, "item.txt");
        await File.WriteAllTextAsync(fileA, "one");
        await File.WriteAllTextAsync(fileB, "two");

        var result = await client.TransferFiles(new TransferRequest
        {
            SourcePaths = [fileA, fileB],
            TargetDirectory = target,
            Kind = TransferKind.Copy,
            Collision = TransferCollisionPolicy.Skip,
            RelativeRootDirectory = sourceRoot,
        });

        Assert.Equal(2, result.FilesTransferred);
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(target, "one", "item.txt")));
        Assert.Equal("two", await File.ReadAllTextAsync(Path.Combine(target, "two", "item.txt")));
    }

    private sealed class RecordingStreamWriter<T> : IServerStreamWriter<T>
    {
        public List<T> Messages { get; } = [];
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(T message)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class StubServerCallContext : ServerCallContext
    {
        protected override string MethodCore => "RelativeTransferTest";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
        protected override Metadata RequestHeadersCore { get; } = [];
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, new Dictionary<string, List<AuthProperty>>());

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options)
            => throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders)
            => Task.CompletedTask;
    }
}
