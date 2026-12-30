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
/// Exposes process startup readiness and early termination for a locally spawned gRPC server, so
/// clients can connect as soon as the listener binds instead of polling on a fixed timer.
/// </summary>
public interface IServerReadiness
{
	/// <summary>True once the child server process has exited.</summary>
	bool HasStopped { get; }

	/// <summary>
	/// Completes once the server signals it has bound its listener (or once it has stopped early).
	/// </summary>
	Task WaitForReadyAsync(CancellationToken cancellationToken);
}
