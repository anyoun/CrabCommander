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

using System.Reactive;
using CrabCommander.UI.ViewModels;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// The dialog is deliberately dumb: it hands back the text it was given plus whatever was typed and
/// says so through <see cref="TextInputDialogViewModel.DialogResult"/>. Whether the text is a usable
/// name belongs to the caller (new folder, rename), so these tests pin only the hand-off.
/// </summary>
public class TextInputDialogViewModelTests
{
    /// <summary>The caller's words reach the window: title bar, label above the box, and the box itself.</summary>
    [Fact]
    public void It_shows_the_title_label_and_initial_text_it_was_given()
    {
        var dialog = new TextInputDialogViewModel("New folder", "Folder name:", "New folder");

        Assert.Equal("New folder", dialog.Title);
        Assert.Equal("Folder name:", dialog.Label);
        Assert.Equal("New folder", dialog.Text);
    }

    /// <summary>
    /// The confirm button is named by the caller ("Create", "Rename") so it says what it does; "OK"
    /// is only the fallback for a caller that has nothing better to say.
    /// </summary>
    [Fact]
    public void The_confirm_button_is_named_by_the_caller_but_defaults_to_OK()
    {
        Assert.Equal("Create", new TextInputDialogViewModel("t", "l", "", "Create").ConfirmLabel);
        Assert.Equal("OK", new TextInputDialogViewModel("t", "l", "").ConfirmLabel);
    }

    /// <summary>Typing replaces the preselected text, and the box's contents are what the caller reads back.</summary>
    [Fact]
    public void Typed_text_replaces_the_initial_text()
    {
        var dialog = new TextInputDialogViewModel("New folder", "Folder name:", "New folder");

        dialog.Text = "holiday photos";

        Assert.Equal("holiday photos", dialog.Text);
    }

    /// <summary>Enter's button: the caller gets the text back and a true, and the window is asked to close.</summary>
    [Fact]
    public void Confirming_returns_the_text_and_closes()
    {
        var dialog = new TextInputDialogViewModel("New folder", "Folder name:", "New folder");
        var closes = 0;
        dialog.RequestClose += (_, _) => closes++;

        dialog.Text = "holiday photos";
        dialog.OkCommand.Execute().Subscribe();

        Assert.Equal("holiday photos", dialog.Text);
        Assert.True(dialog.DialogResult);
        Assert.Equal(1, closes);
    }

    /// <summary>
    /// Escape's button: the window closes having claimed nothing, so a caller that checks DialogResult
    /// creates nothing. The text is left alone - a cancelled dialog is not a decision about it.
    /// </summary>
    [Fact]
    public void Cancelling_closes_without_claiming_a_result()
    {
        var dialog = new TextInputDialogViewModel("New folder", "Folder name:", "New folder");
        var closes = 0;
        dialog.RequestClose += (_, _) => closes++;

        dialog.CancelCommand.Execute().Subscribe();

        Assert.False(dialog.DialogResult);
        Assert.Equal(1, closes);
    }

    [Fact]
    public void Invalid_input_keeps_dialog_open_shows_error_and_clears_on_edit()
    {
        var dialog = new TextInputDialogViewModel(
            "New folder",
            "Folder name:",
            "",
            "Create",
            text => string.IsNullOrWhiteSpace(text) ? "Name cannot be empty." : null);
        var closes = 0;
        dialog.RequestClose += (_, _) => closes++;

        dialog.OkCommand.Execute().Subscribe();

        Assert.Null(dialog.DialogResult);
        Assert.Equal(0, closes);
        Assert.True(dialog.HasValidationError);
        Assert.Equal("Name cannot be empty.", dialog.ValidationError);

        dialog.Text = "photos";

        Assert.False(dialog.HasValidationError);
        Assert.Null(dialog.ValidationError);

        dialog.OkCommand.Execute().Subscribe();

        Assert.True(dialog.DialogResult);
        Assert.Equal(1, closes);
    }
}
