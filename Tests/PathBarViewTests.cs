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
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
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
using CrabCommander.UI.Commands;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;
using static CrabCommander.Tests.PathBarTestHelpers;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class PathBarViewTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;

    public PathBarViewTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.PathBarView.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static PaneView FindPane(MainView view, string name) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == name);

    private static CustomFilesView FindFilesView(PaneView pane) =>
        pane.GetVisualDescendants().OfType<CustomFilesView>().Single();

    private static Border FindPathDisplayBorder(PaneView pane) =>
        pane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PathDisplayBorder");

    private static TextBox FindPathTextBox(PaneView pane) =>
        pane.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "PathTextBox");

    private static Border FindErrorBanner(PaneView pane) =>
        pane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PaneErrorBanner");

    private static Point CenterInWindow(Visual control, Window window)
    {
        var topLeft = control.TranslatePoint(new Point(0, 0), window)
            ?? throw new InvalidOperationException("Control is not attached to window.");
        return new Point(topLeft.X + control.Bounds.Width / 2, topLeft.Y + control.Bounds.Height / 2);
    }

    private static RawInputModifiers CommandModifier =>
        CommandGestures.IsMacOs ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [Fact]
    public void CtrlOrCmdL_And_AltD_FocusPathBoxWithEntirePathSelected()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            var pathBox = FindPathTextBox(leftPane);

            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            // Ctrl/Cmd+L opens path box, focuses it, and selects all text.
            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && pathBox.IsFocused);
            var initialStart = pathBox.SelectionStart;
            var initialEnd = pathBox.SelectionEnd;
            var initialLen = pathBox.Text?.Length ?? 0;

            // Change text and collapse selection, then press Ctrl/Cmd+L again to verify re-select-all.
            pathBox.Text = "/tmp/edited";
            pathBox.SelectionStart = 2;
            pathBox.SelectionEnd = 2;
            pathBox.CaretIndex = 2;
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            Dispatcher.UIThread.RunJobs();
            var reselectStart = pathBox.SelectionStart;
            var reselectEnd = pathBox.SelectionEnd;
            var reselectLen = pathBox.Text?.Length ?? 0;

            // Escape cancels back to file list, then Alt+D enters edit mode with full selection.
            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            WaitUntil(() => !vm.Left.IsEditingPath && leftList.IsFocused);

            view.KeyPress(Key.D, RawInputModifiers.Alt, PhysicalKey.D, null);
            WaitUntil(() => vm.Left.IsEditingPath && pathBox.IsFocused);
            var altDStart = pathBox.SelectionStart;
            var altDEnd = pathBox.SelectionEnd;
            var altDLen = pathBox.Text?.Length ?? 0;

            view.Close();
            return (initialStart, initialEnd, initialLen, reselectStart, reselectEnd, reselectLen, altDStart, altDEnd, altDLen);
        });

        Assert.True(result.initialLen > 0);
        Assert.Equal(0, Math.Min(result.initialStart, result.initialEnd));
        Assert.Equal(result.initialLen, Math.Max(result.initialStart, result.initialEnd));

        Assert.Equal(0, Math.Min(result.reselectStart, result.reselectEnd));
        Assert.Equal(result.reselectLen, Math.Max(result.reselectStart, result.reselectEnd));

        Assert.Equal(0, Math.Min(result.altDStart, result.altDEnd));
        Assert.Equal(result.altDLen, Math.Max(result.altDStart, result.altDEnd));
    }

    [Fact]
    public void ClickingInactivePanePathBar_ActivatesPane_AndSelectsAll()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var rightPane = FindPane(view, "RightPane");
            FindFilesView(leftPane).Focus();
            Dispatcher.UIThread.RunJobs();

            var rightDisplay = FindPathDisplayBorder(rightPane);
            var rightEmptySpace = rightDisplay.GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.Name == "EmptySpaceTarget");
            var rightBox = FindPathTextBox(rightPane);
            var clickPoint = CenterInWindow(rightEmptySpace, view);
            view.MouseDown(clickPoint, MouseButton.Left);
            view.MouseUp(clickPoint, MouseButton.Left);

            WaitUntil(() => vm.Right.IsEditingPath && rightBox.IsFocused);
            var activeIsRight = ReferenceEquals(vm.ActivePane, vm.Right);
            var rightHasFocus = vm.Right.HasFocus;
            var leftHasFocus = vm.Left.HasFocus;
            var selStart = rightBox.SelectionStart;
            var selEnd = rightBox.SelectionEnd;
            var textLen = rightBox.Text?.Length ?? 0;

            view.Close();
            return (activeIsRight, rightHasFocus, leftHasFocus, selStart, selEnd, textLen);
        });

        Assert.True(result.activeIsRight);
        Assert.True(result.rightHasFocus);
        Assert.False(result.leftHasFocus);
        Assert.True(result.textLen > 0);
        Assert.Equal(0, Math.Min(result.selStart, result.selEnd));
        Assert.Equal(result.textLen, Math.Max(result.selStart, result.selEnd));
    }

    [Fact]
    public void EnterNavigatesAndFocusesList_LostFocusCancelsWithoutStealingFocus()
    {
        var childDir = System.IO.Directory.CreateDirectory(Path.Combine(_root, "child")).FullName;

        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var rightPane = FindPane(view, "RightPane");
            var leftList = FindFilesView(leftPane);
            var rightList = FindFilesView(rightPane);
            var leftBox = FindPathTextBox(leftPane);

            leftList.Focus();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);

            leftBox.Text = childDir;
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

            WaitUntil(() => !vm.Left.IsEditingPath && vm.Left.CurrentPath == childDir && leftList.IsFocused);
            var afterEnterPath = vm.Left.CurrentPath;
            var afterEnterEditing = vm.Left.IsEditingPath;
            var afterEnterListFocused = leftList.IsFocused;

            // Open path box again, type unsubmitted text, then click the right pane file list.
            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);
            leftBox.Text = "/should/be/discarded";
            Dispatcher.UIThread.RunJobs();

            var rightClick = CenterInWindow(rightList, view);
            view.MouseDown(rightClick, MouseButton.Left);
            view.MouseUp(rightClick, MouseButton.Left);

            WaitUntil(() => !vm.Left.IsEditingPath && rightList.IsFocused);
            var afterBlurPath = vm.Left.CurrentPath;
            var afterBlurEditable = vm.Left.EditablePathText;
            var rightListFocused = rightList.IsFocused;
            var leftListFocused = leftList.IsFocused;

            view.Close();
            return (afterEnterPath, afterEnterEditing, afterEnterListFocused, afterBlurPath, afterBlurEditable, rightListFocused, leftListFocused);
        });

        Assert.Equal(childDir, result.afterEnterPath);
        Assert.False(result.afterEnterEditing);
        Assert.True(result.afterEnterListFocused);
        Assert.Equal(childDir, result.afterBlurPath);
        Assert.Equal(childDir, result.afterBlurEditable);
        Assert.True(result.rightListFocused);
        Assert.False(result.leftListFocused);
    }

    [Fact]
    public void EditingPathBox_DoesNotTriggerPaneDeleteBackspaceFilterOrFileClipboard()
    {
        System.IO.Directory.CreateDirectory(Path.Combine(_root, "keepme"));
        var keepFile = Path.Combine(_root, "keep.txt");
        File.WriteAllText(keepFile, "precious");

        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            var leftBox = FindPathTextBox(leftPane);

            leftList.Focus();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);

            // Typing, Backspace, Delete, Shift+Delete, and Ctrl+C/V must stay inside PathTextBox.
            leftBox.Text = "abc";
            leftBox.SelectionStart = 1;
            leftBox.SelectionEnd = 1;
            leftBox.CaretIndex = 1;
            Dispatcher.UIThread.RunJobs();

            view.KeyTextInput("z");
            view.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            view.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
            view.KeyPress(Key.Delete, RawInputModifiers.Shift, PhysicalKey.Delete, null);
            view.KeyPress(Key.C, CommandModifier, PhysicalKey.C, null);
            view.KeyPress(Key.V, CommandModifier, PhysicalKey.V, null);
            Dispatcher.UIThread.RunJobs();

            var filterAfter = vm.Left.Filter;
            var hasFilterAfter = vm.Left.HasFilter;
            var pathAfter = vm.Left.CurrentPath;
            var stillEditing = vm.Left.IsEditingPath;
            var deleteCanExec = vm.Left.DeleteCommand.CanExecute(null);
            var permDeleteCanExec = vm.Left.PermanentDeleteCommand.CanExecute(null);

            view.Close();
            return (filterAfter, hasFilterAfter, pathAfter, stillEditing, deleteCanExec, permDeleteCanExec);
        });

        Assert.True(File.Exists(keepFile));
        Assert.Equal(string.Empty, result.filterAfter);
        Assert.False(result.hasFilterAfter);
        Assert.Equal(_root, result.pathAfter);
        Assert.True(result.stillEditing);
        Assert.False(result.deleteCanExec);
        Assert.False(result.permDeleteCanExec);
    }

    [Fact]
    public void InvalidPath_ShowsErrorBannerWhileStayingInEditMode_AndEscapeClears()
    {
        var missingPath = Path.Combine(_root, "nope-123");

        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            var leftBox = FindPathTextBox(leftPane);
            var errorBanner = FindErrorBanner(leftPane);

            leftList.Focus();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);

            leftBox.Text = missingPath;
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

            WaitUntil(() => vm.Left.HasError && errorBanner.IsVisible);
            var editingOnErr = vm.Left.IsEditingPath;
            var typedPreserved = vm.Left.EditablePathText;
            var currentPreserved = vm.Left.CurrentPath;

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            WaitUntil(() => !vm.Left.IsEditingPath && !vm.Left.HasError && leftList.IsFocused);

            view.Close();
            return (editingOnErr, typedPreserved, currentPreserved, vm.Left.HasError, errorBanner.IsVisible);
        });

        Assert.True(result.editingOnErr);
        Assert.Equal(missingPath, result.typedPreserved);
        Assert.Equal(_root, result.currentPreserved);
        Assert.False(result.HasError);
        Assert.False(result.IsVisible);
    }

    [Fact]
    public void TabAndShiftTabInPathBox_CompleteDirectoriesWithoutMovingFocus()
    {
        System.IO.Directory.CreateDirectory(Path.Combine(_root, "Docs"));
        System.IO.Directory.CreateDirectory(Path.Combine(_root, "Downloads"));

        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var rightPane = FindPane(view, "RightPane");
            var leftList = FindFilesView(leftPane);
            var rightList = FindFilesView(rightPane);
            var leftBox = FindPathTextBox(leftPane);

            leftList.Focus();
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);

            leftBox.Text = "D";
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            WaitUntil(() => leftBox.Text == "Do");
            var afterLcp = leftBox.Text;

            view.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            WaitUntil(() => leftBox.Text == "Docs");
            var afterFirst = leftBox.Text;

            view.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            WaitUntil(() => leftBox.Text == "Downloads");
            var afterSecond = leftBox.Text;

            view.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, null);
            WaitUntil(() => leftBox.Text == "Docs");
            var afterShiftTab = leftBox.Text;

            var stillFocusedInBox = leftBox.IsFocused;
            var rightFocused = rightList.IsFocused;

            view.Close();
            return (afterLcp, afterFirst, afterSecond, afterShiftTab, stillFocusedInBox, rightFocused);
        });

        Assert.Equal("Do", result.afterLcp);
        Assert.Equal("Docs", result.afterFirst);
        Assert.Equal("Downloads", result.afterSecond);
        Assert.Equal("Docs", result.afterShiftTab);
        Assert.True(result.stillFocusedInBox);
        Assert.False(result.rightFocused);
    }

    [Fact]
    public void NavigationBar_UpdatesPathBoxThemeResources()
    {
        var colors = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var navBar = leftPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NavigationBar");
            FindFilesView(leftPane).Focus();

            vm.Left.Theme = FileViewTheme.Solarized;
            Dispatcher.UIThread.RunJobs();
            Assert.True(navBar.TryFindResource("NavBarBackgroundBrush", out var solarBgRes));
            Assert.True(navBar.TryFindResource("NavBarAccentBrush", out var solarAccentRes));
            var solarBg = ((ISolidColorBrush)solarBgRes!).Color;
            var solarAccent = ((ISolidColorBrush)solarAccentRes!).Color;

            vm.Left.Theme = FileViewTheme.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.True(navBar.TryFindResource("NavBarBackgroundBrush", out var lightBgRes));
            var lightBg = ((ISolidColorBrush)lightBgRes!).Color;

            view.Close();
            return (solarBg, solarAccent, lightBg);
        });

        Assert.Equal(Color.Parse(FileViewTheme.Solarized.ActiveBackground), colors.solarBg);
        Assert.Equal(Color.Parse(FileViewTheme.Solarized.CursorOutline), colors.solarAccent);
        Assert.Equal(Color.Parse(FileViewTheme.Light.ActiveBackground), colors.lightBg);
    }

    [Fact]
    public void CommandPalette_EditPath_FocusesPathBoxWithAllTextSelected()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new DialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            var pathBox = FindPathTextBox(leftPane);
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            vm.ShowCommandPaletteCommand.Execute(null);
            WaitUntil(() => vm.Palette.IsOpen);
            vm.Palette.Query = "Edit path";
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            WaitUntil(() => !vm.Palette.IsOpen && vm.Left.IsEditingPath && pathBox.IsFocused);
            var start = pathBox.SelectionStart;
            var end = pathBox.SelectionEnd;
            var len = pathBox.Text?.Length ?? 0;

            view.Close();
            return (start, end, len);
        });

        Assert.True(result.len > 0);
        Assert.Equal(0, Math.Min(result.start, result.end));
        Assert.Equal(result.len, Math.Max(result.start, result.end));
    }

    [Fact]
    public void EscapeInPathBox_WhileSubmissionIsLoading_CancelsEditModeAndFocusesFileList()
    {
        var slowDir = System.IO.Directory.CreateDirectory(Path.Combine(_root, "slow")).FullName;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = false;

        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new GatedListingProvider(
                new CustomLocalProvider(_root),
                path => string.Equals(path, slowDir, StringComparison.Ordinal),
                gate,
                _ => slowStarted = true);
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            var leftBox = FindPathTextBox(leftPane);
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);

            vm.Left.EditablePathText = slowDir;
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            WaitUntil(() => slowStarted && vm.Left.IsLoading);

            // Escape must reach OnPathTextBoxKeyDown (not be swallowed by OnPaneKeyDown while IsLoading is true)
            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            WaitUntil(() => !vm.Left.IsEditingPath && !vm.Left.IsLoading && leftList.IsFocused);

            gate.TrySetResult(true);
            Dispatcher.UIThread.RunJobs();

            var finalPath = vm.Left.CurrentPath;
            var hasError = vm.Left.HasError;
            var listFocused = leftList.IsFocused;
            var isEditing = vm.Left.IsEditingPath;

            view.Close();
            return (finalPath, hasError, listFocused, isEditing);
        });

        Assert.Equal(_root, result.finalPath);
        Assert.False(result.hasError);
        Assert.True(result.listFocused);
        Assert.False(result.isEditing);
    }

    [Fact]
    public void WindowShortcuts_DoNotExecuteWhilePathBoxHasFocus()
    {
        var childDir = System.IO.Directory.CreateDirectory(Path.Combine(_root, "child")).FullName;
        var itemFile = Path.Combine(childDir, "note.txt");
        File.WriteAllText(itemFile, "hello");

        var dialogs = new RecordingDialogService();
        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, dialogs, null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            // Navigate into childDir so CanGoBack is true, then go back and forward? No, stay in childDir so Alt+Left would navigate back if unguarded.
            vm.Left.NavigateToPath(childDir);
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.CurrentPath == childDir && vm.Left.CanGoBack);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            var leftBox = FindPathTextBox(leftPane);
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);

            leftBox.Text = "typing-here";
            Dispatcher.UIThread.RunJobs();

            // Window-level shortcuts F2, F8, Shift+F8, F7, Alt+Left, Alt+Right must NOT fire while editing
            view.KeyPress(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
            view.KeyPress(Key.F8, RawInputModifiers.None, PhysicalKey.F8, null);
            view.KeyPress(Key.F8, RawInputModifiers.Shift, PhysicalKey.F8, null);
            view.KeyPress(Key.F7, RawInputModifiers.None, PhysicalKey.F7, null);
            view.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
            view.KeyPress(Key.Right, RawInputModifiers.Alt, PhysicalKey.ArrowRight, null);
            Dispatcher.UIThread.RunJobs();

            var stillEditing = vm.Left.IsEditingPath;
            var editableText = vm.Left.EditablePathText;
            var currentPath = vm.Left.CurrentPath;
            var renameCanExec = vm.RenameFileCommand.CanExecute(null);
            var deleteCanExec = vm.DeleteFilesCommand.CanExecute(null);
            var backCanExec = vm.NavigateBackCommand.CanExecute(null);

            view.Close();
            return (stillEditing, editableText, currentPath, renameCanExec, deleteCanExec, backCanExec);
        });

        Assert.True(File.Exists(itemFile));
        Assert.Empty(dialogs.ShownDialogs);
        Assert.True(result.stillEditing);
        Assert.Equal("typing-here", result.editableText);
        Assert.Equal(childDir, result.currentPath);
        Assert.False(result.renameCanExec);
        Assert.False(result.deleteCanExec);
        Assert.False(result.backCanExec);
    }

    [Fact]
    public void OverlayDismissedFromPathBox_RestoresFocusToFileList()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            var leftBox = FindPathTextBox(leftPane);
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            // Open Command Palette while PathTextBox is focused, then dismiss with Escape
            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);

            view.KeyPress(Key.P, CommandModifier | RawInputModifiers.Shift, PhysicalKey.P, null);
            WaitUntil(() => vm.Palette.IsOpen && !vm.Left.IsEditingPath);

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            WaitUntil(() => !vm.Palette.IsOpen && leftList.IsFocused);
            var afterPaletteFocused = leftList.IsFocused;

            // Open Bookmarks while PathTextBox is focused, then dismiss with Escape
            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);

            view.KeyPress(Key.D, CommandModifier, PhysicalKey.D, null);
            WaitUntil(() => vm.Bookmarks.IsOpen && !vm.Left.IsEditingPath);

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            WaitUntil(() => !vm.Bookmarks.IsOpen && leftList.IsFocused);
            var afterBookmarksFocused = leftList.IsFocused;

            view.Close();
            return (afterPaletteFocused, afterBookmarksFocused);
        });

        Assert.True(result.afterPaletteFocused);
        Assert.True(result.afterBookmarksFocused);
    }

    [Fact]
    public void ClickingBookmarksButtonWhileEditingPath_CancelsEditAndRestoresFocusOnEscape()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var provider = new CustomLocalProvider(_root);
            using var vm = new MainViewModel(provider, Disposable.Empty, new RecordingDialogService(), null, null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 560 };
            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading);

            var leftPane = FindPane(view, "LeftPane");
            var leftList = FindFilesView(leftPane);
            var leftBox = FindPathTextBox(leftPane);
            var bookmarksButton = leftPane.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "BookmarksButton");
            leftList.Focus();
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.L, CommandModifier, PhysicalKey.L, null);
            WaitUntil(() => vm.Left.IsEditingPath && leftBox.IsFocused);
            leftBox.Text = "/tmp/unsaved";
            Dispatcher.UIThread.RunJobs();

            var clickPoint = CenterInWindow(bookmarksButton, view);
            view.MouseDown(clickPoint, MouseButton.Left);
            view.MouseUp(clickPoint, MouseButton.Left);

            var editingAfterClick = vm.Left.IsEditingPath;
            var editableTextAfterClick = vm.Left.EditablePathText;
            WaitUntil(() => vm.Bookmarks.IsOpen);

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            WaitUntil(() => !vm.Bookmarks.IsOpen && leftList.IsFocused);
            var restoredFocus = leftList.IsFocused;

            view.Close();
            return (editingAfterClick, editableTextAfterClick, vm.Left.CurrentPath, restoredFocus);
        });

        Assert.False(result.editingAfterClick);
        Assert.Equal(result.CurrentPath, result.editableTextAfterClick);
        Assert.True(result.restoredFocus);
    }
}
