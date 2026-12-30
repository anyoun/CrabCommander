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

namespace CrabCommander.Common;

/// <summary>
/// A failure that stops the application from working at all: the server never came up, so there is
/// no listing to show and nothing the window could usefully do. Its message is written for the
/// person in front of the app rather than for a log reader - what failed, and the detail that says
/// what to change - because it is the whole of what they get.
/// </summary>
public class StartupException : Exception
{
	public StartupException(string message)
		: base(message)
	{
	}

	public StartupException(string message, Exception? innerException)
		: base(message, innerException)
	{
	}
}
