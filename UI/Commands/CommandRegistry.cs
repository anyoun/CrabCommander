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
using System.Linq;

namespace CrabCommander.UI.Commands;

/// <summary>
/// The single ordered list of every command the app knows about. Controls and the palette both
/// read from here, so adding a command is one <see cref="Register"/> call and it is immediately
/// discoverable, bindable and testable.
/// </summary>
public sealed class CommandRegistry
{
    private readonly List<CommandDescriptor> _commands = [];

    private readonly Dictionary<string, CommandDescriptor> _byId = new(StringComparer.Ordinal);

    /// <summary>Every registered command, in registration order.</summary>
    public IReadOnlyList<CommandDescriptor> Commands => _commands;

    /// <summary>
    /// Adds a command. Ids are the history key, so a duplicate is a programming error and is
    /// rejected loudly rather than silently shadowing the first entry.
    /// </summary>
    /// <exception cref="InvalidOperationException">A command with the same id is already registered.</exception>
    public CommandDescriptor Register(CommandDescriptor command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (_byId.ContainsKey(command.Id))
        {
            throw new InvalidOperationException($"A command with id \"{command.Id}\" is already registered.");
        }

        _byId.Add(command.Id, command);
        _commands.Add(command);
        return command;
    }

    public CommandDescriptor? Find(string id) => _byId.GetValueOrDefault(id);

    /// <summary>The command with this id.</summary>
    /// <exception cref="KeyNotFoundException">No command with this id is registered.</exception>
    public CommandDescriptor Get(string id) =>
        Find(id) ?? throw new KeyNotFoundException($"No command with id \"{id}\" is registered.");

    /// <summary>True when a command with this id is registered.</summary>
    public bool Contains(string id) => _byId.ContainsKey(id);

    /// <summary>The ids of every registered command, in registration order. Used by tests.</summary>
    public IReadOnlyList<string> Ids => _commands.Select(c => c.Id).ToList();

    public void RaiseAllCanExecuteChanged()
    {
        for (var i = 0; i < _commands.Count; i++)
        {
            _commands[i].RaiseCanExecuteChanged();
        }
    }
}
