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
using System.Windows.Input;
using UI.Utils;

namespace CrabCommander.UI.Commands;

/// <summary>
/// One command as the rest of the app sees it: a stable id for history and tests, a title and
/// category for the palette, the gesture that invokes it, and the action behind it. The bottom
/// strip, the window key bindings and the palette all bind to the same descriptor, so a command
/// is defined exactly once.
/// </summary>
public sealed class CommandDescriptor
{
    private readonly Action _execute;

    private readonly Func<bool> _canExecute;
    private readonly ActionCommand<object> _command;

    /// <param name="id">Stable id, for example <c>copy.files</c>. Never shown to the user.</param>
    /// <param name="title">What the palette lists.</param>
    /// <param name="category">Grouping label, for example <c>File</c> or <c>View</c>.</param>
    /// <param name="gesture">Key gesture as a display string; empty when the command has none.</param>
    /// <param name="execute">The action. Placeholders use a no-op.</param>
    /// <param name="canExecute">
    /// Whether the command can run right now. A command that cannot run is listed but greyed out,
    /// which is how the not-yet-implemented entries appear.
    /// </param>
    public CommandDescriptor(
        string id,
        string title,
        string category,
        string gesture,
        Action execute,
        Func<bool>? canExecute = null)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("A command needs an id.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("A command needs a title.", nameof(title));
        }

        Id = id;
        Title = title;
        Category = category ?? string.Empty;
        Gesture = gesture ?? string.Empty;
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute ?? (() => true);
        _command = new ActionCommand<object>(_ => _execute(), _ => _canExecute());
    }

    /// <summary>Stable id used as the history key. Unique within a registry.</summary>
    public string Id { get; }

    public string Title { get; }

    public string Category { get; }

    /// <summary>The gesture that also invokes this command, as displayed in the palette.</summary>
    public string Gesture { get; }

    /// <summary>The bindable form of this command, shared by every control that invokes it.</summary>
    public ICommand Command => _command;

    public void RaiseCanExecuteChanged() => _command.RaiseCanExecuteChanged();

    /// <summary>Whether the command can run. False means "listed, greyed out, does not run".</summary>
    public bool IsEnabled => _canExecute();

    public void Execute() => _execute();
}
