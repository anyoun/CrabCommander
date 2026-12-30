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

namespace CrabCommander.Common.Server;

/// <summary>
/// Connection, liveness, and reconnect timing presets.
/// Normal mode favors prompt failure detection on LAN/fast links; Slow-link mode relaxes
/// timeouts so high-latency SSH connections (satellite, mobile, congested VPN) stay stable.
/// </summary>
public sealed record ConnectionTimeouts(
	TimeSpan SshConnectTimeout,
	TimeSpan SshKeepAliveInterval,
	TimeSpan CertificateReadTimeout,
	TimeSpan GrpcConnectTimeout,
	TimeSpan HeartbeatInterval,
	TimeSpan HeartbeatRpcTimeout,
	int MissedHeartbeatsBeforeReconnect,
	TimeSpan ServerIdleTimeout,
	IReadOnlyList<TimeSpan> ReconnectBackoffDelays)
{
	public static ConnectionTimeouts Normal { get; } = new(
		SshConnectTimeout: TimeSpan.FromSeconds(15),
		SshKeepAliveInterval: TimeSpan.FromSeconds(15),
		CertificateReadTimeout: TimeSpan.FromSeconds(30),
		GrpcConnectTimeout: TimeSpan.FromSeconds(15),
		HeartbeatInterval: TimeSpan.FromSeconds(10),
		HeartbeatRpcTimeout: TimeSpan.FromSeconds(5),
		MissedHeartbeatsBeforeReconnect: 2,
		ServerIdleTimeout: TimeSpan.FromSeconds(90),
		ReconnectBackoffDelays:
		[
			TimeSpan.FromSeconds(1),
			TimeSpan.FromSeconds(2),
			TimeSpan.FromSeconds(4),
			TimeSpan.FromSeconds(8),
			TimeSpan.FromSeconds(15),
		]);

	public static ConnectionTimeouts SlowLink { get; } = new(
		SshConnectTimeout: TimeSpan.FromSeconds(60),
		SshKeepAliveInterval: TimeSpan.FromSeconds(30),
		CertificateReadTimeout: TimeSpan.FromSeconds(90),
		GrpcConnectTimeout: TimeSpan.FromSeconds(60),
		HeartbeatInterval: TimeSpan.FromSeconds(20),
		HeartbeatRpcTimeout: TimeSpan.FromSeconds(15),
		MissedHeartbeatsBeforeReconnect: 3,
		ServerIdleTimeout: TimeSpan.FromSeconds(300),
		ReconnectBackoffDelays:
		[
			TimeSpan.FromSeconds(2),
			TimeSpan.FromSeconds(4),
			TimeSpan.FromSeconds(8),
			TimeSpan.FromSeconds(15),
			TimeSpan.FromSeconds(30),
		]);

	public static ConnectionTimeouts ForSlowLink(bool slowLinkMode) => slowLinkMode ? SlowLink : Normal;
}
