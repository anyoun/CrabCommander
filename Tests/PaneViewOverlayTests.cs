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
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public class PaneViewOverlayTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public PaneViewOverlayTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public void FilterOverlay_And_EmptyMessage_AreNotHitTestVisible()
    {
        var (filterHitTest, emptyHitTest) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var leftPane = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane");
            var filterOverlay = leftPane.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "FilterOverlay");
            var emptyMessage = leftPane.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "EmptyMessageText");

            var result = (filterOverlay.IsHitTestVisible, emptyMessage.IsHitTestVisible);
            view.Close();
            return result;
        });

        Assert.False(filterHitTest);
        Assert.False(emptyHitTest);
    }

    [Fact]
    public void CustomFilesView_AllowsAltGrTextInput_WhileIgnoringControlAndAltChords()
    {
        Assert.False(CustomFilesView.ShouldIgnoreTextInputModifiers(KeyModifiers.None));
        Assert.False(CustomFilesView.ShouldIgnoreTextInputModifiers(KeyModifiers.Shift));
        Assert.False(CustomFilesView.ShouldIgnoreTextInputModifiers(KeyModifiers.Control | KeyModifiers.Alt));
        Assert.True(CustomFilesView.ShouldIgnoreTextInputModifiers(KeyModifiers.Control));
        Assert.True(CustomFilesView.ShouldIgnoreTextInputModifiers(KeyModifiers.Alt));
        Assert.True(CustomFilesView.ShouldIgnoreTextInputModifiers(KeyModifiers.Meta));
        Assert.True(CustomFilesView.ShouldIgnoreTextInputModifiers(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta));

        var (afterAltGr, afterCtrl) = _avalonia.OnUiThread(() =>
        {
            var viewModel = new DesignTimeMainViewMode();
            var view = new MainView { DataContext = viewModel };
            view.Show();
            Dispatcher.UIThread.RunJobs();

            var left = view.GetVisualDescendants().OfType<PaneView>().Single(p => p.Name == "LeftPane")
                .GetVisualDescendants().OfType<CustomFilesView>().Single();
            left.Focus();
            Dispatcher.UIThread.RunJobs();

            // Simulate AltGr (Control + Alt) producing '@' followed by plain Ctrl chord.
            left.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Q,
                KeyModifiers = KeyModifiers.Control | KeyModifiers.Alt,
            });
            left.RaiseEvent(new TextInputEventArgs
            {
                RoutedEvent = InputElement.TextInputEvent,
                Text = "@",
            });
            var altGrFilter = viewModel.Left.Filter;

            left.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.X,
                KeyModifiers = KeyModifiers.Control,
            });
            left.RaiseEvent(new TextInputEventArgs
            {
                RoutedEvent = InputElement.TextInputEvent,
                Text = "x",
            });
            var ctrlFilter = viewModel.Left.Filter;

            view.Close();
            return (altGrFilter, ctrlFilter);
        });

        Assert.Equal("@", afterAltGr);
        Assert.Equal("@", afterCtrl);
    }
}
