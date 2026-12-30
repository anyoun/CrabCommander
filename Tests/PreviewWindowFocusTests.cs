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
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Preview;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Regression tests verifying that opening the floating F3 <see cref="PreviewWindow"/>
/// activates the window and moves keyboard focus into its <see cref="PreviewContentControl"/>,
/// including when launched from the Command Palette.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class PreviewWindowFocusTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public PreviewWindowFocusTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
    }

    private static FakeFileProvider CreateDirectoryOnlyProvider()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        return new FakeFileProvider([
            new FileOrDirectory { Name = "alpha", FullPath = "/alpha", LastWriteTime = now, Directory = new CrabCommander.Directory() },
        ]);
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

    [Fact]
    public void OpeningPreviewWindow_ActivatesAndFocusesViewerAndClosesOnEscape()
    {
        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                CreateDirectoryOnlyProvider(),
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };

            try
            {
                view.Show();
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading
                    && vm.Left.Files.Count > 0 && vm.Right.Files.Count > 0);

                vm.Preview.ToggleFloatingPreview();

                WaitUntil(() => view.ActivePreviewWindow is { IsVisible: true, IsActive: true }
                    && view.ActivePreviewWindow.FocusManager?.GetFocusedElement() is PreviewContentControl);

                var previewWindow = view.ActivePreviewWindow!;
                Assert.True(previewWindow.ShowActivated);
                Assert.True(previewWindow.IsVisible);
                Assert.True(previewWindow.IsActive);

                var focused = previewWindow.FocusManager?.GetFocusedElement();
                Assert.IsType<PreviewContentControl>(focused);
                Assert.Same(previewWindow, TopLevel.GetTopLevel((Visual)focused!));

                previewWindow.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                WaitUntil(() => !vm.Preview.IsFloatingPreviewOpen && view.ActivePreviewWindow is null);
                return true;
            }
            finally
            {
                view.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void OpeningPreviewWindowFromCommandPalette_KeepsFocusOnViewerWindow()
    {
        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                CreateDirectoryOnlyProvider(),
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };

            try
            {
                view.Show();
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading
                    && vm.Left.Files.Count > 0 && vm.Right.Files.Count > 0);

                vm.Palette.Open();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
                vm.Palette.Query = "View file";
                Dispatcher.UIThread.RunJobs();

                Assert.NotNull(vm.Palette.SelectedItem);
                Assert.Equal(CommandIds.ViewFile, vm.Palette.SelectedItem!.Command.Id);

                Assert.True(vm.Palette.RunSelected());
                WaitUntil(() => !vm.Palette.IsOpen
                    && view.ActivePreviewWindow is { IsVisible: true, IsActive: true }
                    && view.ActivePreviewWindow.FocusManager?.GetFocusedElement() is not null);

                // Drain Input priority callbacks so post-Close palette RestoreFocus settles too.
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Input);

                var previewWindow = view.ActivePreviewWindow!;
                Assert.True(previewWindow.IsVisible);
                Assert.True(previewWindow.IsActive);
                var focused = previewWindow.FocusManager?.GetFocusedElement() as Visual;
                Assert.NotNull(focused);
                Assert.Same(previewWindow, TopLevel.GetTopLevel(focused!));
                return true;
            }
            finally
            {
                view.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void OpeningPreviewWindow_ClosesOnPlatformCloseWindowShortcut()
    {
        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                CreateDirectoryOnlyProvider(),
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };

            try
            {
                view.Show();
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading
                    && vm.Left.Files.Count > 0 && vm.Right.Files.Count > 0);

                vm.Preview.ToggleFloatingPreview();

                WaitUntil(() => view.ActivePreviewWindow is { IsVisible: true, IsActive: true }
                    && view.ActivePreviewWindow.FocusManager?.GetFocusedElement() is PreviewContentControl);

                var previewWindow = view.ActivePreviewWindow!;
                previewWindow.KeyPress(Key.W, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.W, "w");
                WaitUntil(() => !vm.Preview.IsFloatingPreviewOpen && view.ActivePreviewWindow is null);
                return true;
            }
            finally
            {
                view.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void PreviewWindow_FindShortcutOpensFindBar_AndF3DoesNotCloseWhenNoMatches()
    {
        var samplePath = Path.Combine(AppContext.BaseDirectory, "SampleMedia", "sample_code.cs");
        var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        var provider = new FakeFileProvider([
            new FileOrDirectory
            {
                Name = "sample_code.cs",
                FullPath = samplePath,
                LastWriteTime = now,
                File = new PlainFile { SizeBytes = new FileInfo(samplePath).Length },
            },
        ]);

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                provider,
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local,
                previewSandboxLauncher: new UnsandboxedProcessLauncher());
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };

            try
            {
                view.Show();
                WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading
                    && vm.Left.Files.Count > 0 && vm.Right.Files.Count > 0);

                vm.Left.CursorItem = vm.Left.Files.First(f => f.Name == "sample_code.cs");
                vm.Preview.ToggleFloatingPreview();

                WaitUntil(() => view.ActivePreviewWindow is { IsVisible: true, IsActive: true }
                    && vm.Preview.ViewModel.IsTextMode);

                var previewWindow = view.ActivePreviewWindow!;
                previewWindow.KeyPress(Key.F, HeadlessAvaloniaFixture.CommandRawModifier, PhysicalKey.F, "f");
                WaitUntil(() => vm.Preview.ViewModel.IsFindBarOpen);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Input);

                vm.Preview.ViewModel.SearchQuery = "nonexistent_needle_xyz";
                Assert.Equal(0, vm.Preview.ViewModel.SearchMatchCount);

                // F3 while Find bar is open with 0 matches must NOT close PreviewWindow.
                previewWindow.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Input);
                Assert.True(vm.Preview.IsFloatingPreviewOpen);
                Assert.NotNull(view.ActivePreviewWindow);

                // With multiple matches ("Greet" matches Greeter + Greet), F3 steps forward and Shift+F3 steps backward without closing.
                vm.Preview.ViewModel.SearchQuery = "Greet";
                Assert.True(vm.Preview.ViewModel.SearchMatchCount >= 2);
                Assert.Equal(0, vm.Preview.ViewModel.SearchCurrentIndex);

                previewWindow.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Input);
                Assert.Equal(1, vm.Preview.ViewModel.SearchCurrentIndex);
                Assert.True(vm.Preview.IsFloatingPreviewOpen);

                previewWindow.KeyPress(Key.F3, RawInputModifiers.Shift, PhysicalKey.F3, null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Input);
                Assert.Equal(0, vm.Preview.ViewModel.SearchCurrentIndex);
                Assert.True(vm.Preview.IsFloatingPreviewOpen);

                // Escape while Find bar is open closes Find bar without closing PreviewWindow.
                previewWindow.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Input);
                Assert.False(vm.Preview.ViewModel.IsFindBarOpen);
                Assert.True(vm.Preview.IsFloatingPreviewOpen);
                Assert.NotNull(view.ActivePreviewWindow);

                // Once Find bar is closed, F3 closes PreviewWindow as expected.
                previewWindow.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
                WaitUntil(() => !vm.Preview.IsFloatingPreviewOpen && view.ActivePreviewWindow is null);
                return true;
            }
            finally
            {
                view.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void PreviewContentControl_PdfTextSelectionOverlay_MatchesImageBoundsAndPersistsZoomAcrossPages()
    {
        var pdfPath = Path.Combine(AppContext.BaseDirectory, "SampleMedia", "pdf_rotated_cropbox.pdf");
        var pdfVm = new FileViewModel(new FileOrDirectory
        {
            Name = "pdf_rotated_cropbox.pdf",
            FullPath = pdfPath,
            LastWriteTime = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc)),
            File = new PlainFile { SizeBytes = new FileInfo(pdfPath).Length },
        });

        _avalonia.OnUiThread(() =>
        {
            using var vm = new MainViewModel(
                new FakeFileProvider([]),
                Disposable.Empty,
                new DialogService(),
                settingsService: null,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local,
                previewSandboxLauncher: new UnsandboxedProcessLauncher());
            var control = new PreviewContentControl { DataContext = vm.Preview.ViewModel };
            var window = new Window
            {
                Width = 820,
                Height = 620,
                Content = control,
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var loadTask = vm.Preview.LoadItemAsync(pdfVm);
                WaitUntil(() => loadTask.IsCompleted && vm.Preview.ViewModel.IsPdfMode && !vm.Preview.ViewModel.IsLoading);
                loadTask.GetAwaiter().GetResult();

                var overlay = control.FindControl<PdfTextSelectionOverlay>("PdfOverlay");
                Assert.NotNull(overlay);
                var grid = Assert.IsType<Grid>(overlay!.Parent);
                var pdfImage = Assert.Single(grid.Children.OfType<Image>());

                WaitUntil(() => overlay.Bounds.Width > 0 && overlay.Bounds.Height > 0
                    && pdfImage.Bounds.Width > 0 && pdfImage.Bounds.Height > 0);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

                // Page 1 is rotated landscape, Fit mode, overlay bounds match Image bounds.
                Assert.True(vm.Preview.ViewModel.IsFitToWindow);
                Assert.True(overlay.Bounds.Width > overlay.Bounds.Height, $"Expected landscape page 1, got {overlay.Bounds.Width}x{overlay.Bounds.Height}");
                Assert.InRange(Math.Abs(overlay.Bounds.Width - pdfImage.Bounds.Width), 0, 0.5);
                Assert.InRange(Math.Abs(overlay.Bounds.Height - pdfImage.Bounds.Height), 0, 0.5);

                var selected = overlay.SelectRunsInNormalizedRect(0f, 0f, 1f, 1f);
                Assert.Contains("Rotated CropBox Page One", selected);

                // Zoom in -> IsFitToWindow becomes false, overlay still matches Image bounds.
                vm.Preview.ViewModel.ZoomInCommand.Execute(null);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                Assert.False(vm.Preview.ViewModel.IsFitToWindow);
                var zoomedFactor = vm.Preview.ViewModel.ZoomFactor;
                Assert.InRange(Math.Abs(overlay.Bounds.Width - pdfImage.Bounds.Width), 0, 0.5);
                Assert.InRange(Math.Abs(overlay.Bounds.Height - pdfImage.Bounds.Height), 0, 0.5);

                // PageDown -> Page 2 is portrait, zoom state persists across pages, overlay matches Image bounds.
                vm.Preview.ViewModel.NextPdfPageCommand.Execute(null);
                WaitUntil(() => vm.Preview.ViewModel.PdfPageIndex == 1);
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);

                Assert.False(vm.Preview.ViewModel.IsFitToWindow);
                Assert.Equal(zoomedFactor, vm.Preview.ViewModel.ZoomFactor);
                Assert.True(overlay.Bounds.Height > overlay.Bounds.Width, $"Expected portrait page 2, got {overlay.Bounds.Width}x{overlay.Bounds.Height}");
                Assert.InRange(Math.Abs(overlay.Bounds.Width - pdfImage.Bounds.Width), 0, 0.5);
                Assert.InRange(Math.Abs(overlay.Bounds.Height - pdfImage.Bounds.Height), 0, 0.5);
                return true;
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
