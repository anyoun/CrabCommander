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
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.ReactiveUI;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.UI.Commands;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;

namespace CrabCommander.Tests;

/// <summary>
/// Regression tests for the command palette shortcut. Startup used to fail with
/// "Cannot find a DataContext to bind to" because the window built its palette
/// <see cref="KeyBinding"/> in code-behind: a binding needs something to anchor its data context to,
/// and a <see cref="KeyBinding"/> is a plain <see cref="AvaloniaObject"/> - not a control, and not yet
/// parented - so it has none. The gesture is declared in XAML instead, where the binding is anchored
/// to the window (<c>MainView.axaml</c>).
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class CommandPaletteGestureTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public CommandPaletteGestureTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    /// <summary>
    /// The XAML binding must resolve against the window's own data context - that is the part that
    /// threw before - and it must produce the same gesture the palette advertises.
    /// </summary>
    [Fact]
    public void MainView_resolves_the_palette_gesture_from_its_own_data_context()
    {
        var gesture = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };

            var binding = view.KeyBindings.Single(b => b.Command == viewModel.ShowCommandPaletteCommand);
            return binding.Gesture;
        });

        Assert.NotNull(gesture);
        Assert.Equal(CommandGestures.PaletteGesture, gesture);
    }

    /// <summary>
    /// The gesture the palette advertises matches the platform's command key: Meta (Cmd) on macOS,
    /// Control everywhere else. A gesture parsed from the "Ctrl+Shift+P" label never would on macOS,
    /// because <see cref="KeyGesture.Matches"/> compares modifiers exactly.
    /// </summary>
    [Fact]
    public void The_command_modifier_and_shift_and_p_opens_the_palette()
    {
        var (closedBefore, openAfter) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();

            var before = viewModel.Palette.IsOpen;
            view.KeyPress(Key.P, HeadlessAvaloniaFixture.CommandRawModifier | RawInputModifiers.Shift,
                PhysicalKey.P, "p");

            var after = viewModel.Palette.IsOpen;
            view.Close();
            return (before, after);
        });

        Assert.False(closedBefore);
        Assert.True(openAfter);
    }

    /// <summary>
    /// The negative control: the modifier that is <em>not</em> this platform's command key must not fire
    /// the palette. Without it the test above would also pass if the gesture matched any modifier.
    /// </summary>
    [Fact]
    public void The_other_platforms_command_modifier_does_not_open_the_palette()
    {
        var isOpen = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();

            var otherModifier = CommandGestures.IsMacOs ? RawInputModifiers.Control : RawInputModifiers.Meta;
            view.KeyPress(Key.P, otherModifier | RawInputModifiers.Shift, PhysicalKey.P, "p");

            var open = viewModel.Palette.IsOpen;
            view.Close();
            return open;
        });

        Assert.False(isOpen);
    }

    /// <summary>
    /// Opening the palette hands the keyboard to its query box. The palette is an overlay, not a
    /// window, so nothing else gives it focus: before this was fixed the file list underneath kept
    /// focus and the letters typed while the palette was open went into the file list, leaving the
    /// query empty. The pre-state assertion keeps the test from passing for the wrong reason - a
    /// query box that is focused no matter what.
    /// </summary>
    [Fact]
    public void Opening_the_palette_puts_the_keyboard_in_the_query_box()
    {
        var (wasOpen, focusedAfterOpen, query) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();

            var before = viewModel.Palette.IsOpen;

            viewModel.ShowCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            // Looked up after opening, not before: while the overlay is hidden its subtree is not
            // realised, so the query box is not in the visual tree yet.
            var queryBox = view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "QueryBox");
            var after = queryBox.IsFocused;

            // Typed at the window, the way a user types it: it must land in the palette, not in
            // whatever is behind it.
            view.KeyTextInput("o");
            Dispatcher.UIThread.RunJobs();

            var result = (before, after, viewModel.Palette.Query);
            view.Close();
            return result;
        });

        Assert.False(wasOpen);
        Assert.True(focusedAfterOpen);
        Assert.Equal("o", query);
    }

    /// <summary>
    /// Closing the palette gives the keyboard back. Opening takes it away - that is how the query box
    /// gets typed into - so without handing it over again the window is left with nothing focused and
    /// the next keystroke goes nowhere. Typing afterwards is the assertion that matters: a control can
    /// report <c>IsFocused</c> and still not receive text.
    /// </summary>
    [Fact]
    public void Closing_the_palette_gives_the_keyboard_back_to_the_pane_it_borrowed_it_from()
    {
        var (hadItBefore, lostItWhileOpen, hasItBack, filter) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var left = PaneFileList(view, "LeftPane");
            left.Focus();
            Dispatcher.UIThread.RunJobs();
            var before = left.IsFocused;

            viewModel.ShowCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var whileOpen = left.IsFocused;

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            var after = left.IsFocused;

            // Whatever the pane does with the letter (it starts a filter) proves the keyboard is back
            // on the pane rather than merely reported as such.
            view.KeyTextInput("l");
            Dispatcher.UIThread.RunJobs();

            var result = (before, whileOpen, after, viewModel.Left.Filter);
            view.Close();
            return result;
        });

        Assert.True(hadItBefore);
        Assert.False(lostItWhileOpen);
        Assert.True(hasItBack);
        Assert.Equal("l", filter);
    }

    /// <summary>
    /// <em>Which</em> pane is remembered, not just "a pane". With the keyboard on the right pane,
    /// closing the palette has to put it back there; always focusing the left one would still pass the
    /// test above.
    /// </summary>
    [Fact]
    public void Closing_the_palette_returns_the_keyboard_to_the_right_pane_when_that_one_had_it()
    {
        var (rightHasItBack, leftHasIt) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var right = PaneFileList(view, "RightPane");
            right.Focus();
            Dispatcher.UIThread.RunJobs();

            viewModel.ShowCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();

            var result = (right.IsFocused, PaneFileList(view, "LeftPane").IsFocused);
            view.Close();
            return result;
        });

        Assert.True(rightHasItBack);
        Assert.False(leftHasIt);
    }

    /// <summary>
    /// The palette is a detour, and the filter text a pane was given survives it. The filter belongs
    /// to the pane rather than to the focus (<see cref="PaneViewModel.Filter"/>), so the flight through
    /// the palette must not drop it - least of all the Escape that closes the palette reaching the pane
    /// behind it and clearing the filter on the way out.
    /// </summary>
    [Fact]
    public void A_pane_keeps_the_filter_it_was_given_while_the_palette_was_open()
    {
        var (typed, duringPalette, afterClose, extended) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var left = PaneFileList(view, "LeftPane");
            left.Focus();
            Dispatcher.UIThread.RunJobs();

            foreach (var letter in "log")
            {
                view.KeyTextInput(letter.ToString());
            }

            Dispatcher.UIThread.RunJobs();
            var typedInThePane = viewModel.Left.Filter;

            viewModel.ShowCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            // Typed while the palette is open this goes to its query box, and must leave the pane's
            // filter alone.
            view.KeyTextInput("c");
            Dispatcher.UIThread.RunJobs();
            var behindThePalette = viewModel.Left.Filter;

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            var afterThePaletteClosed = viewModel.Left.Filter;

            // Still live, not just still displayed: the next letter extends it.
            view.KeyTextInput("s");
            Dispatcher.UIThread.RunJobs();
            var widened = viewModel.Left.Filter;

            var result = (typedInThePane, behindThePalette, afterThePaletteClosed, widened);
            view.Close();
            return result;
        });

        Assert.Equal("log", typed);
        Assert.Equal("log", duringPalette);
        Assert.Equal("log", afterClose);
        Assert.Equal("logs", extended);
    }

    /// <summary>
    /// The palette closes by Escape or by a click outside it, and both have to hand the keyboard back.
    /// The click lands on the palette's own backdrop - it sits above both panes, so the pane under the
    /// pointer never sees the press.
    /// </summary>
    [Fact]
    public void Clicking_outside_the_palette_closes_it_and_gives_the_keyboard_back()
    {
        var (opened, stillOpen, hasItBack) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var left = PaneFileList(view, "LeftPane");
            left.Focus();
            Dispatcher.UIThread.RunJobs();

            viewModel.ShowCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var wasOpened = viewModel.Palette.IsOpen;

            // The top-left corner: inside the window, well outside the centred palette panel.
            var outside = new Point(5, 5);
            view.MouseDown(outside, MouseButton.Left);
            view.MouseUp(outside, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var result = (wasOpened, viewModel.Palette.IsOpen, left.IsFocused);
            view.Close();
            return result;
        });

        Assert.True(opened);
        Assert.False(stillOpen);
        Assert.True(hasItBack);
    }

    [Fact]
    public void Escape_still_closes_and_Enter_still_runs_when_ResultsList_has_focus()
    {
        var (closedOnEscape, ranFromList, closedAfterEnter) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            viewModel.ShowCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            var resultsList = view.GetVisualDescendants().OfType<ListBox>().Single(b => b.Name == "ResultsList");
            resultsList.Focus();
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            var escapeClosed = !viewModel.Palette.IsOpen;

            var runs = 0;
            viewModel.Commands.Register(new CommandDescriptor("test.fromlist", "Run From List", "Test", "", () => runs++));
            viewModel.ShowCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            viewModel.Palette.Query = "Run From List";
            Dispatcher.UIThread.RunJobs();

            resultsList = view.GetVisualDescendants().OfType<ListBox>().Single(b => b.Name == "ResultsList");
            resultsList.Focus();
            Dispatcher.UIThread.RunJobs();

            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();

            var result = (escapeClosed, runs == 1, !viewModel.Palette.IsOpen);
            view.Close();
            return result;
        });

        Assert.True(closedOnEscape);
        Assert.True(ranFromList);
        Assert.True(closedAfterEnter);
    }

    [Fact]
    public void Running_Bookmarks_from_palette_hands_focus_to_Bookmarks_and_not_back_to_pane()
    {
        var (bookmarksOpen, leftHasFocusWhileBookmarksOpen, leftHasFocusAfterBookmarksClose) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var left = PaneFileList(view, "LeftPane");
            left.Focus();
            Dispatcher.UIThread.RunJobs();

            viewModel.ShowCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            viewModel.Palette.Query = "Show Bookmarks";
            Dispatcher.UIThread.RunJobs();
            view.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();

            var openAfterEnter = viewModel.Bookmarks.IsOpen;
            var leftFocusedWhileOpen = left.IsFocused;

            view.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();

            var result = (openAfterEnter, leftFocusedWhileOpen, left.IsFocused);
            view.Close();
            return result;
        });

        Assert.True(bookmarksOpen);
        Assert.False(leftHasFocusWhileBookmarksOpen);
        Assert.True(leftHasFocusAfterBookmarksClose);
    }

    [Fact]
    public void Clicking_the_bottom_button_strip_closes_the_palette_without_invoking_the_button()
    {
        var (stillOpen, windowClosed) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            var closedByButton = false;
            view.Closing += (_, _) => closedByButton = true;
            view.Show();
            Dispatcher.UIThread.RunJobs();

            viewModel.ShowCommandPaletteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            var exitButton = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ExitButton");
            var origin = exitButton.TranslatePoint(new Point(exitButton.Bounds.Width / 2, exitButton.Bounds.Height / 2), view)
                ?? new Point(view.Bounds.Width - 20, view.Bounds.Height - 10);

            view.MouseDown(origin, MouseButton.Left);
            view.MouseUp(origin, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var result = (viewModel.Palette.IsOpen, closedByButton);
            view.Close();
            return result;
        });

        Assert.False(stillOpen);
        Assert.False(windowClosed);
    }

    /// <summary>The file list inside a pane, found by the pane's name in <c>MainView.axaml</c>.</summary>
    private static CustomFilesView PaneFileList(MainView view, string paneName) =>
        view.GetVisualDescendants().OfType<PaneView>().Single(pane => pane.Name == paneName)
            .GetVisualDescendants().OfType<CustomFilesView>().Single();
}

/// <summary>
/// One headless Avalonia session for the whole test class. It has to be shared: a session owns its own
/// thread, and starting a second session from a different thread throws "The calling thread cannot
/// access this object because a different thread owns it" during platform initialization.
/// <para>
/// The isolation level is per-test rather than per-assembly because these tests share a process with
/// tests that use Avalonia types without a headless session (<c>DialogService</c>, fonts). The first of
/// those claims the process-wide <c>Dispatcher.UIThread</c> for whatever thread it runs on, and
/// per-assembly isolation would then fail when the session's own thread initializes the compositor.
/// Per-test isolation resets that global dispatcher state before each dispatch.
/// </para>
/// </summary>
public sealed class HeadlessAvaloniaFixture : IDisposable
{
    private static readonly object SessionGate = new();
    private readonly HeadlessUnitTestSession _session;

    public HeadlessAvaloniaFixture()
    {
        lock (SessionGate)
        {
            _session = HeadlessUnitTestSession.StartNew(typeof(TestApp), AvaloniaTestIsolationLevel.PerTest);
        }
    }

    /// <summary>The modifier this platform's command key arrives as in raw input.</summary>
    public static RawInputModifiers CommandRawModifier =>
        CommandGestures.IsMacOs ? RawInputModifiers.Meta : RawInputModifiers.Control;

    public T OnUiThread<T>(Func<T> action)
    {
        lock (SessionGate)
        {
            return _session.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    public Task OnUiThreadAsync(Func<Task> action)
    {
        lock (SessionGate)
        {
            return _session.Dispatch(async () =>
            {
                await action();
                return true;
            }, CancellationToken.None);
        }
    }

    public void Dispose()
    {
        lock (SessionGate)
        {
            _session.Dispose();
        }
    }

    /// <summary>
    /// The application the session runs. It is deliberately not <c>CrabCommander.UI.App</c>: that one
    /// opens the server selector as it starts, which would drag the whole app startup and its settings
    /// database into these tests. Uses Skia software rendering (<c>UseHeadlessDrawing = false</c>) so
    /// every headless UI test in the process shares one consistent render and font backend and can
    /// capture real pixel screenshots via <see cref="HeadlessWindowExtensions.CaptureRenderedFrame"/>.
    /// </summary>
    private sealed class TestApp : Application
    {
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<TestApp>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions
                {
                    UseHeadlessDrawing = false,
                })
                .WithInterFont()
                .UseReactiveUI();

        public override void Initialize()
        {
            RequestedThemeVariant = ThemeVariant.Light;
            if (OperatingSystem.IsMacOS() && PlatformSettings?.HotkeyConfiguration is { } hotkeys)
            {
                hotkeys.CommandModifiers = KeyModifiers.Meta;
                hotkeys.WholeWordTextActionModifiers = KeyModifiers.Alt;
                hotkeys.SelectAll = [new KeyGesture(Key.A, KeyModifiers.Meta)];
                hotkeys.Copy = [new KeyGesture(Key.C, KeyModifiers.Meta)];
                hotkeys.Cut = [new KeyGesture(Key.X, KeyModifiers.Meta)];
                hotkeys.Paste = [new KeyGesture(Key.V, KeyModifiers.Meta)];
                hotkeys.Undo = [new KeyGesture(Key.Z, KeyModifiers.Meta)];
                hotkeys.Redo = [new KeyGesture(Key.Z, KeyModifiers.Meta | KeyModifiers.Shift)];
            }
            Styles.Add(new FluentTheme());
            Resources["NunitoFont"] = new FontFamily("avares://UI/Assets/Fonts#Nunito");
            Resources["FontAwesomeSolidFont"] = new FontFamily("avares://UI/Assets/Fonts/fa-solid-900.ttf#Font Awesome 6 Free Solid");
        }
    }
}
