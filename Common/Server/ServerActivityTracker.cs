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
using System.Threading;

namespace CrabCommander.Common.Server;

/// <summary>
/// Tracks active gRPC calls and recent server activity so an idle-exit watchdog never shuts down
/// the server while a long-running copy, delete, size walk, or thumbnail decode is in flight.
/// </summary>
public sealed class ServerActivityTracker
{
	private readonly TimeProvider _timeProvider;
	private long _lastActivityUtcTicks;
	private int _activeRpcCount;

	public ServerActivityTracker() : this(TimeProvider.System) { }

	public ServerActivityTracker(TimeProvider timeProvider)
	{
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_lastActivityUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
	}

	public int ActiveRpcCount => Volatile.Read(ref _activeRpcCount);

	public DateTime LastActivityUtc => new(Volatile.Read(ref _lastActivityUtcTicks), DateTimeKind.Utc);

	public void RecordActivity()
	{
		Volatile.Write(ref _lastActivityUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
	}

	public IDisposable BeginRpc()
	{
		Interlocked.Increment(ref _activeRpcCount);
		RecordActivity();
		return new RpcScope(this);
	}

	public bool IsIdleFor(TimeSpan timeout, DateTime? utcNow = null)
	{
		if (timeout <= TimeSpan.Zero)
			return false;
		if (ActiveRpcCount > 0)
			return false;

		var now = (utcNow ?? _timeProvider.GetUtcNow().UtcDateTime).ToUniversalTime();
		return now - LastActivityUtc >= timeout;
	}

	private sealed class RpcScope(ServerActivityTracker tracker) : IDisposable
	{
		private int _disposed;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _disposed, 1) != 0)
				return;

			tracker.RecordActivity();
			Interlocked.Decrement(ref tracker._activeRpcCount);
		}
	}
}
