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
using CrabCommander.Common.Security;

namespace CrabCommander.Common.Server;

public enum ReconnectTrigger
{
	HeartbeatFailed,
	TransportDrop,
	CertificateExpired,
	ProcessCrash,
}

public enum ReconnectAction
{
	AutoReconnect,
	ImmediateRedeploy,
	ShowStoppedDialog,
}

/// <summary>
/// Pure recovery decision logic separating certificate expiry (immediate redeploy), transport/sleep
/// drops (automatic backoff reconnect), and genuine server process crashes (modal Restart prompt).
/// </summary>
public static class ReconnectPolicy
{
	public static ReconnectAction Decide(ReconnectTrigger trigger) => trigger switch
	{
		ReconnectTrigger.CertificateExpired => ReconnectAction.ImmediateRedeploy,
		ReconnectTrigger.HeartbeatFailed => ReconnectAction.AutoReconnect,
		ReconnectTrigger.TransportDrop => ReconnectAction.AutoReconnect,
		ReconnectTrigger.ProcessCrash => ReconnectAction.ShowStoppedDialog,
		_ => ReconnectAction.ShowStoppedDialog,
	};

	public static ReconnectTrigger ClassifyStop(
		bool isCertificateExpired,
		bool isTransportDisconnected,
		Exception? exitFailure)
	{
		if (isCertificateExpired)
			return ReconnectTrigger.CertificateExpired;
		if (isTransportDisconnected || ErrorCatalog.Classify(exitFailure) == ErrorClass.Transport)
			return ReconnectTrigger.TransportDrop;

		return ReconnectTrigger.ProcessCrash;
	}

	/// <summary>
	/// Failures that cannot succeed on retry (SSH host-key mismatch/unknown, bad SSH credentials)
	/// must stop automatic reconnect immediately so the user sees the actionable security/auth error.
	/// </summary>
	public static bool ShouldAbortReconnect(Exception? exception)
	{
		if (exception is SshHostKeyMismatchException or SshHostKeyUnknownException)
			return true;

		return ErrorCatalog.Classify(exception) is
			ErrorClass.HostKeyMismatch or
			ErrorClass.Authentication or
			ErrorClass.UnsupportedEnvironment;
	}
}
