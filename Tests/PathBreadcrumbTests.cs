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
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.UI.Services;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;
using static CrabCommander.Tests.PathBarTestHelpers;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class PathBreadcrumbTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;

    public PathBreadcrumbTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.Breadcrumbs.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Parse_UnixAndWindowsAndUncPaths_ProducesExpectedSegments()
    {
        Assert.Empty(PathBreadcrumbParser.Parse(null));
        Assert.Empty(PathBreadcrumbParser.Parse("   "));

        var unix = PathBreadcrumbParser.Parse("/home/alex/projects");
        Assert.Equal(4, unix.Count);
        Assert.Equal(new BreadcrumbSegment("/", "/", false), unix[0]);
        Assert.Equal(new BreadcrumbSegment("home", "/home", false), unix[1]);
        Assert.Equal(new BreadcrumbSegment("alex", "/home/alex", false), unix[2]);
        Assert.Equal(new BreadcrumbSegment("projects", "/home/alex/projects", true), unix[3]);

        var win = PathBreadcrumbParser.Parse(@"C:\Users\Alex\Docs");
        Assert.Equal(4, win.Count);
        Assert.Equal(new BreadcrumbSegment(@"C:\", @"C:\", false), win[0]);
        Assert.Equal(new BreadcrumbSegment("Users", @"C:\Users", false), win[1]);
        Assert.Equal(new BreadcrumbSegment("Alex", @"C:\Users\Alex", false), win[2]);
        Assert.Equal(new BreadcrumbSegment("Docs", @"C:\Users\Alex\Docs", true), win[3]);

        var unc = PathBreadcrumbParser.Parse(@"\\fileserver\share\team\docs");
        Assert.Equal(3, unc.Count);
        Assert.Equal(new BreadcrumbSegment(@"\\fileserver\share", @"\\fileserver\share", false), unc[0]);
        Assert.Equal(new BreadcrumbSegment("team", @"\\fileserver\share\team", false), unc[1]);
        Assert.Equal(new BreadcrumbSegment("docs", @"\\fileserver\share\team\docs", true), unc[2]);
    }

    [Fact]
    public void Parse_MacMountedVolumesAndLinuxMounts_AlwaysStartWithSlashRoot()
    {
        var macVol = PathBreadcrumbParser.Parse("/Volumes/foo/Media/2026");
        Assert.Equal(5, macVol.Count);
        Assert.Equal(new BreadcrumbSegment("/", "/", false), macVol[0]);
        Assert.Equal(new BreadcrumbSegment("Volumes", "/Volumes", false), macVol[1]);
        Assert.Equal(new BreadcrumbSegment("foo", "/Volumes/foo", false), macVol[2]);
        Assert.Equal(new BreadcrumbSegment("Media", "/Volumes/foo/Media", false), macVol[3]);
        Assert.Equal(new BreadcrumbSegment("2026", "/Volumes/foo/Media/2026", true), macVol[4]);

        var linuxMount = PathBreadcrumbParser.Parse("/mnt/data/backups");
        Assert.Equal(4, linuxMount.Count);
        Assert.Equal(new BreadcrumbSegment("/", "/", false), linuxMount[0]);
        Assert.Equal(new BreadcrumbSegment("mnt", "/mnt", false), linuxMount[1]);
        Assert.Equal(new BreadcrumbSegment("data", "/mnt/data", false), linuxMount[2]);
        Assert.Equal(new BreadcrumbSegment("backups", "/mnt/data/backups", true), linuxMount[3]);

        var winDocs = PathBreadcrumbParser.Parse(@"D:\Projects\App");
        Assert.Equal(3, winDocs.Count);
        Assert.Equal(new BreadcrumbSegment(@"D:\", @"D:\", false), winDocs[0]);
        Assert.Equal(new BreadcrumbSegment("Projects", @"D:\Projects", false), winDocs[1]);
        Assert.Equal(new BreadcrumbSegment("App", @"D:\Projects\App", true), winDocs[2]);

        var bareWinDrive = PathBreadcrumbParser.Parse("C:");
        Assert.Single(bareWinDrive);
        Assert.Equal(new BreadcrumbSegment(@"C:\", @"C:\", true), bareWinDrive[0]);
    }

    [Fact]
    public void ComputeOverflow_TruncatesLeftSideAndKeepsCurrentSegment()
    {
        var widths = new double[] { 24, 60, 70, 80, 90 };

        var fits = PathBreadcrumbParser.ComputeOverflow(widths, availableWidth: 420, overflowButtonWidth: 28, separatorWidth: 11);
        Assert.False(fits.HasOverflow);
        Assert.Equal(0, fits.FirstVisibleIndex);

        var partial = PathBreadcrumbParser.ComputeOverflow(widths, availableWidth: 250, overflowButtonWidth: 28, separatorWidth: 11);
        Assert.True(partial.HasOverflow);
        Assert.True(partial.FirstVisibleIndex >= 1);
        Assert.True(partial.FirstVisibleIndex < widths.Length);

        var tiny = PathBreadcrumbParser.ComputeOverflow(widths, availableWidth: 40, overflowButtonWidth: 28, separatorWidth: 11);
        Assert.True(tiny.HasOverflow);
        Assert.Equal(widths.Length - 1, tiny.FirstVisibleIndex);
    }

    [Fact]
    public void BreadcrumbBar_RendersVectorChevronSeparators_AndNoLiteralEditTextButton()
    {
        var nested = System.IO.Directory.CreateDirectory(Path.Combine(_root, "alpha", "beta")).FullName;

        var check = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(nested);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1100, Height = 640 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var breadcrumbBar = leftPane.GetVisualDescendants().OfType<PathBreadcrumbBar>().Single();
            var segmentsPanel = breadcrumbBar.FindControl<StackPanel>("SegmentsPanel")!;
            var chevrons = segmentsPanel.Children.OfType<Viewbox>().ToList();
            var literalGtBlocks = segmentsPanel.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.Text == ">")
                .ToList();
            var literalEditButtons = breadcrumbBar.GetVisualDescendants().OfType<Button>()
                .Where(b => string.Equals(b.Content as string, "Edit", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var editIconButton = breadcrumbBar.FindControl<Button>("EditPathIconButton");

            view.Close();
            return (chevrons.Count, literalGtBlocks.Count, literalEditButtons.Count, hasEditIcon: editIconButton is not null);
        });

        Assert.True(check.Item1 >= 3);
        Assert.Equal(0, check.Item2);
        Assert.Equal(0, check.Item3);
        Assert.True(check.hasEditIcon);
    }

    [Fact]
    public void ClickingAncestorSegment_NavigatesToAncestor_AndEditIconEntersEditMode()
    {
        var level1 = System.IO.Directory.CreateDirectory(Path.Combine(_root, "workspace")).FullName;
        var level2 = System.IO.Directory.CreateDirectory(Path.Combine(level1, "repo")).FullName;

        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(level2);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 1100, Height = 640 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var breadcrumbBar = leftPane.GetVisualDescendants().OfType<PathBreadcrumbBar>().Single();
            var rootDriveIconText = breadcrumbBar.FindControl<TextBlock>("RootDriveIconText")!;
            Assert.Contains("Font Awesome", rootDriveIconText.FontFamily.Name, StringComparison.OrdinalIgnoreCase);

            var segmentsPanel = breadcrumbBar.FindControl<StackPanel>("SegmentsPanel")!;
            var workspaceButton = segmentsPanel.Children.OfType<Button>()
                .First(b => string.Equals((b.Content as TextBlock)?.Text ?? b.Content as string, "workspace", StringComparison.Ordinal));

            workspaceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => TransferPaths.IsSamePath(vm.Left.CurrentPath, level1) && !vm.Left.IsLoading);
            var navigatedPath = vm.Left.CurrentPath;
            var updatedSegmentNames = segmentsPanel.Children.OfType<Button>()
                .Select(b => (b.Content as TextBlock)?.Text ?? b.Content as string)
                .ToList();
            Assert.Contains("workspace", updatedSegmentNames);
            Assert.DoesNotContain("repo", updatedSegmentNames);

            var editButton = breadcrumbBar.FindControl<Button>("EditPathIconButton")!;
            editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var editingAfterClick = vm.Left.IsEditingPath;

            view.Close();
            return (navigatedPath, editingAfterClick);
        });

        Assert.True(TransferPaths.IsSamePath(result.navigatedPath, level1));
        Assert.True(result.editingAfterClick);
    }

    [Fact]
    public void DeepPath_ShowsOverflowDropdown_WithHiddenAncestors()
    {
        var deep = System.IO.Directory.CreateDirectory(
            Path.Combine(_root, "segment_one", "segment_two", "segment_three", "segment_four", "segment_five", "segment_six")).FullName;
        var expectedRoot = Path.GetPathRoot(deep) ?? "/";
        var expectedFirstHiddenSegment = _root
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .First(s => !s.EndsWith(':'));

        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(deep);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 760, Height = 520 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var breadcrumbBar = leftPane.GetVisualDescendants().OfType<PathBreadcrumbBar>().Single();
            var overflowButton = breadcrumbBar.FindControl<Button>("OverflowButton")!;
            var rootDriveSplitGroup = breadcrumbBar.FindControl<Border>("RootDriveSplitGroup")!;
            var rootDriveSegmentButton = breadcrumbBar.FindControl<Button>("RootDriveSegmentButton")!;
            var rootDrivePickerButton = breadcrumbBar.FindControl<Button>("RootDrivePickerButton")!;
            WaitUntil(() => overflowButton.IsVisible);

            // Option B split root navigates on segment click and opens DrivePicker on chevron click.
            var overflowVisible = overflowButton.IsVisible;
            var rootVisibleDuringOverflow = rootDriveSplitGroup.IsVisible && rootDriveSegmentButton.IsVisible && rootDrivePickerButton.IsVisible;

            overflowButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var menu = overflowButton.ContextMenu;
            var hiddenHeaders = menu?.ItemsSource?.OfType<MenuItem>().Select(m => m.Header as string).ToList() ?? [];

            menu?.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(overflowButton.ContextMenu);

            rootDrivePickerButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => vm.DrivePicker.IsOpen);
            var pickerOpened = vm.DrivePicker.IsOpen;
            vm.DrivePicker.Close();

            rootDriveSegmentButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitUntil(() => TransferPaths.IsSamePath(vm.Left.CurrentPath, expectedRoot) && !vm.Left.IsLoading);
            var navigatedToRoot = TransferPaths.IsSamePath(vm.Left.CurrentPath, expectedRoot);

            view.Close();
            return (overflowVisible, rootVisibleDuringOverflow, hiddenHeaders, pickerOpened, navigatedToRoot);
        });

        Assert.True(result.overflowVisible);
        Assert.True(result.rootVisibleDuringOverflow);
        Assert.NotEmpty(result.hiddenHeaders);
        Assert.Contains(expectedFirstHiddenSegment, result.hiddenHeaders);
        Assert.True(result.pickerOpened);
        Assert.True(result.navigatedToRoot);
    }

    [Fact]
    public void PasteAndGo_And_CopyCurrentPath_WorkWithClipboardService()
    {
        var child = System.IO.Directory.CreateDirectory(Path.Combine(_root, "pasted_target")).FullName;
        var clipboard = new RecordingFileClipboardService { TextToReturn = child };
        var provider = new CustomLocalProvider(_root);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                clipboardService: clipboard);
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading);

            var copyTask = vm.Left.CopyCurrentPathAsync();
            WaitUntil(() => copyTask.IsCompleted);
            copyTask.GetAwaiter().GetResult();
            Assert.Equal(_root, clipboard.LastText);

            var pasteTask = vm.Left.PasteAndGoAsync();
            WaitUntil(() => pasteTask.IsCompleted);
            pasteTask.GetAwaiter().GetResult();
            WaitUntil(() => TransferPaths.IsSamePath(vm.Left.CurrentPath, child) && !vm.Left.IsLoading);
            Assert.False(vm.Left.IsEditingPath);
            Assert.False(vm.Left.ShowStandaloneDriveButton);

            vm.Left.BeginEditPath();
            Assert.True(vm.Left.ShowStandaloneDriveButton);
            vm.Left.CancelEditPath();
            Assert.False(vm.Left.ShowStandaloneDriveButton);
            return true;
        });
    }

    [Fact]
    public void StandaloneDrivePickerButton_RemainsVisibleWhenCurrentPathIsEmpty()
    {
        var provider = new CustomLocalProvider(string.Empty);

        var (breadcrumbsCount, standaloneVisible, drivePickerVisible) = _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var driveBtn = leftPane.FindControl<Button>("DrivePickerButton")!;
            var result = (vm.Left.Breadcrumbs.Count, vm.Left.ShowStandaloneDriveButton, driveBtn.IsVisible);
            view.Close();
            return result;
        });

        Assert.Equal(0, breadcrumbsCount);
        Assert.True(standaloneVisible);
        Assert.True(drivePickerVisible);
    }

    private sealed class RecordingFileClipboardService : IFileClipboardService
    {
        public FileClipboardPayload? CurrentInAppPayload => null;
        public string? LastText { get; private set; }
        public string? TextToReturn { get; set; }
        public event EventHandler? Changed { add { } remove { } }

        public Task SetFilesAsync(System.Collections.Generic.IReadOnlyList<string> paths, TransferKind kind, string serverKey, bool writeToOsClipboard) =>
            Task.CompletedTask;

        public Task<FileClipboardPayload?> GetFilesAsync(string currentServerKey, bool readFromOsClipboard) =>
            Task.FromResult<FileClipboardPayload?>(null);

        public Task<bool> SetTextAsync(string text)
        {
            LastText = text;
            return Task.FromResult(true);
        }

        public Task<string?> GetTextAsync() => Task.FromResult(TextToReturn);

        public Task ClearFilesAsync() => Task.CompletedTask;
    }
}
