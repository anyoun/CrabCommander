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

namespace UI.Utils;

public class ActionCommand<T> : ICommand where T : class
{
	private readonly Func<T?, bool> _canExecute;

	private readonly Action<T?> _execute;

	public ActionCommand(Action<T?> execute, Func<T?, bool>? canExecute = null)
	{
		_execute = execute;
		_canExecute = canExecute ?? (_ => true);
	}

	public bool CanExecute(object? parameter)
	{
		return _canExecute(parameter as T);
	}

	public void Execute(object? parameter)
	{
		_execute(parameter as T);
	}

	public event EventHandler? CanExecuteChanged;

	public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
