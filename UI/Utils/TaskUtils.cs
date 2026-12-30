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

using Avalonia.Threading;
using System;
using System.Threading.Tasks;

namespace CrabCommander.UI.Utils;

public static class TaskUtils
{
	public static Task ContinueWithOnUi(this Task t, Action<Task> action)
	{
		return t.ContinueWith(ts =>
		{
			return Dispatcher.UIThread.InvokeAsync(() => action(ts)).GetTask();
		}).Unwrap();
	}
	
	public static Task ContinueWithOnUi<T>(this Task<T> t, Action<Task<T>> action)
	{
		return t.ContinueWith(ts =>
		{
			return Dispatcher.UIThread.InvokeAsync(() => action(ts)).GetTask();
		}).Unwrap();
	}
	
	public static Task<TResult> ContinueWithOnUi<T, TResult>(this Task<T> t, Func<Task<T>, TResult> func)
	{
		return t.ContinueWith(ts =>
		{
			return Dispatcher.UIThread.InvokeAsync(() => func(ts)).GetTask();
		}).Unwrap();
	}
}
