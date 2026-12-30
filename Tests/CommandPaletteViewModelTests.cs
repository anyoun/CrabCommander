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
using CrabCommander.UI.Commands;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.Tests;

/// <summary>
/// The palette view model: what is listed, what is highlighted, what Enter runs and what Escape
/// (or a click outside, which the view routes to the same <see cref="CommandPaletteViewModel.Close"/>)
/// does. History is in memory here — the database side is covered by CommandHistoryStoreTests.
/// </summary>
public class CommandPaletteViewModelTests
{
    private static CommandHistoryStore InMemoryHistory() => new(dbFactory: null);

    /// <summary>Two commands: one that counts its runs, one that is registered but disabled.</summary>
    private static CommandRegistry BuildRegistry(out Func<int> runs)
    {
        var count = 0;
        var registry = new CommandRegistry();
        registry.Register(new CommandDescriptor("copy.files", "Copy files", "File", "F5", () => count++));
        registry.Register(new CommandDescriptor("file.edit", "Edit file", "File", "F4", () => count += 100, () => false));
        runs = () => count;
        return registry;
    }

    [Fact]
    public void Opening_ListseveryCommand_AndHighlightsTheFirstRunnableOne()
    {
        var viewModel = new CommandPaletteViewModel(BuildRegistry(out _), InMemoryHistory());

        viewModel.Open();

        Assert.True(viewModel.IsOpen);
        Assert.Equal(new[] { "copy.files", "file.edit" }, viewModel.Items.Select(item => item.Command.Id));
        Assert.Equal(0, viewModel.SelectedIndex);
        Assert.Equal("copy.files", viewModel.SelectedItem!.Command.Id);
    }

    [Fact]
    public void Typing_FiltersTheList()
    {
        var viewModel = new CommandPaletteViewModel(BuildRegistry(out _), InMemoryHistory());
        viewModel.Open();

        viewModel.Query = "edit";

        Assert.Equal(new[] { "file.edit" }, viewModel.Items.Select(item => item.Command.Id));
        // The only match cannot run, so nothing is highlighted.
        Assert.Equal(-1, viewModel.SelectedIndex);
        Assert.Null(viewModel.SelectedItem);
    }

    [Fact]
    public void RunningAnEntry_ExecutesTheCommand_RecordsHistoryAndCloses()
    {
        var registry = BuildRegistry(out var runs);
        var history = InMemoryHistory();
        var viewModel = new CommandPaletteViewModel(registry, history);
        var closed = 0;
        viewModel.CloseRequested += (_, _) => closed++;

        viewModel.Open();
        viewModel.Query = "copy";

        Assert.True(viewModel.RunSelected());

        Assert.Equal(1, runs());
        Assert.Equal(1, history.UseCount("copy.files"));
        Assert.Equal("copy", history.LastQueryPhrase("copy.files"));
        Assert.NotNull(history.LastUsed("copy.files"));
        Assert.False(viewModel.IsOpen);
        Assert.Equal(1, closed);
    }

    [Fact]
    public void RunningAnEntry_ClosesPaletteBeforeExecutingCommand()
    {
        var registry = new CommandRegistry();
        CommandPaletteViewModel? viewModel = null;
        var wasOpenDuringExecute = true;
        registry.Register(new CommandDescriptor("test.open", "Test Open", "Test", "", () =>
        {
            wasOpenDuringExecute = viewModel!.IsOpen;
        }));
        viewModel = new CommandPaletteViewModel(registry, InMemoryHistory());
        viewModel.Open();

        Assert.True(viewModel.RunSelected());
        Assert.False(wasOpenDuringExecute);
        Assert.False(viewModel.IsOpen);
    }

    [Fact]
    public void RunningAnEntry_StaysClosedWhenCommandThrows()
    {
        var registry = new CommandRegistry();
        registry.Register(new CommandDescriptor("test.boom", "Explode", "Test", "", () => throw new InvalidOperationException("boom")));
        var viewModel = new CommandPaletteViewModel(registry, InMemoryHistory());
        viewModel.Open();

        Assert.Throws<InvalidOperationException>(() => viewModel.RunSelected());
        Assert.False(viewModel.IsOpen);
    }

    [Fact]
    public void RunningAnEntry_RemembersItAcrossPaletteOpens()
    {
        var registry = BuildRegistry(out _);
        var viewModel = new CommandPaletteViewModel(registry, InMemoryHistory());
        viewModel.Open();
        viewModel.Query = "copy";
        viewModel.RunSelected();

        viewModel.Open();

        // Same store, so the recently used command is still first without a query.
        Assert.Equal(0, viewModel.SelectedIndex);
        Assert.Equal("copy.files", viewModel.SelectedItem!.Command.Id);
    }

    [Fact]
    public void RunningADisabledEntry_DoesNothingAndLeavesThePaletteOpen()
    {
        var viewModel = new CommandPaletteViewModel(BuildRegistry(out var runs), InMemoryHistory());
        viewModel.Open();
        viewModel.Query = "edit";
        viewModel.SelectedIndex = 0;

        Assert.False(viewModel.RunSelected());

        Assert.Equal(0, runs());
        Assert.True(viewModel.IsOpen);
    }

    [Fact]
    public void DisabledEntry_IsListedButDimmed()
    {
        var viewModel = new CommandPaletteViewModel(BuildRegistry(out _), InMemoryHistory());

        viewModel.Open();

        var disabled = viewModel.Items.Single(item => item.Command.Id == "file.edit");
        Assert.False(disabled.IsEnabled);
        Assert.True(disabled.Opacity < 1.0);
        Assert.Equal(1.0, viewModel.Items.Single(item => item.Command.Id == "copy.files").Opacity);
    }

    /// <summary>
    /// Escape, the close command and a click outside all come through here, and all of them leave
    /// the palette closed with nothing highlighted.
    /// </summary>
    [Fact]
    public void Closing_ClearsTheSelectionAndRaisesCloseRequested()
    {
        var viewModel = new CommandPaletteViewModel(BuildRegistry(out _), InMemoryHistory());
        viewModel.Open();
        var closed = 0;
        viewModel.CloseRequested += (_, _) => closed++;

        viewModel.Close();

        Assert.False(viewModel.IsOpen);
        Assert.Equal(-1, viewModel.SelectedIndex);
        Assert.Null(viewModel.SelectedItem);
        Assert.Equal(1, closed);

        viewModel.Open();
        viewModel.CloseCommand.Execute(null);

        Assert.False(viewModel.IsOpen);
        Assert.Equal(2, closed);
    }

    [Fact]
    public void Reopening_StartsWithAnEmptyQuery()
    {
        var viewModel = new CommandPaletteViewModel(BuildRegistry(out _), InMemoryHistory());
        viewModel.Open();
        viewModel.Query = "edit";
        viewModel.Close();

        viewModel.Open();

        Assert.Equal(string.Empty, viewModel.Query);
        Assert.Equal(2, viewModel.Items.Count);
    }

    [Fact]
    public void MovingTheSelection_WrapsAroundTheList()
    {
        var viewModel = new CommandPaletteViewModel(BuildRegistry(out _), InMemoryHistory());
        viewModel.Open();

        viewModel.MoveSelection(1);
        Assert.Equal(1, viewModel.SelectedIndex);

        viewModel.MoveSelection(1);
        Assert.Equal(0, viewModel.SelectedIndex);

        viewModel.MoveSelection(-1);
        Assert.Equal(1, viewModel.SelectedIndex);
    }

    [Fact]
    public void MovingTheSelection_OnAnEmptyList_LeavesNothingHighlighted()
    {
        var viewModel = new CommandPaletteViewModel(BuildRegistry(out _), InMemoryHistory());
        viewModel.Open();
        viewModel.Query = "zzzzzzzz";

        viewModel.MoveSelection(1);

        Assert.Empty(viewModel.Items);
        Assert.Equal(-1, viewModel.SelectedIndex);
    }
}
