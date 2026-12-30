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
using System.Diagnostics;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class SelectionSuiteTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public SelectionSuiteTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    #region WildcardMatcher Unit Tests

    [Theory]
    [InlineData("*", "", false, true)]
    [InlineData("*", "readme.txt", false, true)]
    [InlineData("*.txt", "notes.txt", false, true)]
    [InlineData("*.txt", "NOTES.TXT", false, true)]
    [InlineData("*.txt", "NOTES.TXT", true, false)]
    [InlineData("*.TXT", "NOTES.TXT", true, true)]
    [InlineData("*.txt", "notes.md", false, false)]
    [InlineData("file-??.log", "file-01.log", false, true)]
    [InlineData("file-??.log", "file-1.log", false, false)]
    [InlineData("file-??.log", "file-123.log", false, false)]
    [InlineData("a*b?c", "axxxbyc", false, true)]
    [InlineData("a*b?c", "abbc", false, true)]
    [InlineData("a*b?c", "abc", false, false)]
    [InlineData("***", "anything", false, true)]
    public void WildcardMatcher_StarQuestionAndCaseSensitivity_MatchAsExpected(
        string pattern, string name, bool caseSensitive, bool expected)
    {
        Assert.Equal(expected, WildcardMatcher.IsMatch(pattern, name, caseSensitive));
    }

    [Theory]
    [InlineData("a.b", "a.b", true)]
    [InlineData("a.b", "axb", false)]
    [InlineData("file[1].txt", "file[1].txt", true)]
    [InlineData("file[1].txt", "file1.txt", false)]
    [InlineData("[a-z].txt", "a.txt", false)]
    [InlineData("[a-z].txt", "[a-z].txt", true)]
    [InlineData("sum(1)+2$^\\x.txt", "sum(1)+2$^\\x.txt", true)]
    [InlineData("sum(1)+2$^\\x.txt", "sum12x.txt", false)]
    public void WildcardMatcher_RegexSpecialChars_AreMatchedLiterally(
        string pattern, string name, bool expected)
    {
        Assert.Equal(expected, WildcardMatcher.IsMatch(pattern, name, caseSensitive: false));
    }

    [Theory]
    [InlineData("*.png; *.jpg", "photo.png", true)]
    [InlineData("*.png; *.jpg", "photo.jpg", true)]
    [InlineData("*.png; *.jpg", "photo.gif", false)]
    [InlineData("  ; *.md ;  ; *.txt ; ", "notes.txt", true)]
    [InlineData("  ; *.md ;  ; *.txt ; ", "README.MD", true)]
    [InlineData("  ; *.md ;  ; *.txt ; ", "image.png", false)]
    [InlineData(";;;", "", false)]
    [InlineData(" ; ", "file.txt", false)]
    [InlineData("", "file.txt", false)]
    [InlineData(null, "file.txt", false)]
    [InlineData("*", null, false)]
    public void WildcardMatcher_MultiPatternWithWhitespaceAndEmptySegments_Works(
        string? patternList, string? name, bool expected)
    {
        Assert.Equal(expected, WildcardMatcher.IsMatch(patternList, name, caseSensitive: false));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(";", false)]
    [InlineData(" ; ;  ", false)]
    [InlineData("*", true)]
    [InlineData(" ; *.txt ; ", true)]
    public void WildcardMatcher_HasValidPattern_ValidatesNonEmptySegments(string? patternList, bool expected)
    {
        Assert.Equal(expected, WildcardMatcher.HasValidPattern(patternList));
    }

    [Fact]
    public void WildcardMatcher_PathologicalPattern_CompletesWithoutBacktrackingExplosion()
    {
        var input = new string('a', 2000) + "c";
        var sw = Stopwatch.StartNew();
        var matched = WildcardMatcher.IsMatch("a*a*a*a*a*a*a*a*b", input, caseSensitive: false);
        sw.Stop();

        Assert.False(matched);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Expected O(N*M) iterative match to be fast, took {sw.ElapsedMilliseconds}ms.");
    }

    [Theory]
    [InlineData("?", "", false)]
    [InlineData("?", "ab", false)]
    [InlineData("??", "a", false)]
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "ac", false)]
    [InlineData("a?c", "abbc", false)]
    [InlineData("*.txt;", "", false)]
    [InlineData("*.txt;", "notes.txt", true)]
    [InlineData(";*.txt", "", false)]
    [InlineData(";*.txt", "notes.txt", true)]
    [InlineData(";;;", "notes.txt", false)]
    [InlineData(";;;", "", false)]
    [InlineData(" ; ; ", "", false)]
    [InlineData("a*;*b", "", false)]
    public void WildcardMatcher_AdversarialEmptySemicolonAndQuestionEdges_MatchCorrectly(
        string patternList, string name, bool expected)
    {
        Assert.Equal(expected, WildcardMatcher.IsMatch(patternList, name, caseSensitive: false));
    }

    [Fact]
    public void WildcardMatcher_10kCharInputWithManyStars_ScalesAndMatchesAccurately()
    {
        var input10k = new string('a', 10_000);
        var manyStarsMiss = string.Join('*', Enumerable.Repeat("a", 60)) + "*b";
        var manyStarsHit = string.Join('*', Enumerable.Repeat("a", 60)) + "*a";

        var sw = Stopwatch.StartNew();
        var missResult = WildcardMatcher.IsMatch(manyStarsMiss, input10k, caseSensitive: false);
        var hitResult = WildcardMatcher.IsMatch(manyStarsHit, input10k, caseSensitive: false);
        sw.Stop();

        Assert.False(missResult);
        Assert.True(hitResult);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Expected 10k-char multi-star glob to complete rapidly, took {sw.ElapsedMilliseconds}ms.");
    }

    #endregion

    #region SelectionPatternDialogViewModel & View Tests

    [Fact]
    public void SelectionPatternDialogViewModel_LivePreviewValidationAndCommands_Work()
    {
        var items = new (string Name, bool IsDir)[]
        {
            ("docs", true),
            ("Logs", true),
            ("alpha.txt", false),
            ("BETA.TXT", false),
            ("image.png", false),
        };

        int CountMatches(string pattern, bool includeFolders, bool caseSensitive) =>
            items.Count(i => (includeFolders || !i.IsDir) && WildcardMatcher.IsMatch(pattern, i.Name, caseSensitive));

        var vm = new SelectionPatternDialogViewModel(
            title: "Select by pattern",
            label: "Select items:",
            confirmLabel: "Select",
            initialPattern: "*.txt",
            includeFolders: true,
            caseSensitive: false,
            recentPatterns: ["*.png", " ", "*.txt"],
            countMatches: CountMatches);

        Assert.Equal("Select by pattern", vm.Title);
        Assert.Equal("Select items:", vm.Label);
        Assert.Equal("Select", vm.ConfirmLabel);
        Assert.Equal("*.txt", vm.Pattern);
        Assert.True(vm.IncludeFolders);
        Assert.False(vm.CaseSensitive);
        Assert.True(vm.HasRecentPatterns);
        Assert.Equal(["*.png", "*.txt"], vm.RecentPatterns);
        Assert.Equal("2 matching items", vm.MatchPreviewText);
        Assert.False(vm.HasValidationError);

        // Case-sensitive narrows "*.txt" to 1 item
        vm.CaseSensitive = true;
        Assert.Equal("1 matching item", vm.MatchPreviewText);

        // IncludeFolders toggles folder matching for "*s"
        vm.CaseSensitive = false;
        vm.Pattern = "*s";
        Assert.Equal("2 matching items", vm.MatchPreviewText);
        vm.IncludeFolders = false;
        Assert.Equal("No matching items", vm.MatchPreviewText);

        // Invalid patterns show validation error and keep dialog open
        var closeCount = 0;
        vm.RequestClose += (_, _) => closeCount++;

        foreach (var invalid in new[] { "", "   ", ";", " ; ; " })
        {
            vm.Pattern = invalid;
            Assert.Equal(string.Empty, vm.MatchPreviewText);

            ((ICommand)vm.OkCommand).Execute(null);
            Assert.Null(vm.DialogResult);
            Assert.Equal(0, closeCount);
            Assert.True(vm.HasValidationError);
            Assert.False(string.IsNullOrWhiteSpace(vm.ValidationError));
        }

        // ApplyRecentPatternCommand updates Pattern and clears validation error
        ((ICommand)vm.ApplyRecentPatternCommand).Execute(" ");
        Assert.True(vm.HasValidationError);

        ((ICommand)vm.ApplyRecentPatternCommand).Execute("*.png");
        Assert.Equal("*.png", vm.Pattern);
        Assert.False(vm.HasValidationError);
        Assert.Equal("1 matching item", vm.MatchPreviewText);

        // OkCommand accepts valid pattern and requests close
        ((ICommand)vm.OkCommand).Execute(null);
        Assert.True(vm.DialogResult);
        Assert.Equal(1, closeCount);

        // CancelCommand sets DialogResult = false and requests close
        var cancelVm = new SelectionPatternDialogViewModel("T", "L", "OK");
        var cancelCloses = 0;
        cancelVm.RequestClose += (_, _) => cancelCloses++;
        ((ICommand)cancelVm.CancelCommand).Execute(null);
        Assert.False(cancelVm.DialogResult);
        Assert.Equal(1, cancelCloses);
    }

    [Fact]
    public void SelectionPatternDialogView_InitialFocusValidationChipsAndDefaultButtons_WorkHeadlessly()
    {
        var result = _avalonia.OnUiThread(() =>
        {
            var vm = new SelectionPatternDialogViewModel(
                title: "Select by pattern",
                label: "Wildcard pattern:",
                confirmLabel: "Select",
                initialPattern: "*.txt",
                includeFolders: true,
                caseSensitive: false,
                recentPatterns: ["*.png; *.jpg", "logs*"],
                countMatches: (p, _, _) => p == "*.png; *.jpg" ? 3 : p == "*.txt" ? 1 : 0);

            var view = new SelectionPatternDialogView { DataContext = vm };
            view.Show();
            PumpUntil(() =>
            {
                var box = view.FindControl<TextBox>("PatternBox");
                return box is { IsFocused: true, SelectedText: "*.txt" };
            });

            var patternBox = view.FindControl<TextBox>("PatternBox")!;
            var errorText = view.FindControl<TextBlock>("ValidationErrorText")!;
            var previewText = view.FindControl<TextBlock>("MatchPreviewTextBlock")!;
            var confirmButton = view.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Select");
            var cancelButton = view.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Cancel");
            var chipButtons = view.FindControl<ItemsControl>("RecentPatternsItemsControl")!
                .GetVisualDescendants().OfType<Button>().ToList();

            var initialPreviewVisible = previewText.IsVisible;
            var initialPreviewValue = previewText.Text;
            var initialErrorVisible = errorText.IsVisible;

            // Clearing pattern and pressing Enter shows inline validation error without closing
            vm.Pattern = " ; ";
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            var errorVisibleAfterEmptyEnter = errorText.IsVisible;
            var stillVisibleAfterError = view.IsVisible;

            // Clicking a recent chip applies pattern, keeps chip Focusable=False, refocuses PatternBox,
            // and leaves Enter committing via IsDefault OkCommand.
            Assert.Equal(2, chipButtons.Count);
            Assert.All(chipButtons, b => Assert.False(b.Focusable));

            chipButtons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((ICommand)chipButtons[0].Command!).Execute(chipButtons[0].CommandParameter);
            Dispatcher.UIThread.RunJobs();

            var afterChipPattern = vm.Pattern;
            var afterChipPreview = previewText.Text;
            var afterChipFocused = patternBox.IsFocused;
            var afterChipCaretIndex = patternBox.CaretIndex;
            var afterChipErrorVisible = errorText.IsVisible;
            var confirmIsDefault = confirmButton.IsDefault;
            var cancelIsCancel = cancelButton.IsCancel;
            var chipOrderOk = cancelButton.Bounds.X < confirmButton.Bounds.X;

            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            var dialogResultAfterEnter = vm.DialogResult;

            view.Close();
            return (
                initialPreviewVisible,
                initialPreviewValue,
                initialErrorVisible,
                errorVisibleAfterEmptyEnter,
                stillVisibleAfterError,
                afterChipPattern,
                afterChipPreview,
                afterChipFocused,
                afterChipCaretIndex,
                afterChipErrorVisible,
                confirmIsDefault,
                cancelIsCancel,
                chipOrderOk,
                dialogResultAfterEnter);
        });

        Assert.True(result.initialPreviewVisible);
        Assert.Equal("1 matching item", result.initialPreviewValue);
        Assert.False(result.initialErrorVisible);
        Assert.True(result.errorVisibleAfterEmptyEnter);
        Assert.True(result.stillVisibleAfterError);
        Assert.Equal("*.png; *.jpg", result.afterChipPattern);
        Assert.Equal("3 matching items", result.afterChipPreview);
        Assert.True(result.afterChipFocused);
        Assert.Equal("*.png; *.jpg".Length, result.afterChipCaretIndex);
        Assert.False(result.afterChipErrorVisible);
        Assert.True(result.confirmIsDefault);
        Assert.True(result.cancelIsCancel);
        Assert.True(result.chipOrderOk);
        Assert.True(result.dialogResultAfterEnter);
    }

    [Fact]
    public void SelectionPatternDialogView_RecentChipClick_RendersLiteralUnderscoresTrimsOverflowAndPlacesCaretAtEnd()
    {
        var longPattern = new string('x', 120) + ".log";
        var patterns = new[] { "log_dir*", "test_01_a.*", longPattern, "*.md" };

        _avalonia.OnUiThread(() =>
        {
            var vm = new SelectionPatternDialogViewModel(
                title: "Select by pattern",
                label: "Wildcard pattern:",
                confirmLabel: "Select",
                initialPattern: "a",
                recentPatterns: patterns);

            var view = new SelectionPatternDialogView { DataContext = vm };
            try
            {
                view.Show();
                PumpUntil(() =>
                {
                    var box = view.FindControl<TextBox>("PatternBox");
                    return box is { IsFocused: true, SelectedText: "a" };
                });

                var patternBox = view.FindControl<TextBox>("PatternBox")!;
                var chipButtons = view.FindControl<ItemsControl>("RecentPatternsItemsControl")!
                    .GetVisualDescendants().OfType<Button>().ToList();
                Assert.Equal(patterns.Length, chipButtons.Count);

                // Every chip must render an explicit TextBlock (never AccessText) with ellipsis trimming and tooltip,
                // and stay contained inside the 440px dialog without horizontal overflow.
                for (var i = 0; i < patterns.Length; i++)
                {
                    var chip = chipButtons[i];
                    Assert.Empty(chip.GetVisualDescendants().OfType<AccessText>());
                    var label = Assert.Single(chip.GetVisualDescendants().OfType<TextBlock>());
                    Assert.Equal(patterns[i], label.Text);
                    Assert.Equal(TextTrimming.CharacterEllipsis, label.TextTrimming);
                    Assert.True(label.MaxWidth <= 380);
                    Assert.Equal(patterns[i], ToolTip.GetTip(chip));
                    Assert.True(chip.Bounds.Width > 0 && chip.Bounds.Height > 0);
                    Assert.True(chip.Bounds.Width <= 408, $"Chip '{patterns[i]}' overflowed: width={chip.Bounds.Width}");
                }

                // Start with shorter text "a" and caret at 1, then simulate a real mouse click on the "log_dir*" chip.
                patternBox.Text = "a";
                patternBox.SelectionStart = 1;
                patternBox.SelectionEnd = 1;
                patternBox.CaretIndex = 1;
                Dispatcher.UIThread.RunJobs();

                var logDirChip = chipButtons[0];
                var clickPoint = logDirChip.TranslatePoint(
                    new Avalonia.Point(logDirChip.Bounds.Width / 2, logDirChip.Bounds.Height / 2),
                    view)!.Value;
                view.MouseDown(clickPoint, MouseButton.Left, RawInputModifiers.None);
                view.MouseUp(clickPoint, MouseButton.Left, RawInputModifiers.None);
                PumpUntil(() => vm.Pattern == "log_dir*"
                    && patternBox.IsFocused
                    && patternBox.CaretIndex == "log_dir*".Length);

                Assert.Equal("log_dir*", patternBox.Text);
                Assert.Equal("log_dir*".Length, patternBox.CaretIndex);
                Assert.Equal(string.Empty, patternBox.SelectedText);

                // Clicking a shorter chip ("*.md") after a longer pattern also places caret cleanly at the end.
                var mdChip = chipButtons[3];
                var mdClickPoint = mdChip.TranslatePoint(
                    new Avalonia.Point(mdChip.Bounds.Width / 2, mdChip.Bounds.Height / 2),
                    view)!.Value;
                view.MouseDown(mdClickPoint, MouseButton.Left, RawInputModifiers.None);
                view.MouseUp(mdClickPoint, MouseButton.Left, RawInputModifiers.None);
                PumpUntil(() => vm.Pattern == "*.md"
                    && patternBox.IsFocused
                    && patternBox.CaretIndex == "*.md".Length);

                Assert.Equal("*.md", patternBox.Text);
                Assert.Equal("*.md".Length, patternBox.CaretIndex);
                Assert.Equal(string.Empty, patternBox.SelectedText);
            }
            finally
            {
                view.Close();
            }

            return true;
        });
    }

    [Fact]
    public void SelectionPatternDialogView_OpeningTextInputRace_IgnoresStrayTriggerCharWithoutBlockingTyping()
    {
        _avalonia.OnUiThread(() =>
        {
            foreach (var strayChar in new[] { "+", "-" })
            {
                var vm = new SelectionPatternDialogViewModel(
                    title: strayChar == "+" ? "Select by pattern" : "Deselect by pattern",
                    label: "Wildcard pattern:",
                    confirmLabel: strayChar == "+" ? "Select" : "Deselect",
                    initialPattern: "*.txt");

                var view = new SelectionPatternDialogView { DataContext = vm };
                try
                {
                    view.Show();
                    PumpUntil(() =>
                    {
                        var box = view.FindControl<TextBox>("PatternBox");
                        return box is { IsFocused: true, SelectedText: "*.txt" };
                    });

                    var patternBox = view.FindControl<TextBox>("PatternBox")!;

                    // Simulate late OS WM_CHAR / TextInput arriving on the dialog without an in-dialog KeyDown.
                    view.KeyTextInput(strayChar);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("*.txt", vm.Pattern);
                    Assert.Equal("*.txt", patternBox.Text);
                    Assert.Equal("*.txt", patternBox.SelectedText);

                    // A genuine subsequent keystroke inside the dialog must NOT be blocked.
                    view.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
                    view.KeyPress(Key.OemPlus, RawInputModifiers.Shift, PhysicalKey.Equal, "+");
                    view.KeyTextInput("+");
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("*.txt+", vm.Pattern);
                }
                finally
                {
                    view.Close();
                }
            }

            // Typing a normal character immediately after open works without suppression.
            var normalVm = new SelectionPatternDialogViewModel(
                title: "Select by pattern",
                label: "Wildcard pattern:",
                confirmLabel: "Select",
                initialPattern: "*.txt");
            var normalView = new SelectionPatternDialogView { DataContext = normalVm };
            try
            {
                normalView.Show();
                PumpUntil(() =>
                {
                    var box = normalView.FindControl<TextBox>("PatternBox");
                    return box is { IsFocused: true, SelectedText: "*.txt" };
                });
                normalView.KeyTextInput("a");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("a", normalVm.Pattern);
            }
            finally
            {
                normalView.Close();
            }

            return true;
        });
    }

    [Fact]
    public void DeselectByPattern_PreviewCountsOnlyMarkedItemsAndUsesSelectedMatchLabels()
    {
        var deselectVm = new SelectionPatternDialogViewModel(
            title: "Deselect by pattern",
            label: "Deselect items:",
            confirmLabel: "Deselect",
            initialPattern: "*.txt",
            countMatches: (p, _, _) => p == "*.txt" ? 2 : p == "*.log" ? 1 : 0,
            isDeselect: true);

        Assert.Equal("2 selected matching items", deselectVm.MatchPreviewText);
        deselectVm.Pattern = "*.log";
        Assert.Equal("1 selected matching item", deselectVm.MatchPreviewText);
        deselectVm.Pattern = "*.md";
        Assert.Equal("No selected matching items", deselectVm.MatchPreviewText);

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeDir("logs_dir"),
                MakeFile("alpha.txt", 100),
                MakeFile("UPPER.TXT", 200),
                MakeFile("notes.md", 300),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                // With 0 items marked, Deselect by pattern preview reports "No selected matching items"
                // even though alpha.txt and UPPER.TXT exist in the folder.
                var openedEmpty = TriggerPatternDialogByKey(
                    h,
                    Key.Subtract,
                    PhysicalKey.NumPadSubtract,
                    "-",
                    dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        dlgVm.Pattern = "*.txt";
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal("No selected matching items", dlgVm.MatchPreviewText);
                        ((ICommand)dlgVm.CancelCommand).Execute(null);
                    });
                Assert.True(openedEmpty);

                // Mark alpha.txt, UPPER.TXT, and logs_dir; Deselect preview counts only marked matches
                // and updates live when toggling CaseSensitive / IncludeFolders.
                h.LeftFiles.SelectByPattern(new WildcardPatternOptions("*.txt; logs_dir", IncludeFolders: true, CaseSensitive: false));
                Assert.Equal(3, h.LeftFiles.MarkedItems.GetItems().Count());

                var openedMarked = TriggerPatternDialogByKey(
                    h,
                    Key.Subtract,
                    PhysicalKey.NumPadSubtract,
                    "-",
                    dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        dlgVm.Pattern = "*.txt";
                        dlgVm.CaseSensitive = false;
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal("2 selected matching items", dlgVm.MatchPreviewText);

                        dlgVm.CaseSensitive = true;
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal("1 selected matching item", dlgVm.MatchPreviewText);

                        dlgVm.CaseSensitive = false;
                        dlgVm.Pattern = "*";
                        dlgVm.IncludeFolders = true;
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal("3 selected matching items", dlgVm.MatchPreviewText);

                        dlgVm.IncludeFolders = false;
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal("2 selected matching items", dlgVm.MatchPreviewText);

                        ((ICommand)dlgVm.OkCommand).Execute(null);
                    });
                Assert.True(openedMarked);
                Assert.Equal(["logs_dir"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void CommandGestures_SelectSameExtension_MatchesPlatformModifierLabel()
    {
        var expected = CommandGestures.IsMacOs ? "Opt+Num +" : "Alt+Num +";
        Assert.Equal(expected, CommandGestures.SelectSameExtension);

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(CreateRichEntries());
            try
            {
                Assert.Equal(expected, h.Vm.Commands.Get(CommandIds.SelectSameExtension).Gesture);
                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    #endregion

    #region All 7 Actions via Keyboard Gestures and Command Palette (Left & Right Panes)

    [Fact]
    public void AllSevenActions_ExecuteViaKeyboardGestures_OnLeftAndRightPanes()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(CreateRichEntries());
            try
            {
                foreach (var isRight in new[] { false, true })
                {
                    var pane = isRight ? h.Vm.Right : h.Vm.Left;
                    var filesView = isRight ? h.RightFiles : h.LeftFiles;
                    filesView.Focus();
                    Dispatcher.UIThread.RunJobs();

                    // Ensure clean starting state
                    pane.DeselectAll();
                    Dispatcher.UIThread.RunJobs();

                    // 1. Select All (Ctrl/Cmd+A) — excludes ".."
                    h.MainView.KeyPress(Key.A, mod, PhysicalKey.A, null);
                    Dispatcher.UIThread.RunJobs();
                    var allNonParent = pane.Files.Where(f => f is not ParentDirectoryFileViewModel).Select(f => f.Name).ToArray();
                    Assert.Equal(allNonParent, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                    Assert.DoesNotContain("..", filesView.MarkedItems.GetItems().Select(f => f.Name));

                    // 2. Deselect All (Ctrl/Cmd+Shift+A)
                    h.MainView.KeyPress(Key.A, mod | RawInputModifiers.Shift, PhysicalKey.A, null);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Empty(filesView.MarkedItems.GetItems());

                    // 3. Insert (ToggleSelectionAndAdvance) — move to index 1 ("docs"), toggle, advance to 2
                    h.MainView.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
                    h.MainView.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                    var firstRealName = filesView.CursorItem!.Name;
                    h.MainView.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal([firstRealName], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                    Assert.NotEqual(firstRealName, filesView.CursorItem?.Name);

                    // 4. Invert Selection (Num *) — excludes ".."
                    h.MainView.KeyPress(Key.Multiply, RawInputModifiers.None, PhysicalKey.NumPadMultiply, null);
                    Dispatcher.UIThread.RunJobs();
                    var expectedInverted = allNonParent.Where(n => n != firstRealName).ToArray();
                    Assert.Equal(expectedInverted, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                    // Clear before pattern tests
                    h.MainView.KeyPress(Key.A, mod | RawInputModifiers.Shift, PhysicalKey.A, null);
                    Dispatcher.UIThread.RunJobs();

                    // 5. Select by Pattern (Num +) -> "*.txt"
                    var selectTask = TriggerPatternDialogByKey(
                        h,
                        Key.Add,
                        PhysicalKey.NumPadAdd,
                        "+",
                        dialog =>
                        {
                            var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                            dlgVm.Pattern = "*.txt";
                            ((ICommand)dlgVm.OkCommand).Execute(null);
                        });
                    Assert.True(selectTask);
                    Assert.Equal(["alpha.txt", "UPPER.TXT"], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                    // 6. Deselect by Pattern (Num -) -> "UPPER.*"
                    var deselectTask = TriggerPatternDialogByKey(
                        h,
                        Key.Subtract,
                        PhysicalKey.NumPadSubtract,
                        "-",
                        dialog =>
                        {
                            var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                            dlgVm.Pattern = "UPPER.*";
                            ((ICommand)dlgVm.OkCommand).Execute(null);
                        });
                    Assert.True(deselectTask);
                    Assert.Equal(["alpha.txt"], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                    // 7. Select Same Extension (Alt+Num +) when cursor is on beta.md -> adds beta.md & notes.MD
                    pane.DeselectAll();
                    var mdItem = pane.Files.First(f => f.Name == "beta.md");
                    Assert.True(filesView.TrySelectItem(mdItem));
                    Dispatcher.UIThread.RunJobs();

                    h.MainView.KeyPress(Key.Add, RawInputModifiers.Alt, PhysicalKey.NumPadAdd, null);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(["beta.md", "notes.MD"], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                }

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void AllSevenActions_AreEnabledInPaletteWhileQueryBoxHasFocus_AndExecuteOnActivePane()
    {
        var selectionCommandIds = new[]
        {
            CommandIds.SelectAll,
            CommandIds.DeselectAll,
            CommandIds.InvertSelection,
            CommandIds.SelectByPattern,
            CommandIds.DeselectByPattern,
            CommandIds.SelectSameExtension,
            CommandIds.ToggleSelectionAndAdvance,
        };

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(CreateRichEntries());
            try
            {
                foreach (var isRight in new[] { false, true })
                {
                    var pane = isRight ? h.Vm.Right : h.Vm.Left;
                    var oppositePane = isRight ? h.Vm.Left : h.Vm.Right;
                    var filesView = isRight ? h.RightFiles : h.LeftFiles;
                    var oppositeFiles = isRight ? h.LeftFiles : h.RightFiles;

                    oppositePane.DeselectAll();
                    pane.DeselectAll();
                    filesView.Focus();
                    Dispatcher.UIThread.RunJobs();

                    // Open palette and verify QueryBox is focused AND all 7 selection commands are IsEnabled == true
                    h.Vm.ShowCommandPaletteCommand.Execute(null);
                    PumpUntil(() => h.Vm.Palette.IsOpen && FindPaletteQueryBox(h.MainView).IsFocused);

                    foreach (var id in selectionCommandIds)
                    {
                        var item = h.Vm.Palette.Items.Single(i => i.Command.Id == id);
                        Assert.True(item.IsEnabled, $"Command '{id}' must be enabled while CommandPalette QueryBox is focused.");
                    }
                    h.Vm.Palette.Close();
                    Dispatcher.UIThread.RunJobs();

                    // 1. Select All via palette Enter
                    RunPaletteCommandViaEnter(h, CommandIds.SelectAll, "Select all");
                    var expectedAll = pane.Files.Where(f => f is not ParentDirectoryFileViewModel).Select(f => f.Name).ToArray();
                    Assert.Equal(expectedAll, filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                    Assert.Empty(oppositeFiles.MarkedItems.GetItems());

                    // 2. Deselect All via palette Enter
                    RunPaletteCommandViaEnter(h, CommandIds.DeselectAll, "Deselect all");
                    Assert.Empty(filesView.MarkedItems.GetItems());

                    // 3. Toggle Selection and Advance via palette Enter (on index 1)
                    filesView.TrySelectItem(pane.Files[1]);
                    Dispatcher.UIThread.RunJobs();
                    var firstItem = filesView.CursorItem!.Name;
                    RunPaletteCommandViaEnter(h, CommandIds.ToggleSelectionAndAdvance, "Toggle selection and advance");
                    Assert.Equal([firstItem], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                    Assert.Equal(pane.Files[2].Name, filesView.CursorItem?.Name);

                    // 4. Invert Selection via palette Enter
                    RunPaletteCommandViaEnter(h, CommandIds.InvertSelection, "Invert selection");
                    Assert.Equal(expectedAll.Where(n => n != firstItem).ToArray(),
                        filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                    // 5. Select by pattern via palette Enter + real modal dialog
                    RunPaletteCommandViaEnter(h, CommandIds.DeselectAll, "Deselect all");
                    RunPaletteCommandViaEnterWithPatternDialog(h, CommandIds.SelectByPattern, "Select by pattern", dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        dlgVm.Pattern = "*.txt";
                        ((ICommand)dlgVm.OkCommand).Execute(null);
                    });
                    Assert.Equal(["alpha.txt", "UPPER.TXT"], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                    // 6. Deselect by pattern via palette Enter + real modal dialog
                    RunPaletteCommandViaEnterWithPatternDialog(h, CommandIds.DeselectByPattern, "Deselect by pattern", dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        dlgVm.Pattern = "alpha.*";
                        ((ICommand)dlgVm.OkCommand).Execute(null);
                    });
                    Assert.Equal(["UPPER.TXT"], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                    // 7. Select same extension via palette Enter
                    RunPaletteCommandViaEnter(h, CommandIds.DeselectAll, "Deselect all");
                    filesView.TrySelectItem(pane.Files.First(f => f.Name == "beta.md"));
                    Dispatcher.UIThread.RunJobs();
                    RunPaletteCommandViaEnter(h, CommandIds.SelectSameExtension, "Select same extension");
                    Assert.Equal(["beta.md", "notes.MD"], filesView.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                    Assert.Empty(oppositeFiles.MarkedItems.GetItems());
                }

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    #endregion

    #region StatusBar Updates (Unfiltered & Filtered) and ".." Exclusion

    [Fact]
    public void StatusBarSelectionSummary_UpdatesForBulkActions_InUnfilteredAndFilteredViews()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeDir("docs"),
                MakeFile("app_one.txt", 512),
                MakeFile("app_two.txt", 1024),
                MakeFile("notes.md", 2048),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("1 folder · 3 files · 3.5 KB", h.Vm.StatusBar.SelectionSummaryText);

                // Select All (unfiltered)
                h.MainView.KeyPress(Key.A, mod, PhysicalKey.A, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("4 of 4 selected · 3.5 KB (+1 folder)", h.Vm.StatusBar.SelectionSummaryText);

                // Deselect All
                h.MainView.KeyPress(Key.A, mod | RawInputModifiers.Shift, PhysicalKey.A, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("1 folder · 3 files · 3.5 KB", h.Vm.StatusBar.SelectionSummaryText);

                // Filter to ".txt" (2 shown out of 4 total)
                Assert.True(h.Vm.Left.HandleText(".txt"));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("2 of 4 shown · 1.5 KB", h.Vm.StatusBar.SelectionSummaryText);

                // Select All while filtered -> only visible 2 items marked
                h.MainView.KeyPress(Key.A, mod, PhysicalKey.A, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["app_one.txt", "app_two.txt"],
                    h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("2 of 2 shown selected (4 total) · 1.5 KB", h.Vm.StatusBar.SelectionSummaryText);

                // Invert Selection while filtered -> 0 of 2 shown selected
                h.MainView.KeyPress(Key.Multiply, RawInputModifiers.None, PhysicalKey.NumPadMultiply, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                Assert.Equal("2 of 4 shown · 1.5 KB", h.Vm.StatusBar.SelectionSummaryText);

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void ParentDirectoryEntry_IsNeverMarkedByAnySelectionAction()
    {
        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeDir("sub"),
                MakeFile("a.txt", 100),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                var parentRow = Assert.IsType<ParentDirectoryFileViewModel>(h.Vm.Left.Files[0]);
                Assert.Equal(parentRow, h.LeftFiles.CursorItem);
                Assert.Equal([".."], h.LeftFiles.PickedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());

                // 1. Insert on ".." advances to index 1 without marking ".."
                h.MainView.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                Assert.Equal("sub", h.LeftFiles.CursorItem?.Name);

                // 2. SelectSameExtension on ".." is a no-op
                h.MainView.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(parentRow, h.LeftFiles.CursorItem);
                h.Vm.Left.SelectSameExtension();
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());

                // 3. SelectAll never marks ".."
                h.Vm.Left.SelectAll();
                Assert.Equal(["sub", "a.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.DoesNotContain(parentRow, h.LeftFiles.MarkedItems.GetItems());

                // 4. InvertSelection from full and from empty never marks ".."
                h.Vm.Left.InvertSelection();
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                h.Vm.Left.InvertSelection();
                Assert.Equal(["sub", "a.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                // 5. SelectByPattern with "*" and ".." never marks ".."
                h.Vm.Left.DeselectAll();
                h.LeftFiles.SelectByPattern(new WildcardPatternOptions("*; ..", IncludeFolders: true, CaseSensitive: false));
                Assert.Equal(["sub", "a.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.DoesNotContain(parentRow, h.LeftFiles.MarkedItems.GetItems());

                // 6. SelectSameExtension from folder or file never marks ".."
                h.Vm.Left.DeselectAll();
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files[1]); // "sub"
                h.Vm.Left.SelectSameExtension();
                Assert.Equal(["sub"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    #endregion

    #region Input Focus Guards & Numpad TextInput Suppression

    [Fact]
    public void SelectionShortcuts_DoNotHijackTextInputs_InPathBarAndOverlaysAndQuickView()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeFile("alpha.txt", 100),
                MakeFile("beta.txt", 200),
            ],
            fileContents: new Dictionary<string, string>
            {
                ["/workspace/alpha.txt"] = "hello world\nsearch target",
            });
            try
            {
                void AssertShortcutsDoNotMarkPane(Control textBoxOwner, TextBox box)
                {
                    Assert.True(box.IsFocused, $"Expected {box.Name} to be focused.");
                    box.Text = "abc";
                    box.CaretIndex = 3;

                    // Ctrl/Cmd+A selects all inside the TextBox, not the file list
                    h.MainView.KeyPress(Key.A, mod, PhysicalKey.A, null);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("abc", box.SelectedText);
                    Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                    Assert.Empty(h.RightFiles.MarkedItems.GetItems());

                    // Ctrl/Cmd+Shift+A, Num *, Num +, Num - do not mark files or open pattern dialog
                    h.MainView.KeyPress(Key.A, mod | RawInputModifiers.Shift, PhysicalKey.A, null);
                    h.MainView.KeyPress(Key.Multiply, RawInputModifiers.None, PhysicalKey.NumPadMultiply, null);
                    h.MainView.KeyPress(Key.Add, RawInputModifiers.None, PhysicalKey.NumPadAdd, null);
                    h.MainView.KeyPress(Key.Subtract, RawInputModifiers.None, PhysicalKey.NumPadSubtract, null);
                    Dispatcher.UIThread.RunJobs();

                    Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                    Assert.Empty(h.RightFiles.MarkedItems.GetItems());
                    Assert.Empty(h.Locator.CreatedWindows.OfType<SelectionPatternDialogView>());
                }

                // 1. PathTextBox
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();
                h.Vm.Left.BeginEditPath();
                var leftPaneView = h.MainView.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
                var pathBox = leftPaneView.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "PathTextBox");
                PumpUntil(() => pathBox.IsFocused);
                AssertShortcutsDoNotMarkPane(leftPaneView, pathBox);
                h.Vm.Left.CancelEditPath(focusFileList: true);
                Dispatcher.UIThread.RunJobs();

                // 2. CommandPalette.QueryBox
                h.Vm.ShowCommandPaletteCommand.Execute(null);
                TextBox? queryBox = null;
                PumpUntil(() =>
                {
                    if (!h.Vm.Palette.IsOpen) return false;
                    queryBox = h.MainView.GetVisualDescendants().OfType<CommandPaletteView>().Single()
                        .GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Name == "QueryBox");
                    return queryBox is { IsFocused: true };
                });
                AssertShortcutsDoNotMarkPane(h.MainView, queryBox!);
                h.Vm.Palette.Close();
                Dispatcher.UIThread.RunJobs();

                // 3. Bookmarks.FilterBox
                h.Vm.ShowBookmarksCommand.Execute(null);
                var bookmarksView = h.MainView.GetVisualDescendants().OfType<BookmarksOverlayView>().Single();
                TextBox? bookmarksFilterBox = null;
                PumpUntil(() =>
                {
                    if (!h.Vm.Bookmarks.IsOpen) return false;
                    bookmarksFilterBox = bookmarksView.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(b => b.Name == "FilterBox");
                    return bookmarksFilterBox is { IsFocused: true };
                });
                AssertShortcutsDoNotMarkPane(bookmarksView, bookmarksFilterBox!);
                h.Vm.Bookmarks.Close();
                Dispatcher.UIThread.RunJobs();

                // 4. DrivePicker.FilterBox
                h.Vm.ShowLeftDrivePickerCommand.Execute(null);
                var drivePickerView = h.MainView.GetVisualDescendants().OfType<DrivePickerView>().Single();
                TextBox? driveFilterBox = null;
                PumpUntil(() =>
                {
                    if (!h.Vm.DrivePicker.IsOpen || h.Vm.DrivePicker.IsLoading) return false;
                    driveFilterBox = drivePickerView.GetVisualDescendants().OfType<TextBox>()
                        .FirstOrDefault(b => b.Name == "FilterBox");
                    return driveFilterBox is { IsFocused: true };
                });
                AssertShortcutsDoNotMarkPane(drivePickerView, driveFilterBox!);
                h.Vm.DrivePicker.Close();
                Dispatcher.UIThread.RunJobs();

                // 5. QuickView.FindBox
                h.LeftFiles.Focus();
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files.First(f => f.Name == "alpha.txt"));
                Dispatcher.UIThread.RunJobs();
                h.Vm.Preview.ToggleQuickView();
                PumpUntil(() => h.Vm.Preview.IsQuickViewOpen && !h.Vm.Preview.ViewModel.IsLoading);
                h.Vm.Preview.ViewModel.ToggleFindCommand.Execute(null);
                TextBox? findBox = null;
                PumpUntil(() =>
                {
                    findBox = h.MainView.GetVisualDescendants().OfType<PreviewContentControl>()
                        .Where(p => p.IsQuickView && p.IsEffectivelyVisible)
                        .SelectMany(p => p.GetVisualDescendants().OfType<TextBox>())
                        .FirstOrDefault(b => b.Name == "FindBox");
                    return findBox is { IsFocused: true };
                });
                AssertShortcutsDoNotMarkPane(h.MainView, findBox!);

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void NumpadSelectionKeys_SuppressFollowUpTextInput_WhileMainKeyboardFilterCharsStillWork()
    {
        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeFile("a+b.txt", 100),
                MakeFile("c-d.txt", 200),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                // 1. Num * with follow-up '*' TextInput between KeyDown and KeyUp must invert selection and NOT set Filter="*"
                h.MainView.KeyPress(Key.Multiply, RawInputModifiers.None, PhysicalKey.NumPadMultiply, "*");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(string.Empty, h.Vm.Left.Filter);
                Assert.Equal(["a+b.txt", "c-d.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                // Explicit KeyDown -> TextInput -> KeyUp sequence on CustomFilesView also suppresses '*'
                h.LeftFiles.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Multiply, KeyModifiers = KeyModifiers.None });
                h.LeftFiles.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "*" });
                h.LeftFiles.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.Multiply, KeyModifiers = KeyModifiers.None });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(string.Empty, h.Vm.Left.Filter);

                // 2. Num + with follow-up '+' TextInput must NOT set Filter="+" AND must NOT overwrite PatternBox="*"
                h.Vm.Left.DeselectAll();
                var addConfirmed = TriggerPatternDialogByKey(
                    h,
                    Key.Add,
                    PhysicalKey.NumPadAdd,
                    "+",
                    dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        var box = dialog.FindControl<TextBox>("PatternBox")!;
                        PumpUntil(() => box.IsFocused && box.SelectedText == "*");
                        Assert.Equal("*", dlgVm.Pattern);
                        Assert.Equal("*", box.Text);
                        ((ICommand)dlgVm.OkCommand).Execute(null);
                    });
                Assert.True(addConfirmed);
                Assert.Equal(string.Empty, h.Vm.Left.Filter);
                Assert.Equal(["a+b.txt", "c-d.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                PumpUntil(() => h.LeftFiles.IsFocused);

                // 3. Num - with follow-up '-' TextInput must NOT set Filter="-" AND must NOT overwrite PatternBox
                var subConfirmed = TriggerPatternDialogByKey(
                    h,
                    Key.Subtract,
                    PhysicalKey.NumPadSubtract,
                    "-",
                    dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        var box = dialog.FindControl<TextBox>("PatternBox")!;
                        PumpUntil(() => box.IsFocused && box.SelectedText == "*");
                        Assert.Equal("*", dlgVm.Pattern);
                        Assert.Equal("*", box.Text);
                        ((ICommand)dlgVm.CancelCommand).Execute(null);
                    });
                Assert.True(subConfirmed);
                Assert.Equal(string.Empty, h.Vm.Left.Filter);
                PumpUntil(() => h.LeftFiles.IsFocused);

                // 4. Main-keyboard '-' / '+' (not numpad) still trigger quick-filter normally
                h.MainView.Activate();
                Dispatcher.UIThread.RunJobs();
                Assert.Same(h.LeftFiles, h.MainView.FocusManager?.GetFocusedElement());

                h.LeftFiles.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.OemMinus, KeyModifiers = KeyModifiers.None });
                h.LeftFiles.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "-" });
                h.LeftFiles.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.OemMinus, KeyModifiers = KeyModifiers.None });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("-", h.Vm.Left.Filter);
                Assert.Equal(["c-d.txt"], h.Vm.Left.Files.Select(f => f.Name).ToArray());

                h.Vm.Left.ClearFilter();
                h.LeftFiles.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.OemPlus, KeyModifiers = KeyModifiers.Shift });
                h.LeftFiles.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "+" });
                h.LeftFiles.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent, Key = Key.OemPlus, KeyModifiers = KeyModifiers.Shift });
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("+", h.Vm.Left.Filter);
                Assert.Equal(["a+b.txt"], h.Vm.Left.Files.Select(f => f.Name).ToArray());

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    #endregion

    #region Insert in Details and Thumbnails Grid Modes

    [Theory]
    [InlineData(PaneViewMode.Details)]
    [InlineData(PaneViewMode.Thumbnails)]
    [InlineData(PaneViewMode.ThumbnailsOverlay)]
    public void InsertKey_TogglesAndAdvancesWithoutWrapping_InDetailsAndThumbnailModes(PaneViewMode mode)
    {
        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeFile("one.txt", 100),
                MakeFile("two.txt", 200),
                MakeFile("three.txt", 300),
            ]);
            try
            {
                h.Vm.Left.SetViewMode(mode);
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                // Index 0 ("..") -> does NOT mark "..", advances cursor to "one.txt"
                Assert.Equal("..", h.LeftFiles.CursorItem?.Name);
                h.MainView.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                Assert.Equal("one.txt", h.LeftFiles.CursorItem?.Name);
                Assert.Equal("one.txt", h.Vm.Left.CursorItem?.Name);

                // Index 1 ("one.txt") -> marks "one.txt", advances to "two.txt"
                h.MainView.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["one.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("two.txt", h.LeftFiles.CursorItem?.Name);

                // Index 2 ("two.txt") -> marks "two.txt", advances to "three.txt" (last item)
                h.MainView.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["one.txt", "two.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("three.txt", h.LeftFiles.CursorItem?.Name);

                // Index 3 ("three.txt", last item) -> marks "three.txt", stays at "three.txt" (does NOT wrap!)
                h.MainView.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["one.txt", "two.txt", "three.txt"],
                    h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("three.txt", h.LeftFiles.CursorItem?.Name);

                // Pressing Insert again on last item toggles it OFF and stays at "three.txt"
                h.MainView.KeyPress(Key.Insert, RawInputModifiers.None, PhysicalKey.Insert, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["one.txt", "two.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("three.txt", h.LeftFiles.CursorItem?.Name);

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    #endregion

    #region SelectSameExtension Edge Cases

    [Fact]
    public void SelectSameExtension_HandlesExtensionsCaseExtensionlessDotfilesFoldersAndParent()
    {
        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeDir("dirA"),
                MakeDir("dirB"),
                MakeFile(".gitignore", 50),
                MakeFile("app.gitignore", 60),
                MakeFile("Makefile", 100),
                MakeFile("README", 120),
                MakeFile("trailing.", 130),
                MakeFile("alpha.txt", 200),
                MakeFile("BETA.TXT", 300),
                MakeFile("notes.md", 400),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                // 1. Cursor on ".." -> safe no-op
                Assert.Equal("..", h.LeftFiles.CursorItem?.Name);
                h.MainView.KeyPress(Key.Add, RawInputModifiers.Alt, PhysicalKey.NumPadAdd, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());

                // 2. Regular extension (case-insensitive) + cursor does not move
                var alpha = h.Vm.Left.Files.Single(f => f.Name == "alpha.txt");
                h.LeftFiles.TrySelectItem(alpha);
                h.MainView.KeyPress(Key.Add, RawInputModifiers.Alt, PhysicalKey.NumPadAdd, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["alpha.txt", "BETA.TXT"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("alpha.txt", h.LeftFiles.CursorItem?.Name);

                // 3. Additive behavior: mark BETA.TXT, move cursor to folder "dirA" -> adds all non-".." folders, keeps BETA.TXT
                var beta = h.Vm.Left.Files.Single(f => f.Name == "BETA.TXT");
                h.LeftFiles.TrySelectItem(beta);
                h.MainView.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                h.MainView.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, null);
                h.MainView.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null); // dirA (index 1)
                Assert.Equal("dirA", h.LeftFiles.CursorItem?.Name);
                h.MainView.KeyPress(Key.Add, RawInputModifiers.Alt, PhysicalKey.NumPadAdd, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["dirA", "dirB", "BETA.TXT"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                // 4. Extensionless files (Makefile, README, trailing.)
                var makefile = h.Vm.Left.Files.Single(f => f.Name == "Makefile");
                h.LeftFiles.TrySelectItem(makefile);
                h.MainView.KeyPress(Key.Add, RawInputModifiers.Alt, PhysicalKey.NumPadAdd, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["Makefile", "README", "trailing."],
                    h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                // 5. Dotfiles (.gitignore -> Extension == "gitignore")
                var gitignore = h.Vm.Left.Files.Single(f => f.Name == ".gitignore");
                h.LeftFiles.TrySelectItem(gitignore);
                h.MainView.KeyPress(Key.Add, RawInputModifiers.Alt, PhysicalKey.NumPadAdd, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal([".gitignore", "app.gitignore"],
                    h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    #endregion

    #region SelectByPattern / DeselectByPattern Options, Escape, History & Focus Restoration

    [Fact]
    public void PatternSelection_CoversOptionsEscapeHistoryCapAndFocusRestoration()
    {
        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeDir("log_dir"),
                MakeDir("Temp_Dir"),
                MakeFile("app.log", 100),
                MakeFile("ERROR.LOG", 100),
                MakeFile("note.md", 100),
                MakeFile("readme.txt", 100),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                // 1. Escape cancels without altering selection, history, or focus
                h.LeftFiles.SelectByPattern(new WildcardPatternOptions("note.md", IncludeFolders: false, CaseSensitive: false));
                Assert.Equal(["note.md"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                var cancelled = TriggerPatternDialogByKey(
                    h,
                    Key.Add,
                    PhysicalKey.NumPadAdd,
                    "+",
                    dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        dlgVm.Pattern = "*.txt";
                        dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                    });
                Assert.True(cancelled);
                Assert.Equal(["note.md"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Empty(h.Vm.RecentSelectionPatterns);
                PumpUntil(() => h.LeftFiles.IsFocused);

                // 2. Additive SelectByPattern with multi-pattern, IncludeFolders=false
                var addedLogs = TriggerPatternDialogByKey(
                    h,
                    Key.Add,
                    PhysicalKey.NumPadAdd,
                    "+",
                    dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        dlgVm.Pattern = "*log*; *.txt";
                        dlgVm.IncludeFolders = false;
                        dlgVm.CaseSensitive = false;
                        ((ICommand)dlgVm.OkCommand).Execute(null);
                    });
                Assert.True(addedLogs);
                Assert.Equal(["app.log", "ERROR.LOG", "note.md", "readme.txt"],
                    h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                PumpUntil(() => h.LeftFiles.IsFocused);

                // 3. DeselectByPattern with CaseSensitive=true removes only ERROR.LOG, not app.log
                var deselectedUpper = TriggerPatternDialogByKey(
                    h,
                    Key.Subtract,
                    PhysicalKey.NumPadSubtract,
                    "-",
                    dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        dlgVm.Pattern = "*.LOG";
                        dlgVm.CaseSensitive = true;
                        ((ICommand)dlgVm.OkCommand).Execute(null);
                    });
                Assert.True(deselectedUpper);
                Assert.Equal(["app.log", "note.md", "readme.txt"],
                    h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                PumpUntil(() => h.LeftFiles.IsFocused);

                // 4. IncludeFolders=true matches folders too
                var addedFolders = TriggerPatternDialogByKey(
                    h,
                    Key.Add,
                    PhysicalKey.NumPadAdd,
                    "+",
                    dialog =>
                    {
                        var dlgVm = Assert.IsType<SelectionPatternDialogViewModel>(dialog.DataContext);
                        dlgVm.Pattern = "*_dir";
                        dlgVm.IncludeFolders = true;
                        dlgVm.CaseSensitive = false;
                        ((ICommand)dlgVm.OkCommand).Execute(null);
                    });
                Assert.True(addedFolders);
                Assert.Equal(["log_dir", "Temp_Dir", "app.log", "note.md", "readme.txt"],
                    h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                // 5. RecentSelectionPatterns caps at 10 and deduplicates case-insensitively most-recent-first
                for (var i = 1; i <= 12; i++)
                {
                    h.Vm.RecordSelectionPattern($"pattern-{i}.dat", includeFolders: true, caseSensitive: false);
                }
                Assert.Equal(10, h.Vm.RecentSelectionPatterns.Count);
                Assert.Equal("pattern-12.dat", h.Vm.RecentSelectionPatterns[0]);
                Assert.Equal("pattern-3.dat", h.Vm.RecentSelectionPatterns[9]);

                // Re-recording existing pattern case-insensitively moves it to index 0 without growing past 10
                h.Vm.RecordSelectionPattern("PATTERN-3.DAT", includeFolders: true, caseSensitive: false);
                Assert.Equal(10, h.Vm.RecentSelectionPatterns.Count);
                Assert.Equal("PATTERN-3.DAT", h.Vm.RecentSelectionPatterns[0]);

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    #endregion

    #region 100k-Item Scaling & Single Notification Verification

    [Fact]
    public void LargeDirectory_100kItems_EmitsSingleNotificationPerBulkActionAndScalesFast()
    {
        const int itemCount = 100_000;
        var now = Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
        var entries = new List<FileOrDirectory>(itemCount);
        for (var i = 0; i < itemCount; i++)
        {
            var ext = (i % 2 == 0) ? "txt" : "log";
            entries.Add(new FileOrDirectory
            {
                Name = $"item-{i:D6}.{ext}",
                FullPath = $"/workspace/item-{i:D6}.{ext}",
                LastWriteTime = now,
                File = new PlainFile { SizeBytes = 64 },
            });
        }

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(entries);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(itemCount + 1, h.Vm.Left.Files.Count); // +1 for ".."

                var markedChangedCount = 0;
                var telemetryChangedCount = 0;
                h.LeftFiles.MarkedSelectionChanged += (_, _) => markedChangedCount++;
                h.Vm.Left.StatusTelemetryChanged += (_, _) => telemetryChangedCount++;

                void ResetCounts()
                {
                    markedChangedCount = 0;
                    telemetryChangedCount = 0;
                }

                // 1. SelectAll
                var sw = Stopwatch.StartNew();
                ResetCounts();
                h.Vm.Left.SelectAll();
                Assert.Equal(1, markedChangedCount);
                Assert.Equal(1, telemetryChangedCount);

                // Calling SelectAll again is a no-op -> 0 notifications
                ResetCounts();
                h.Vm.Left.SelectAll();
                Assert.Equal(0, markedChangedCount);
                Assert.Equal(0, telemetryChangedCount);

                // Verify both MarkedItems and PickedItems return all 100k items in ascending order (via >256 linear path)
                var marked = h.LeftFiles.MarkedItems.GetItems().ToList();
                var picked = h.LeftFiles.PickedItems.GetItems().ToList();
                Assert.Equal(itemCount, marked.Count);
                Assert.Equal(itemCount, picked.Count);
                Assert.Equal("item-000000.txt", marked[0].Name);
                Assert.Equal($"item-{itemCount - 1:D6}.log", marked[^1].Name);
                Assert.Equal(marked[0], picked[0]);
                Assert.Equal(marked[^1], picked[^1]);

                // 2. DeselectByPattern ("*.log")
                ResetCounts();
                h.LeftFiles.DeselectByPattern(new WildcardPatternOptions("*.log", IncludeFolders: true, CaseSensitive: false));
                Assert.Equal(1, markedChangedCount);
                Assert.Equal(1, telemetryChangedCount);
                Assert.Equal(itemCount / 2, h.Vm.Left.MarkedItemCount);

                // 3. InvertSelection
                ResetCounts();
                h.Vm.Left.InvertSelection();
                Assert.Equal(1, markedChangedCount);
                Assert.Equal(1, telemetryChangedCount);
                Assert.Equal(itemCount / 2, h.Vm.Left.MarkedItemCount);

                // 4. SelectByPattern ("*.txt")
                ResetCounts();
                h.LeftFiles.SelectByPattern(new WildcardPatternOptions("*.txt", IncludeFolders: true, CaseSensitive: false));
                Assert.Equal(1, markedChangedCount);
                Assert.Equal(1, telemetryChangedCount);
                Assert.Equal(itemCount, h.Vm.Left.MarkedItemCount);

                // 5. DeselectAll
                ResetCounts();
                h.Vm.Left.DeselectAll();
                Assert.Equal(1, markedChangedCount);
                Assert.Equal(1, telemetryChangedCount);
                Assert.Equal(0, h.Vm.Left.MarkedItemCount);

                // No-op DeselectAll -> 0 notifications
                ResetCounts();
                h.Vm.Left.DeselectAll();
                Assert.Equal(0, markedChangedCount);
                Assert.Equal(0, telemetryChangedCount);

                // 6. SelectSameExtension on item-000000.txt
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files[1]);
                ResetCounts();
                h.Vm.Left.SelectSameExtension();
                Assert.Equal(1, markedChangedCount);
                Assert.Equal(1, telemetryChangedCount);
                Assert.Equal(itemCount / 2, h.Vm.Left.MarkedItemCount);
                sw.Stop();

                Assert.True(sw.ElapsedMilliseconds < 10_000,
                    $"100k bulk selection suite took too long: {sw.ElapsedMilliseconds}ms");

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    #endregion

    #region Adversarial Boundary, Focus-Routing & Tab/Pane Switching Probes

    [Fact]
    public void CustomFilesView_NullEmptyAndParentOnlyLists_AreSafeNoOpsForAllActions()
    {
        _avalonia.OnUiThread(() =>
        {
            var view = new CustomFilesView();
            var notifications = 0;
            view.MarkedSelectionChanged += (_, _) => notifications++;

            static void InvokeAllActions(CustomFilesView v)
            {
                v.SelectAll();
                v.DeselectAll();
                v.InvertSelection();
                v.SelectByPattern(new WildcardPatternOptions("*", IncludeFolders: true, CaseSensitive: false));
                v.DeselectByPattern(new WildcardPatternOptions("*", IncludeFolders: true, CaseSensitive: false));
                v.SelectSameExtension();
                v.ToggleSelectionAndAdvance();
            }

            // 1. Null ItemsSource
            view.ItemsSource = null!;
            InvokeAllActions(view);
            Assert.Empty(view.MarkedItems.GetItems());
            Assert.Empty(view.PickedItems.GetItems());
            Assert.Null(view.CursorItem);
            Assert.Equal(0, notifications);

            // 2. Empty ItemsSource
            view.ItemsSource = new DynamicData.Binding.ObservableCollectionExtended<FileViewModel>();
            InvokeAllActions(view);
            Assert.Empty(view.MarkedItems.GetItems());
            Assert.Empty(view.PickedItems.GetItems());
            Assert.Null(view.CursorItem);
            Assert.Equal(0, notifications);

            // 3. Parent-only ("..") ItemsSource
            var parentVm = new ParentDirectoryFileViewModel(MakeDir("..", "/workspace"));
            view.ItemsSource = new DynamicData.Binding.ObservableCollectionExtended<FileViewModel>([parentVm]);
            Assert.Equal(parentVm, view.CursorItem);
            InvokeAllActions(view);
            Assert.Empty(view.MarkedItems.GetItems());
            Assert.Equal([parentVm], view.PickedItems.GetItems().ToArray());
            Assert.Equal(parentVm, view.CursorItem);
            Assert.Equal(0, notifications);

            return true;
        });
    }

    [Fact]
    public void QuickFilterUpdateAndClear_ResetsSelectionAndUpdatesStatusBarAccurately()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeFile("alpha_one.txt", 100),
                MakeFile("alpha_two.txt", 200),
                MakeFile("beta.md", 300),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                // Filter to "alpha" -> 2 shown
                Assert.True(h.Vm.Left.HandleText("alpha"));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, h.Vm.Left.Files.Count);

                // Select All while filtered -> 2 selected
                h.MainView.KeyPress(Key.A, mod, PhysicalKey.A, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, h.LeftFiles.MarkedItems.GetItems().Count());
                Assert.Equal("2 of 2 shown selected (3 total) · 300 B", h.Vm.StatusBar.SelectionSummaryText);

                // Update filter further -> resets selection cleanly and updates StatusBar
                Assert.True(h.Vm.Left.HandleText("_one"));
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                Assert.Equal(0, h.Vm.Left.MarkedItemCount);
                Assert.Equal("1 of 3 shown · 100 B", h.Vm.StatusBar.SelectionSummaryText);

                // Select while updated filter is active, then clear via Escape -> resets selection cleanly
                h.MainView.KeyPress(Key.A, mod, PhysicalKey.A, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, h.Vm.Left.MarkedItemCount);

                h.MainView.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Dispatcher.UIThread.RunJobs();
                Assert.False(h.Vm.Left.HasFilter);
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                Assert.Equal(0, h.Vm.Left.MarkedItemCount);
                Assert.Equal("3 files · 600 B", h.Vm.StatusBar.SelectionSummaryText);

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void ToggleSelectionAndAdvance_ViaCommandPalette_HandlesParentLastItemAndRestoresFocus()
    {
        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeFile("first.txt", 100),
                MakeFile("last.txt", 200),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                // Cursor at 0 ("..") -> does not mark "..", advances to "first.txt", restores focus
                Assert.Equal("..", h.LeftFiles.CursorItem?.Name);
                RunPaletteCommandViaEnter(h, CommandIds.ToggleSelectionAndAdvance, "Toggle selection and advance");
                PumpUntil(() => h.LeftFiles.IsFocused);
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                Assert.Equal("first.txt", h.LeftFiles.CursorItem?.Name);

                // Move to N-1 ("last.txt") -> marks "last.txt", does NOT wrap, restores focus
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files[^1]);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("last.txt", h.LeftFiles.CursorItem?.Name);

                RunPaletteCommandViaEnter(h, CommandIds.ToggleSelectionAndAdvance, "Toggle selection and advance");
                PumpUntil(() => h.LeftFiles.IsFocused);
                Assert.Equal(["last.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("last.txt", h.LeftFiles.CursorItem?.Name);

                // Run again at N-1 -> unmarks "last.txt", still does NOT wrap
                RunPaletteCommandViaEnter(h, CommandIds.ToggleSelectionAndAdvance, "Toggle selection and advance");
                PumpUntil(() => h.LeftFiles.IsFocused);
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                Assert.Equal("last.txt", h.LeftFiles.CursorItem?.Name);

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void SelectSameExtension_TrickyDotNamesCompoundExtensionsAndDottedDirectories()
    {
        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeDir("dir.v1"),
                MakeDir("docs"),
                MakeFile("..foo", 10),
                MakeFile("bar.foo", 20),
                MakeFile(".env", 30),
                MakeFile("local.env", 40),
                MakeFile("file.", 50),
                MakeFile("Makefile", 60),
                MakeFile("a.tar.gz", 70),
                MakeFile("b.tar.gz", 80),
                MakeFile("c.gz", 90),
                MakeFile("archive.tar", 100),
                MakeFile("release.v1", 110),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                // 1. "..foo" -> Extension == "foo" -> matches "..foo" and "bar.foo"
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files.Single(f => f.Name == "..foo"));
                h.Vm.Left.SelectSameExtension();
                Assert.Equal(["..foo", "bar.foo"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                // 2. ".env" -> Extension == "env" -> matches ".env" and "local.env"
                h.Vm.Left.DeselectAll();
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files.Single(f => f.Name == ".env"));
                h.Vm.Left.SelectSameExtension();
                Assert.Equal([".env", "local.env"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                // 3. "file." -> Extension == "" -> matches "file." and "Makefile"
                h.Vm.Left.DeselectAll();
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files.Single(f => f.Name == "file."));
                h.Vm.Left.SelectSameExtension();
                Assert.Equal(["file.", "Makefile"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                // 4. "a.tar.gz" -> Extension == "gz" -> matches ".gz" files, not ".tar"
                h.Vm.Left.DeselectAll();
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files.Single(f => f.Name == "a.tar.gz"));
                h.Vm.Left.SelectSameExtension();
                Assert.Equal(["a.tar.gz", "b.tar.gz", "c.gz"],
                    h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                // 5. Dotted directory "dir.v1" -> selects directories only, NOT "release.v1" and NOT ".."
                h.Vm.Left.DeselectAll();
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files.Single(f => f.Name == "dir.v1"));
                h.Vm.Left.SelectSameExtension();
                Assert.Equal(["dir.v1", "docs"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void ShiftArrowShiftClickCtrlClickAndSpace_NeverMarkParentDirectory()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeFile("one.txt", 100),
                MakeFile("two.txt", 200),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                var parentRow = Assert.IsType<ParentDirectoryFileViewModel>(h.Vm.Left.Files[0]);

                // 1. Space on row 0 ("..")
                Assert.Equal(parentRow, h.LeftFiles.CursorItem);
                h.MainView.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());

                // 2. Shift+Down from row 0 ("..") -> marks row 1, never row 0
                h.MainView.KeyPress(Key.Down, RawInputModifiers.Shift, PhysicalKey.ArrowDown, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["one.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("one.txt", h.LeftFiles.CursorItem?.Name);

                // 3. Shift+Up from row 1 to row 0 ("..") -> cursor moves to "..", ".." still NOT marked
                h.MainView.KeyPress(Key.Up, RawInputModifiers.Shift, PhysicalKey.ArrowUp, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(parentRow, h.LeftFiles.CursorItem);
                Assert.Equal(["one.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.DoesNotContain(parentRow, h.LeftFiles.MarkedItems.GetItems());

                // 4. Ctrl/Cmd+Click on row 0 ("..") -> does not mark ".."
                h.Vm.Left.DeselectAll();
                var row0Point1 = h.LeftFiles.TranslatePoint(
                    new Avalonia.Point(16, 0.5 * h.LeftFiles.RowHeight),
                    h.MainView)!.Value;
                var row0Point2 = h.LeftFiles.TranslatePoint(
                    new Avalonia.Point(48, 0.5 * h.LeftFiles.RowHeight),
                    h.MainView)!.Value;
                h.MainView.MouseDown(row0Point1, MouseButton.Left, mod);
                h.MainView.MouseUp(row0Point1, MouseButton.Left, mod);
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());

                // 5. Shift+Click from row 2 ("two.txt") onto row 0 ("..") -> marks row 1 & 2, never row 0
                h.LeftFiles.TrySelectItem(h.Vm.Left.Files[2]);
                Dispatcher.UIThread.RunJobs();
                h.MainView.MouseDown(row0Point2, MouseButton.Left, RawInputModifiers.Shift);
                h.MainView.MouseUp(row0Point2, MouseButton.Left, RawInputModifiers.Shift);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["one.txt", "two.txt"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.DoesNotContain(parentRow, h.LeftFiles.MarkedItems.GetItems());

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void PathTextBox_AcceptsNumpadMultiplyAddSubtractTextInput_WithoutSelectionSuppressionOrHijack()
    {
        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(
            [
                MakeFile("alpha.txt", 100),
            ]);
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();
                h.Vm.Left.BeginEditPath();

                var leftPaneView = h.MainView.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
                var pathBox = leftPaneView.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "PathTextBox");
                PumpUntil(() => pathBox.IsFocused);

                pathBox.Text = "/tmp/";
                pathBox.SelectionStart = pathBox.Text.Length;
                pathBox.SelectionEnd = pathBox.Text.Length;
                pathBox.CaretIndex = pathBox.Text.Length;

                // Press Num *, Num +, Num - followed by TextInput while PathTextBox is focused
                h.MainView.KeyPress(Key.Multiply, RawInputModifiers.None, PhysicalKey.NumPadMultiply, "*");
                h.MainView.KeyTextInput("*");
                h.MainView.KeyPress(Key.Add, RawInputModifiers.None, PhysicalKey.NumPadAdd, "+");
                h.MainView.KeyTextInput("+");
                h.MainView.KeyPress(Key.Subtract, RawInputModifiers.None, PhysicalKey.NumPadSubtract, "-");
                h.MainView.KeyTextInput("-");
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("/tmp/*+-", pathBox.Text);
                Assert.Empty(h.LeftFiles.MarkedItems.GetItems());
                Assert.Empty(h.Locator.CreatedWindows.OfType<SelectionPatternDialogView>());

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void SwitchingPanesViaTabAndTabsViaShortcuts_RoutesSelectionAndClearsCleanly()
    {
        var mod = HeadlessAvaloniaFixture.CommandRawModifier;

        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(CreateRichEntries());
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();
                Assert.Same(h.Vm.Left, h.Vm.ActivePane);

                // Select all on LeftPane
                h.MainView.KeyPress(Key.A, mod, PhysicalKey.A, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(5, h.LeftFiles.MarkedItems.GetItems().Count());
                Assert.Empty(h.RightFiles.MarkedItems.GetItems());

                // Tab to RightPane -> ActivePane & StatusBar switch, actions act on RightPane
                h.MainView.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
                PumpUntil(() => h.RightFiles.IsFocused);
                Assert.Same(h.Vm.Right, h.Vm.ActivePane);
                Assert.Equal("1 folder · 4 files · 1000 B", h.Vm.StatusBar.SelectionSummaryText);

                h.MainView.KeyPress(Key.Multiply, RawInputModifiers.None, PhysicalKey.NumPadMultiply, "*");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(5, h.RightFiles.MarkedItems.GetItems().Count());
                Assert.Equal(5, h.LeftFiles.MarkedItems.GetItems().Count());

                // Open a new tab on RightPane (Ctrl/Cmd+T) -> clears RightPane selection cleanly, keeps controller attached
                h.MainView.KeyPress(Key.T, mod, PhysicalKey.T, null);
                PumpUntil(() => h.Vm.Right.Tabs.Count == 2 && !h.Vm.Right.IsLoading);
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(h.RightFiles.MarkedItems.GetItems());
                Assert.Equal(0, h.Vm.Right.MarkedItemCount);

                // Select all on new tab works via attached selection controller
                h.MainView.KeyPress(Key.A, mod, PhysicalKey.A, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(5, h.RightFiles.MarkedItems.GetItems().Count());

                // Close tab (Ctrl/Cmd+W) -> returns to first tab restoring its 5 marked items and selection still works
                h.MainView.KeyPress(Key.W, mod, PhysicalKey.W, null);
                PumpUntil(() => h.Vm.Right.Tabs.Count == 1 && !h.Vm.Right.IsLoading);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(5, h.RightFiles.MarkedItems.GetItems().Count());

                h.MainView.KeyPress(Key.Multiply, RawInputModifiers.None, PhysicalKey.NumPadMultiply, "*");
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(h.RightFiles.MarkedItems.GetItems());

                h.MainView.KeyPress(Key.A, mod, PhysicalKey.A, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(5, h.RightFiles.MarkedItems.GetItems().Count());

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    [Fact]
    public void ViewModeSwitching_PreservesMarkedSelectionAndCursor()
    {
        _avalonia.OnUiThread(() =>
        {
            using var h = CreateHarness(CreateRichEntries());
            try
            {
                h.LeftFiles.Focus();
                Dispatcher.UIThread.RunJobs();

                h.LeftFiles.TrySelectItem(h.Vm.Left.Files.Single(f => f.Name == "alpha.txt"));
                h.LeftFiles.SelectByPattern(new WildcardPatternOptions("*.txt", IncludeFolders: false, CaseSensitive: false));
                Assert.Equal(["alpha.txt", "UPPER.TXT"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());

                h.Vm.Left.SetViewMode(PaneViewMode.Thumbnails);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["alpha.txt", "UPPER.TXT"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("alpha.txt", h.LeftFiles.CursorItem?.Name);

                h.Vm.Left.SetViewMode(PaneViewMode.ThumbnailsOverlay);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["alpha.txt", "UPPER.TXT"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("alpha.txt", h.LeftFiles.CursorItem?.Name);

                h.Vm.Left.SetViewMode(PaneViewMode.Details);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(["alpha.txt", "UPPER.TXT"], h.LeftFiles.MarkedItems.GetItems().Select(f => f.Name).ToArray());
                Assert.Equal("alpha.txt", h.LeftFiles.CursorItem?.Name);

                return true;
            }
            finally
            {
                h.CloseAll();
            }
        });
    }

    #endregion

    #region Helpers

    private static readonly Timestamp FixedTime =
        Timestamp.FromDateTime(new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));

    private static FileOrDirectory MakeDir(string name, string parent = "/workspace") => new()
    {
        Name = name,
        FullPath = $"{parent.TrimEnd('/')}/{name}",
        LastWriteTime = FixedTime,
        Directory = new CrabCommander.Directory(),
    };

    private static FileOrDirectory MakeFile(string name, long sizeBytes, string parent = "/workspace") => new()
    {
        Name = name,
        FullPath = $"{parent.TrimEnd('/')}/{name}",
        LastWriteTime = FixedTime,
        File = new PlainFile { SizeBytes = sizeBytes },
    };

    private static IReadOnlyList<FileOrDirectory> CreateRichEntries() =>
    [
        MakeDir("docs"),
        MakeFile("alpha.txt", 100),
        MakeFile("beta.md", 200),
        MakeFile("notes.MD", 300),
        MakeFile("UPPER.TXT", 400),
    ];

    private static SelectionHarness CreateHarness(
        IReadOnlyList<FileOrDirectory> entries,
        Dictionary<string, string>? fileContents = null)
    {
        var locator = new TrackingViewLocator();
        var dialogManager = new HeadlessDialogManager(locator, new DialogFactory());
        var dialogService = new DialogService(dialogManager);
        var provider = new SelectionTestFileProvider(entries, fileContents);

        var vm = new MainViewModel(
            provider,
            Disposable.Empty,
            dialogService,
            settingsService: null,
            themeCatalog: null,
            serverKey: ServerScopeKey.Local,
            alreadyConnected: true);

        dialogService.Show(null, vm);
        MainView? mainView = null;
        PumpUntil(() =>
        {
            mainView = locator.CreatedWindows.OfType<MainView>().LastOrDefault();
            return mainView is not null && !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading;
        });

        vm.Left.SetListing("/workspace", entries, parentPath: "/");
        vm.Right.SetListing("/workspace", entries, parentPath: "/");
        Dispatcher.UIThread.RunJobs();

        Assert.NotNull(mainView);
        var leftFiles = mainView!.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
            .GetVisualDescendants().OfType<CustomFilesView>().Single();
        var rightFiles = mainView.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "RightPane")
            .GetVisualDescendants().OfType<CustomFilesView>().Single();

        return new SelectionHarness(vm, mainView, leftFiles, rightFiles, locator);
    }

    private static TextBox FindPaletteQueryBox(MainView view) =>
        view.GetVisualDescendants().OfType<CommandPaletteView>().Single()
            .GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "QueryBox");

    private static void RunPaletteCommandViaEnter(SelectionHarness h, string commandId, string query)
    {
        h.Vm.ShowCommandPaletteCommand.Execute(null);
        PumpUntil(() => h.Vm.Palette.IsOpen && FindPaletteQueryBox(h.MainView).IsFocused);

        h.Vm.Palette.Query = query;
        Dispatcher.UIThread.RunJobs();
        var idx = h.Vm.Palette.Items.ToList().FindIndex(i => i.Command.Id == commandId);
        Assert.True(idx >= 0, $"Command '{commandId}' not found for palette query '{query}'.");
        h.Vm.Palette.SelectedIndex = idx;
        Assert.True(h.Vm.Palette.Items[idx].IsEnabled, $"Command '{commandId}' was disabled in palette.");

        h.MainView.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(h.Vm.Palette.IsOpen);
    }

    private static void RunPaletteCommandViaEnterWithPatternDialog(
        SelectionHarness h,
        string commandId,
        string query,
        Action<SelectionPatternDialogView> handleDialog)
    {
        var countBefore = h.Locator.CreatedWindows.OfType<SelectionPatternDialogView>().Count();
        RunPaletteCommandViaEnter(h, commandId, query);

        SelectionPatternDialogView? opened = null;
        PumpUntil(() =>
        {
            opened = h.Locator.CreatedWindows.OfType<SelectionPatternDialogView>().Skip(countBefore).FirstOrDefault();
            return opened is { IsVisible: true };
        });

        handleDialog(opened!);
        PumpUntil(() => !opened!.IsVisible);
        Dispatcher.UIThread.RunJobs();
    }

    private static bool TriggerPatternDialogByKey(
        SelectionHarness h,
        Key key,
        PhysicalKey physicalKey,
        string? keySymbol,
        Action<SelectionPatternDialogView> handleDialog)
    {
        var countBefore = h.Locator.CreatedWindows.OfType<SelectionPatternDialogView>().Count();
        h.MainView.KeyPress(key, RawInputModifiers.None, physicalKey, keySymbol);

        SelectionPatternDialogView? opened = null;
        PumpUntil(() =>
        {
            opened = h.Locator.CreatedWindows.OfType<SelectionPatternDialogView>().Skip(countBefore).FirstOrDefault();
            return opened is { IsVisible: true };
        });

        handleDialog(opened!);
        PumpUntil(() => !opened!.IsVisible);
        Dispatcher.UIThread.RunJobs();
        return true;
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs = 4000)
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

    private sealed class SelectionHarness(
        MainViewModel vm,
        MainView mainView,
        CustomFilesView leftFiles,
        CustomFilesView rightFiles,
        TrackingViewLocator locator) : IDisposable
    {
        public MainViewModel Vm => vm;
        public MainView MainView => mainView;
        public CustomFilesView LeftFiles => leftFiles;
        public CustomFilesView RightFiles => rightFiles;
        public TrackingViewLocator Locator => locator;

        public void CloseAll()
        {
            foreach (var dlg in locator.CreatedWindows.OfType<SelectionPatternDialogView>().ToList())
            {
                try { dlg.Close(); } catch { }
            }
            try { mainView.Close(); } catch { }
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            CloseAll();
            vm.Dispose();
        }
    }

    private sealed class SelectionTestFileProvider(
        IReadOnlyList<FileOrDirectory> entries,
        Dictionary<string, string>? fileContents) : FakeFileProvider(entries)
    {
        public override Task<FileRangeResult> ReadFileRange(
            string fullPath,
            long offset,
            int length,
            CancellationToken cancellationToken = default)
        {
            if (fileContents is not null && fileContents.TryGetValue(fullPath, out var text))
            {
                var all = System.Text.Encoding.UTF8.GetBytes(text);
                var start = (int)Math.Clamp(offset, 0, all.Length);
                var slice = all.AsSpan(start, Math.Min(length, all.Length - start)).ToArray();
                return Task.FromResult(new FileRangeResult(slice, all.Length, Eof: start + slice.Length >= all.Length, all.Length));
            }

            return base.ReadFileRange(fullPath, offset, length, cancellationToken);
        }
    }

    private sealed class TrackingViewLocator : ViewLocator
    {
        public List<Window> CreatedWindows { get; } = [];

        public override ViewDefinition Locate(object viewModel)
        {
            var def = base.Locate(viewModel);
            return new ViewDefinition(def.ViewType, () =>
            {
                var created = def.Create();
                if (created is Window w)
                {
                    CreatedWindows.Add(w);
                }
                return created;
            });
        }
    }

    private sealed class HeadlessDialogManager(TrackingViewLocator viewLocator, IDialogFactory dialogFactory)
        : DialogManager(viewLocator: viewLocator, dialogFactory: dialogFactory)
    {
        public override IView? FindViewByViewModel(INotifyPropertyChanged viewModel)
        {
            foreach (var w in viewLocator.CreatedWindows)
            {
                if (ReferenceEquals(w.DataContext, viewModel))
                {
                    return AsWrapper(w);
                }
            }

            return base.FindViewByViewModel(viewModel);
        }

        public override IView? GetMainWindow() =>
            viewLocator.CreatedWindows.Count > 0 ? AsWrapper(viewLocator.CreatedWindows[0]) : base.GetMainWindow();
    }

    #endregion
}
