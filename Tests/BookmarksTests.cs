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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Models;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Schema v6 migration, per-server <see cref="BookmarkStore"/> persistence,
/// <see cref="BookmarksViewModel"/> editing/filtering, and headless <c>Ctrl+D</c>/<c>Ctrl+Shift+D</c>
/// overlay tests.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class BookmarksTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;
    private readonly string _dbPath;

    public BookmarksTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.Bookmarks.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "settings.db");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    private SettingsDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    private SettingsService CreateSettingsService()
    {
        var service = new SettingsService(CreateContext);
        service.Load();
        return service;
    }

    private void ExecuteSql(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private int ReadUserVersion()
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    [Fact]
    public void Version5Database_MigratesToVersion6_AndPreservesExistingTables()
    {
        ExecuteSql("""
            CREATE TABLE "UserSettings" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY AUTOINCREMENT,
                "SshHost" TEXT NOT NULL DEFAULT '',
                "SshPort" INTEGER NOT NULL DEFAULT 22,
                "SshUsername" TEXT NOT NULL DEFAULT '',
                "SshAuthType" TEXT NOT NULL DEFAULT 'Password',
                "SshPrivateKeyPath" TEXT NOT NULL DEFAULT '~/.ssh/id_rsa',
                "RemoteDirectory" TEXT NOT NULL DEFAULT '~/.crabcommander/',
                "TargetPlatformOverride" TEXT NOT NULL DEFAULT 'Auto-detect',
                "ThemeName" TEXT NOT NULL DEFAULT 'solarized'
            );
            INSERT INTO "UserSettings" ("Id", "SshHost", "SshPort", "SshUsername", "ThemeName")
            VALUES (1, 'prod.example.com', 22, 'alice', 'solarized');
            CREATE TABLE "CommandHistory" (
                "CommandId" TEXT NOT NULL CONSTRAINT "PK_CommandHistory" PRIMARY KEY,
                "UseCount" INTEGER NOT NULL DEFAULT 0,
                "LastUsedUtc" TEXT NOT NULL DEFAULT '',
                "LastQueryPhrase" TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE "PaneTabs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_PaneTabs" PRIMARY KEY AUTOINCREMENT,
                "ServerKey" TEXT NOT NULL,
                "PaneSide" TEXT NOT NULL,
                "SortOrder" INTEGER NOT NULL DEFAULT 0,
                "Path" TEXT NOT NULL DEFAULT '',
                "IsActive" INTEGER NOT NULL DEFAULT 0,
                "IsFocusedPane" INTEGER NOT NULL DEFAULT 0,
                "SortColumn" TEXT NOT NULL DEFAULT '',
                "SortDescending" INTEGER NOT NULL DEFAULT 0
            );
            INSERT INTO "PaneTabs" ("ServerKey", "PaneSide", "SortOrder", "Path", "IsActive", "IsFocusedPane")
            VALUES ('local', 'left', 0, '/home/alice', 1, 1);
            PRAGMA user_version = 5;
            """);

        var settings = CreateSettingsService();
        Assert.True(SettingsDbContext.CurrentSchemaVersion >= 6);
        Assert.Equal(SettingsDbContext.CurrentSchemaVersion, ReadUserVersion());
        Assert.Equal("solarized", settings.Current.ThemeName);
        Assert.Equal("/home/alice", new TabSessionStore(CreateContext).Load("local")!.Left[0].Path);

        var store = new BookmarkStore(CreateContext);
        store.Save("local", [new SavedBookmark("Alice", "/home/alice")]);
        Assert.Equal([new SavedBookmark("Alice", "/home/alice")], store.Load("local"));
    }

    [Fact]
    public void BookmarkStore_IsolatesBookmarksPerServerKey()
    {
        var store = new BookmarkStore(CreateContext);

        store.Save(ServerScopeKey.Local, [new SavedBookmark("Work", @"C:\Work")]);
        store.Save("ssh://neo@devbox:22", [new SavedBookmark("Logs", "/var/log")]);

        Assert.Equal([new SavedBookmark("Work", @"C:\Work")], store.Load(ServerScopeKey.Local));
        Assert.Equal([new SavedBookmark("Logs", "/var/log")], store.Load("ssh://neo@devbox:22"));
        Assert.Empty(store.Load(ServerScopeKey.Mock));
    }

    [Fact]
    public void BookmarksViewModel_SupportsToggleFilterRenameReorderDeleteAndNewTab()
    {
        var settings = CreateSettingsService();
        var provider = CreateTreeProvider();
        using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);

        vm.Left.SetListing("/alpha", []);
        vm.Left.ToggleBookmark();
        Assert.True(vm.Left.IsCurrentPathBookmarked);
        Assert.Equal("★", vm.Left.BookmarkStarGlyph);

        vm.Left.SetListing("/projects/web", []);
        vm.Left.ToggleBookmark();
        Assert.True(vm.Left.IsCurrentPathBookmarked);

        vm.Bookmarks.Open(vm.Left);
        Assert.True(vm.Bookmarks.IsOpen);
        Assert.Equal(2, vm.Bookmarks.FilteredItems.Count);
        Assert.Equal("alpha", vm.Bookmarks.FilteredItems[0].Name);
        Assert.Equal("web", vm.Bookmarks.FilteredItems[1].Name);

        // Move second item up and rename it.
        vm.Bookmarks.MoveUp(vm.Bookmarks.FilteredItems[1]);
        Assert.Equal(new[] { "web", "alpha" }, vm.Bookmarks.FilteredItems.Select(b => b.Name).ToArray());

        vm.Bookmarks.BeginRename(vm.Bookmarks.FilteredItems[0]);
        Assert.True(vm.Bookmarks.IsRenaming);
        vm.Bookmarks.RenameText = "Frontend App";
        vm.Bookmarks.CommitRename();
        Assert.False(vm.Bookmarks.IsRenaming);
        Assert.Equal("Frontend App", vm.Bookmarks.FilteredItems[0].Name);

        // Reload from DB confirms persistence of order and rename.
        var persisted = new BookmarkStore(settings.DbContextFactory).Load(ServerScopeKey.Local);
        Assert.Equal(new[]
        {
            new SavedBookmark("Frontend App", "/projects/web"),
            new SavedBookmark("alpha", "/alpha"),
        }, persisted);

        // Filter & run in new tab.
        vm.Bookmarks.Query = "alpha";
        var only = Assert.Single(vm.Bookmarks.FilteredItems);
        Assert.Equal("alpha", only.Name);
        Assert.True(vm.Bookmarks.RunSelected(openInNewTab: true));
        Assert.False(vm.Bookmarks.IsOpen);
        Assert.Equal(2, vm.Left.Tabs.Count);
        Assert.Equal("/alpha", vm.Left.Tabs[1].Path);

        // Delete remaining bookmark.
        vm.Bookmarks.Open(vm.Left);
        vm.Bookmarks.Query = string.Empty;
        vm.Bookmarks.Delete(vm.Bookmarks.FilteredItems.Single(b => b.Name == "Frontend App"));
        Assert.Single(vm.Bookmarks.FilteredItems);
    }

    [Fact]
    public void CtrlShiftD_AndCtrlD_ToggleStar_OpenOverlay_AndRestoreFocusOnClose()
    {
        var settings = CreateSettingsService();
        var provider = CreateTreeProvider();
        var (bookmarkedAfterToggle, opened, jumpedPath, focusedAfterEnter, focusedAfterEscape) =
            _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);
                var view = new MainView { DataContext = vm, Width = 1000, Height = 560 };
                view.Show();

                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && vm.Left.CurrentPath == "/foo/bar");
                var leftList = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
                    .GetVisualDescendants().OfType<CustomFilesView>().Single();
                leftList.Focus();
                Dispatcher.UIThread.RunJobs();

                // Navigate to /projects/web and bookmark via Ctrl/Cmd+Shift+D.
                vm.Left.NavigateToPath("/projects/web");
                WaitUntil(() => vm.Left.CurrentPath == "/projects/web" && !vm.Left.IsLoading);

                view.KeyPress(Key.D, HeadlessAvaloniaFixture.CommandRawModifier | RawInputModifiers.Shift,
                    PhysicalKey.D, null);
                Dispatcher.UIThread.RunJobs();
                var starred = vm.Left.IsCurrentPathBookmarked;

                // Move back to /foo/bar, open bookmarks overlay via Ctrl/Cmd+D, press Enter -> jumps back to /projects/web.
                vm.Left.NavigateToPath("/foo/bar");
                WaitUntil(() => vm.Left.CurrentPath == "/foo/bar" && !vm.Left.IsLoading);

                view.KeyPress(Key.D, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.D, null);
                Dispatcher.UIThread.RunJobs();
                var isOpen = vm.Bookmarks.IsOpen;

                var overlay = view.GetVisualDescendants().OfType<BookmarksOverlayView>().Single();
                var filterBox = overlay.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "FilterBox");
                filterBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    Source = filterBox,
                });
                WaitUntil(() => !vm.Bookmarks.IsOpen && vm.Left.CurrentPath == "/projects/web" && !vm.Left.IsLoading);
                Dispatcher.UIThread.RunJobs();
                var pathAfter = vm.Left.CurrentPath;
                var focusAfterEnter = leftList.IsFocused;

                // Open again and press Escape -> closes and restores focus to file list.
                view.KeyPress(Key.D, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.D, null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(vm.Bookmarks.IsOpen);

                filterBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    Source = filterBox,
                });
                Dispatcher.UIThread.RunJobs();
                var focusAfterEsc = leftList.IsFocused;

                view.Close();
                return (starred, isOpen, pathAfter, focusAfterEnter, focusAfterEsc);
            });

        Assert.True(bookmarkedAfterToggle);
        Assert.True(opened);
        Assert.Equal("/projects/web", jumpedPath);
        Assert.True(focusedAfterEnter);
        Assert.True(focusedAfterEscape);
    }

    [Fact]
    public void BookmarkStore_SavedSearch_RoundTripsKindAndSerializedSearchJson()
    {
        var payload1 = new SavedSearchPayload("/workspace", "*.cs", IsContentMode: false, IsGrouped: true);
        var payload2 = new SavedSearchPayload("/workspace", "TODO", IsContentMode: true, IsGrouped: false);
        var json1 = BookmarkStore.SerializeSearchPayload(payload1);
        var json2 = BookmarkStore.SerializeSearchPayload(payload2);

        Assert.True(BookmarkStore.TryDeserializeSearchPayload(json1, out var parsed1));
        Assert.Equal(payload1, parsed1);
        Assert.Equal(payload2, BookmarkStore.DeserializeSearchPayload(json2));
        Assert.False(BookmarkStore.TryDeserializeSearchPayload("not-json", out _));
        Assert.Null(BookmarkStore.DeserializeSearchPayload("  "));

        var store = new BookmarkStore(CreateContext);
        SavedBookmark[] expected =
        [
            new("Workspace Folder", "/workspace", BookmarkKind.Directory, null),
            new("C# Files", "/workspace", BookmarkKind.SavedSearch, json1),
            new("TODO Matches", "/workspace", BookmarkKind.SavedSearch, json2),
        ];

        store.Save(ServerScopeKey.Local, expected);

        var reloaded = new BookmarkStore(CreateContext).Load(ServerScopeKey.Local);
        Assert.Equal(expected, reloaded);
        Assert.Empty(new BookmarkStore(CreateContext).Load("ssh://other@host:22"));
    }

    [Fact]
    public void BookmarksViewModel_SavedSearchesSharingRootPath_RenameReorderDeleteAndToggleByIdentity()
    {
        var settings = CreateSettingsService();
        var provider = CreateSearchWorkspaceProvider(out var tempYaml);
        try
        {
            var specA = new PaneSearchSpec("/workspace", "*.cs", IsContentMode: false, IsGrouped: true);
            var specB = new PaneSearchSpec("/workspace", "TODO", IsContentMode: true, IsGrouped: false);

            _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

                // Bookmark a directory and two distinct saved searches all sharing /workspace.
                Assert.True(vm.Bookmarks.ToggleBookmark("/workspace"));
                Assert.True(vm.Bookmarks.ToggleSavedSearchBookmark(specA, "C# Files"));
                Assert.True(vm.Bookmarks.ToggleSavedSearchBookmark(specB, "TODO Search"));

                Assert.True(vm.Bookmarks.IsBookmarked("/workspace"));
                Assert.True(vm.Bookmarks.IsSearchBookmarked(specA));
                Assert.True(vm.Bookmarks.IsSearchBookmarked(specB));
                Assert.False(vm.Bookmarks.IsSearchBookmarked(new PaneSearchSpec("/workspace", "*.md", false, true)));

                vm.Bookmarks.Open(vm.Left);
                Assert.Equal(3, vm.Bookmarks.FilteredItems.Count);

                var dirItem = vm.Bookmarks.FilteredItems[0];
                var searchItemA = vm.Bookmarks.FilteredItems[1];
                var searchItemB = vm.Bookmarks.FilteredItems[2];

                Assert.False(dirItem.IsSavedSearch);
                Assert.Equal(BookmarkKind.Directory, dirItem.Kind);
                Assert.True(searchItemA.IsSavedSearch);
                Assert.Equal(BookmarkKind.SavedSearch, searchItemA.Kind);
                Assert.NotNull(searchItemA.SerializedSearchJson);
                Assert.Contains("*.cs", searchItemA.Subtitle, StringComparison.Ordinal);
                Assert.True(searchItemB.IsSavedSearch);
                Assert.Contains("TODO", searchItemB.Subtitle, StringComparison.Ordinal);

                // Rename search B specifically (must not rename dirItem or search A despite identical Path).
                vm.Bookmarks.BeginRename(searchItemB);
                vm.Bookmarks.RenameText = "Pinned TODOs";
                vm.Bookmarks.CommitRename();
                Assert.Equal(["Workspace", "C# Files", "Pinned TODOs"],
                    vm.Bookmarks.FilteredItems.Select(i => i.Name).ToArray(),
                    comparer: StringComparer.OrdinalIgnoreCase);

                // Move search B up before search A.
                vm.Bookmarks.MoveUp(vm.Bookmarks.FilteredItems[2]);
                Assert.Equal(["Workspace", "Pinned TODOs", "C# Files"],
                    vm.Bookmarks.FilteredItems.Select(i => i.Name).ToArray(),
                    comparer: StringComparer.OrdinalIgnoreCase);

                // Delete search A by identity: directory and search B stay intact.
                vm.Bookmarks.Delete(vm.Bookmarks.FilteredItems[2]);
                Assert.Equal(2, vm.Bookmarks.FilteredItems.Count);
                Assert.True(vm.Bookmarks.IsBookmarked("/workspace"));
                Assert.False(vm.Bookmarks.IsSearchBookmarked(specA));
                Assert.True(vm.Bookmarks.IsSearchBookmarked(specB));

                // Toggling specB off unbookmarks it cleanly.
                Assert.False(vm.Bookmarks.ToggleSavedSearchBookmark(specB));
                Assert.False(vm.Bookmarks.IsSearchBookmarked(specB));
                Assert.True(vm.Bookmarks.IsBookmarked("/workspace"));

                return true;
            });
        }
        finally
        {
            try { File.Delete(tempYaml); } catch (IOException) { }
        }
    }

    [Fact]
    public void BookmarksViewModel_ActivatingSavedSearch_ExecutesInlineSearchAndTracksCurrentSearchBookmark()
    {
        var settings = CreateSettingsService();
        var provider = CreateSearchWorkspaceProvider(out var tempYaml);
        try
        {
            var specA = new PaneSearchSpec("/workspace", "*.cs", IsContentMode: false, IsGrouped: true);
            var specB = new PaneSearchSpec("/workspace", "NEEDLE", IsContentMode: true, IsGrouped: true);

            _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

                vm.Left.NavigateToPath("/workspace");
                WaitUntil(() => vm.Left.CurrentPath == "/workspace" && !vm.Left.IsLoading);

                var searchTask = vm.Left.StartInlineSearchAsync(specA);
                WaitUntil(() => searchTask.IsCompleted && !vm.Left.SearchContext.IsSearching);
                searchTask.GetAwaiter().GetResult();

                // In InlineSearch mode, AddOrRemoveCurrent & ToggleBookmark manage the active Saved Search.
                Assert.False(vm.Left.IsCurrentPathBookmarked);
                vm.Bookmarks.Open(vm.Left);
                vm.Bookmarks.AddOrRemoveCurrent();
                Assert.True(vm.Bookmarks.IsSearchBookmarked(specA));
                Assert.True(vm.Left.IsCurrentPathBookmarked);
                vm.Bookmarks.Close();

                // Unbookmark via PaneViewModel.ToggleBookmark() then re-add both specA and specB.
                vm.Left.ToggleBookmark();
                Assert.False(vm.Bookmarks.IsSearchBookmarked(specA));
                Assert.False(vm.Left.IsCurrentPathBookmarked);

                vm.Bookmarks.ToggleSavedSearchBookmark(specA, "Find C#");
                vm.Bookmarks.ToggleSavedSearchBookmark(specB, "Find NEEDLE");

                // Navigate to /other directory and activate specA in current tab.
                vm.Left.NavigateToPath("/other");
                WaitUntil(() => vm.Left.ListingMode == PaneListingMode.Directory
                               && vm.Left.CurrentPath == "/other"
                               && !vm.Left.IsLoading);

                vm.Bookmarks.Open(vm.Left);
                vm.Bookmarks.SelectedIndex = 0;
                Assert.True(vm.Bookmarks.RunSelected(openInNewTab: false));
                WaitUntil(() => vm.Left.ListingMode == PaneListingMode.InlineSearch
                               && !vm.Left.SearchContext.IsSearching
                               && vm.Left.Files.Count >= 1);

                Assert.Equal(specA, vm.Left.SearchContext.ActiveSpec);
                Assert.Contains(vm.Left.Files, f => f.FullPath == "/workspace/src/Program.cs");

                // Activate specB in a new tab (Shift+Enter / openInNewTab: true).
                vm.Bookmarks.Open(vm.Left);
                vm.Bookmarks.SelectedIndex = 1;
                Assert.True(vm.Bookmarks.RunSelected(openInNewTab: true));
                WaitUntil(() => vm.Left.Tabs.Count == 2
                               && vm.Left.ListingMode == PaneListingMode.InlineSearch
                               && !vm.Left.SearchContext.IsSearching
                               && vm.Left.SearchContext.ActiveSpec == specB);

                Assert.Contains(vm.Left.Files, f => f is SearchResultFileViewModel sr && sr.HitCount > 0);
                Assert.Contains(vm.Left.Files, f => f is SearchMatchLineFileViewModel);
                return true;
            });
        }
        finally
        {
            try { File.Delete(tempYaml); } catch (IOException) { }
        }
    }

    [Fact]
    public void BookmarksOverlayView_RendersMagnifyingGlassWithFontAwesomeFont_ForSavedSearchOnly()
    {
        var settings = CreateSettingsService();
        var provider = CreateTreeProvider();

        var (dirStarVisible, dirGlassVisible, searchStarVisible, searchGlassVisible, glassFontFamily) =
            _avalonia.OnUiThread(() =>
            {
                using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), settings, null, ServerScopeKey.Local);
                var view = new MainView { DataContext = vm, Width = 1000, Height = 560 };
                view.Show();
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

                vm.Bookmarks.ToggleBookmark("/alpha");
                vm.Bookmarks.ToggleSavedSearchBookmark(new PaneSearchSpec("/alpha", "*.cs", false, true), "Search C#");
                vm.Bookmarks.Open(vm.Left);
                Dispatcher.UIThread.RunJobs();

                var overlay = view.GetVisualDescendants().OfType<BookmarksOverlayView>().Single();
                var listBox = overlay.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "BookmarksList");
                listBox.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var containers = listBox.GetVisualDescendants().OfType<ListBoxItem>().OrderBy(c => c.Bounds.Y).ToList();
                Assert.Equal(2, containers.Count);

                var dirTexts = containers[0].GetVisualDescendants().OfType<TextBlock>().ToList();
                var searchTexts = containers[1].GetVisualDescendants().OfType<TextBlock>().ToList();

                var dirStar = dirTexts.First(t => t.Text == "★");
                var dirGlass = dirTexts.FirstOrDefault(t => t.Text == UiIcons.MagnifyingGlass);
                var searchStar = searchTexts.FirstOrDefault(t => t.Text == "★");
                var searchGlass = searchTexts.First(t => t.Text == UiIcons.MagnifyingGlass);

                var seen = (
                    dirStarVisible: dirStar.IsVisible,
                    dirGlassVisible: dirGlass?.IsVisible ?? false,
                    searchStarVisible: searchStar?.IsVisible ?? false,
                    searchGlassVisible: searchGlass.IsVisible,
                    glassFontFamily: searchGlass.FontFamily.ToString());

                view.Close();
                return seen;
            });

        Assert.True(dirStarVisible);
        Assert.False(dirGlassVisible);
        Assert.False(searchStarVisible);
        Assert.True(searchGlassVisible);
        Assert.Contains("Font Awesome", glassFontFamily, StringComparison.OrdinalIgnoreCase);
    }

    private static InMemoryFileProvider CreateSearchWorkspaceProvider(out string tempYaml)
    {
        tempYaml = Path.Combine(Path.GetTempPath(), $"CrabCommander.BookmarksSearch.{Guid.NewGuid():N}.yaml");
        File.WriteAllText(tempYaml, """
            - Name: workspace
              IsDirectory: true
              Children:
                - Name: src
                  IsDirectory: true
                  Children:
                    - Name: Program.cs
                      IsDirectory: false
                      Size: 40
                    - Name: Notes.md
                      IsDirectory: false
                      Size: 20
            - Name: other
              IsDirectory: true
            """);

        var provider = new InMemoryFileProvider(tempYaml);
        if (provider.TryGetNode("/workspace/src/Program.cs", out var csNode) && csNode is not null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("// NEEDLE in Program.cs\nclass Program {}\n");
            csNode.BackingBytes = bytes;
            csNode.Size = bytes.LongLength;
        }

        if (provider.TryGetNode("/workspace/src/Notes.md", out var mdNode) && mdNode is not null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("# Notes\n");
            mdNode.BackingBytes = bytes;
            mdNode.Size = bytes.LongLength;
        }

        return provider;
    }

    private static FakeFileProvider CreateTreeProvider()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        FileOrDirectory Dir(string path, string name) => new()
        {
            Name = name,
            FullPath = path,
            LastWriteTime = now,
            Directory = new CrabCommander.Directory(),
        };

        return new TreeProvider(new Dictionary<string, List<FileOrDirectory>>(StringComparer.Ordinal)
        {
            ["/foo/bar"] = [Dir("/alpha", "alpha")],
            ["/alpha"] = [],
            ["/projects/web"] = [],
        });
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

    private sealed class TreeProvider(IReadOnlyDictionary<string, List<FileOrDirectory>> map) : FakeFileProvider([])
    {
        public override Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) =>
            Task.FromResult<IEnumerable<FileOrDirectory>>(
                map.TryGetValue(fullPath, out var list) ? list : []);
    }
}
