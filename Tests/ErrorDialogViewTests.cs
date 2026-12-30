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

using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.UI.Preview;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// The failure dialog as it is actually laid out. Headless Avalonia has no pixels but it does have the
/// real visual tree and the real layout pass, so what is checked here is the part a view-model test
/// cannot see: text that used to run off the right-hand edge because its parent gave it no width to
/// wrap against, and buttons that a growing details flap used to push off the bottom of the window.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class ErrorDialogViewTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public ErrorDialogViewTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    private const string Summary = "Failed to connect to the local server.";

    private static ErrorDialogViewModel Failure() => new(
        "Could not connect to a server",
        Summary,
        "System.ArgumentException: The specified path is too long.",
        canQuit: true);

    [Fact]
    public void The_constant_headline_and_the_summary_are_both_shown()
    {
        var shown = _avalonia.OnUiThread(() =>
        {
            var view = new ErrorDialogView { DataContext = Failure() };
            view.Show();
            var texts = view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            view.Close();
            return texts;
        });

        Assert.Contains(ErrorDialogViewModel.HeadlineLabel, shown);
        Assert.Contains(Summary, shown);
    }

    /// <summary>
    /// The summary is wrapped and stays inside the window. It only has a width to wrap against
    /// because the header is a Grid: a horizontal StackPanel lays its children out with unbounded
    /// width, so the text had nothing to wrap to and ran off the edge.
    /// </summary>
    [Fact]
    public void The_summary_wraps_and_stays_inside_the_window()
    {
        var (wrapping, width, windowWidth) = _avalonia.OnUiThread(() =>
        {
            var view = new ErrorDialogView { DataContext = Failure() };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var summary = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == Summary);
            var seen = (summary.TextWrapping, summary.Bounds.Width, view.ClientSize.Width);

            view.Close();
            return seen;
        });

        Assert.Equal(TextWrapping.Wrap, wrapping);
        Assert.True(windowWidth > 0, "the window was never laid out");
        Assert.True(width <= windowWidth, $"the summary is {width} wide in a {windowWidth} window");
    }

    /// <summary>
    /// Opening the details takes the space that is left, so the buttons are still inside the window:
    /// before this the detail box grew the middle row and the buttons were pushed off the bottom.
    /// </summary>
    [Fact]
    public void Opening_the_details_leaves_the_buttons_in_the_window()
    {
        var (top, bottom, windowHeight) = _avalonia.OnUiThread(() =>
        {
            var view = new ErrorDialogView { DataContext = Failure() };
            view.Show();

            var expander = view.GetVisualDescendants().OfType<Expander>().Single();
            expander.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();

            var ok = view.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "OK");
            var at = ok.TranslatePoint(new Point(0, 0), view) ?? new Point(double.NaN, double.NaN);
            var seen = (at.Y, at.Y + ok.Bounds.Height, view.ClientSize.Height);

            view.Close();
            return seen;
        });

        Assert.True(windowHeight > 0, "the window was never laid out");
        Assert.True(top > 0, "the button was never placed");
        Assert.True(bottom <= windowHeight, $"the buttons end at {bottom} in a {windowHeight} window");
    }

    /// <summary>
    /// Copy all puts the text on the clipboard. It used to select the detail box and copy from it,
    /// but the box lives behind a collapsed details flap and a control that is not on screen takes no
    /// selection, so the button did nothing.
    /// </summary>
    [Fact]
    public void Copy_all_puts_the_text_on_the_clipboard()
    {
        var pasted = _avalonia.OnUiThread(() =>
        {
            var viewModel = Failure();
            var view = new ErrorDialogView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var copy = view.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Copy all");
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var text = TopLevel.GetTopLevel(view)?.Clipboard?.TryGetTextAsync().GetAwaiter().GetResult();

            view.Close();
            return (text, expected: viewModel.CopyAllText);
        });

        Assert.Equal(pasted.expected, pasted.text);
    }

    /// <summary>
    /// The restart button is only on screen when the handle that reported the failure can put a
    /// server back up: a button that changes nothing would be worse than no button at all.
    /// </summary>
    [Fact]
    public void The_restart_button_is_only_shown_when_a_server_can_be_put_back_up()
    {
        var (offered, hidden) = _avalonia.OnUiThread(() =>
        {
            var restartable = new ErrorDialogView
            {
                DataContext = new ErrorDialogViewModel(
                    "Server stopped", Summary, null, canRestart: true),
            };
            var notRestartable = new ErrorDialogView { DataContext = Failure() };

            restartable.Show();
            notRestartable.Show();

            var seen = (Restart(restartable) is { IsVisible: true }, Restart(notRestartable)?.IsVisible ?? false);

            restartable.Close();
            notRestartable.Close();
            return seen;
        });

        Assert.True(offered, "the restart button was not shown for a failure that can be restarted");
        Assert.False(hidden, "the restart button was shown for a failure that cannot be restarted");
    }

    private static Button? Restart(ErrorDialogView view) =>
        view.GetVisualDescendants()
            .OfType<Button>()
            .SingleOrDefault(b => b.Content as string == ErrorDialogViewModel.RestartLabel);

    [Fact]
    public void PreviewContentControl_displays_reusable_ErrorPanelView_with_retry_and_copy_all()
    {
        var (hasPanel, hasCopyAll, hasRetry, hasOkVisible, hasAllowUnsandboxed) = _avalonia.OnUiThread(() =>
        {
            var retried = false;
            var vm = new PreviewViewModel(
                closeAction: () => { },
                openExternallyAction: () => { },
                loadMoreTextAction: () => { },
                toggleHexModeAction: () => { },
                enableUnsandboxedAction: () => { },
                retryAction: () => retried = true);
            vm.ShowError("Could not preview \"shot.png\": Decoder exited.", "Detail stack trace", canEnableUnsandboxed: true);

            var window = new PreviewWindow { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var panel = window.GetVisualDescendants().OfType<ErrorPanelView>().SingleOrDefault();
            var buttons = panel?.GetVisualDescendants().OfType<Button>().ToList() ?? [];
            var copyAll = buttons.SingleOrDefault(b => b.Content as string == ErrorDialogViewModel.CopyAllLabel);
            var retry = buttons.SingleOrDefault(b => b.Content as string == ErrorDialogViewModel.RetryLabel);
            var ok = buttons.SingleOrDefault(b => b.Content as string == ErrorDialogViewModel.OkLabel);
            var allow = buttons.SingleOrDefault(b => b.Content as string == ErrorDialogViewModel.AllowUnsandboxedLabel);

            retry?.Command?.Execute(null);
            Assert.True(retried);

            var res = (panel is { IsVisible: true }, copyAll is { IsVisible: true }, retry is { IsVisible: true }, ok?.IsVisible ?? false, allow is { IsVisible: true });
            window.Close();
            return res;
        });

        Assert.True(hasPanel);
        Assert.True(hasCopyAll);
        Assert.True(hasRetry);
        Assert.False(hasOkVisible);
        Assert.True(hasAllowUnsandboxed);
    }
}
