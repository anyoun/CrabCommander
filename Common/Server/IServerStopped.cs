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

namespace CrabCommander.Common.Server;

/// <summary>
/// A server whose death the handle notices on its own, rather than the app finding out from the next
/// call that fails: a failed call says the connection broke, which hides the cause.
/// </summary>
public interface IServerStopped
{
	/// <summary>What failed behind the stop, or null when the command ended without a failure.</summary>
	Exception? ExitFailure { get; }

	/// <summary>Whether this handle can put a server back up.</summary>
	bool CanRestart { get; }

	/// <summary>Raised once per stop, on whichever thread noticed it.</summary>
	event EventHandler? Stopped;
}
