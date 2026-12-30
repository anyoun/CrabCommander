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
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using CrabCommander.UI.Commands;
using ReactiveUI;
using UI.Utils;

namespace CrabCommander.UI.ViewModels;

/// <summary>
/// The command palette: one filter box over every command in the registry. Opening it shows the
/// whole list with the most recently used commands first; typing filters and ranks it; Enter runs
/// the selected command (a command that cannot run is listed but does nothing), Escape and a
/// click outside close it without running anything.
/// </summary>
public sealed class CommandPaletteViewModel : ViewModelBase
{
    private readonly CommandRegistry _registry;

    private readonly CommandHistoryStore _history;

    private string _query = string.Empty;

    private int _selectedIndex = -1;

    private bool _isOpen;

    public CommandPaletteViewModel(CommandRegistry registry, CommandHistoryStore? history = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _history = history ?? new CommandHistoryStore(dbFactory: null);
        CloseCommand = new ActionCommand<object>(_ => Close());
    }

    /// <summary>Raised when the palette wants the view to go away (Escape, click outside, Enter).</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Every row currently listed, best first.</summary>
    public ObservableCollection<RankedCommand> Items { get; } = [];

    /// <summary>The filter text. Changing it re-ranks the list.</summary>
    public string Query
    {
        get => _query;
        set
        {
            this.RaiseAndSetIfChanged(ref _query, value ?? string.Empty);
            Refresh();
        }
    }

    /// <summary>The highlighted row, or -1 when nothing is highlighted.</summary>
    public int SelectedIndex
    {
        get => _selectedIndex;
        set => this.RaiseAndSetIfChanged(ref _selectedIndex, value);
    }

    public bool IsOpen
    {
        get => _isOpen;
        private set => this.RaiseAndSetIfChanged(ref _isOpen, value);
    }

    /// <summary>The highlighted row, or null when the list is empty or nothing is highlighted.</summary>
    public RankedCommand? SelectedItem =>
        SelectedIndex >= 0 && SelectedIndex < Items.Count ? Items[SelectedIndex] : null;

    /// <summary>Closes the palette without running anything.</summary>
    public ICommand CloseCommand { get; }

    /// <summary>Opens the palette: fresh query, the whole registry ranked by history.</summary>
    public void Open()
    {
        _history.Load();
        _query = string.Empty;
        this.RaisePropertyChanged(nameof(Query));
        IsOpen = true;
        Refresh();
    }

    /// <summary>Closes the palette and clears the highlight, so the next open starts clean.</summary>
    public void Close()
    {
        IsOpen = false;
        SelectedIndex = -1;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Moves the highlight by <paramref name="offset"/>, wrapping around the list. A no-op when
    /// there is nothing to move through.
    /// </summary>
    public void MoveSelection(int offset)
    {
        if (Items.Count == 0)
        {
            SelectedIndex = -1;
            return;
        }

        var count = Items.Count;
        var next = (SelectedIndex + offset) % count;
        if (next < 0)
        {
            next += count;
        }

        SelectedIndex = next;
    }

    /// <summary>
    /// Runs the highlighted command and closes the palette. Returns false — running nothing —
    /// when there is no selection or the selected command is disabled (a placeholder).
    /// </summary>
    public bool RunSelected()
    {
        var selected = SelectedItem;
        if (selected is null || !selected.IsEnabled)
        {
            return false;
        }

        var phrase = Query;
        var command = selected.Command;
        _history.Record(command.Id, phrase);
        Close();
        command.Execute();
        return true;
    }

    /// <summary>Re-ranks the registry for the current query and highlights the first runnable row.</summary>
    private void Refresh()
    {
        var ranked = CommandRanker.Rank(Query, _registry.Commands, _history.Usage);

        Items.Clear();
        foreach (var item in ranked)
        {
            Items.Add(item);
        }

        var firstRunnable = Items.ToList().FindIndex(item => item.IsEnabled);
        SelectedIndex = firstRunnable;
    }
}
