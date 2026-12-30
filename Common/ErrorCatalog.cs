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
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using CrabCommander.Common.Security;
using Grpc.Core;

namespace CrabCommander.Common;

/// <summary>
/// The kinds of failure the app can name. Naming them is what makes the difference between a
/// message a user can act on and "something went wrong": only some of these are worth retrying, so
/// the name is also what decides whether offering Retry is honest.
/// </summary>
public enum ErrorClass
{
	Unknown,

	/// <summary>The link to the server dropped: the socket, the tunnel or the SSH session.</summary>
	Transport,

	/// <summary>The connect wait ran out, so the server never came up.</summary>
	ServerNotListening,

	/// <summary>The two ends disagree about the protocol or the TLS handshake failed.</summary>
	Protocol,

	/// <summary>The server's certificate is past its lifetime; only a fresh one can fix it.</summary>
	CertificateExpired,

	/// <summary>The other end refused the path: missing, or not permitted.</summary>
	Filesystem,

	/// <summary>The other end ran out of room.</summary>
	DiskSpace,

	/// <summary>The SSH server presented a host key that does not match its pinned identity.</summary>
	HostKeyMismatch,

	/// <summary>SSH credentials or key authentication failed.</summary>
	Authentication,

	/// <summary>The local or remote host is missing a required OS, cryptography, or runtime capability.</summary>
	UnsupportedEnvironment,
}

/// <summary>
/// Maps an exception to the kind of failure it is, says whether trying again can help, and gives
/// it a short name to show. Deliberately free of UI types: both the pane and the dialog name
/// failures the same way because they ask the same question here.
/// </summary>
public static class ErrorCatalog
{
	/// <summary>The kind of failure an exception represents, unwrapping aggregates first.</summary>
	public static ErrorClass Classify(Exception? exception)
	{
		var reason = Reason(exception);
		if (reason is null)
			return ErrorClass.Unknown;

		// Matched by name so this stays a leaf that need not reference the SSH library.
		var typeName = reason.GetType().FullName ?? string.Empty;
		if (typeName.StartsWith("Renci.SshNet.", StringComparison.Ordinal))
		{
			return typeName.Contains("Authentication", StringComparison.Ordinal)
				? ErrorClass.Authentication
				: ErrorClass.Transport;
		}

		if (reason is StartupException startup)
		{
			if (startup.InnerException is not null)
			{
				var innerClass = Classify(startup.InnerException);
				if (innerClass != ErrorClass.Unknown)
					return innerClass;
			}

			return ErrorClass.ServerNotListening;
		}

		return reason switch
		{
			SshHostKeyMismatchException => ErrorClass.HostKeyMismatch,
			PlatformNotSupportedException => ErrorClass.UnsupportedEnvironment,
			SocketException => ErrorClass.Transport,
			AuthenticationException => ErrorClass.Protocol,
			TimeoutException => ErrorClass.ServerNotListening,
			InvalidDataException => ErrorClass.Protocol,
			RpcException rpc => ClassifyStatus(rpc.StatusCode),
			UnauthorizedAccessException => ErrorClass.Filesystem,
			IOException io when IsOutOfSpace(io) => ErrorClass.DiskSpace,
			IOException => ErrorClass.Filesystem,
			_ => ErrorClass.Unknown,
		};
	}

	/// <summary>
	/// Whether trying the same thing again could plausibly work. A dropped tunnel comes back; a
	/// permission error does not, and offering Retry for it would just waste the user's click.
	/// </summary>
	public static bool IsRetryable(ErrorClass errorClass) =>
		errorClass is ErrorClass.Transport or ErrorClass.ServerNotListening;

	/// <summary>The short name to show after the message, or null when the failure has no name yet.</summary>
	public static string? Name(ErrorClass errorClass) => errorClass switch
	{
		ErrorClass.Transport => "the connection dropped",
		ErrorClass.ServerNotListening => "the server never answered",
		ErrorClass.Protocol => "the two ends do not speak the same protocol",
		ErrorClass.CertificateExpired => "the server's certificate has expired",
		ErrorClass.Filesystem => "the other end refused the path",
		ErrorClass.DiskSpace => "there was no room left on the other end",
		ErrorClass.HostKeyMismatch => "the SSH host key did not match",
		ErrorClass.Authentication => "authentication failed",
		ErrorClass.UnsupportedEnvironment => "this host is missing a required capability",
		_ => null,
	};

	/// <summary>
	/// True for a raw gRPC status that no mapper turned into something readable - the one failure
	/// that reaches the user as "Status(StatusCode=Unknown, Detail=...)" and names nothing.
	/// </summary>
	public static bool IsUnmappedStatus(Exception? exception) => Reason(exception) is RpcException;

	private static ErrorClass ClassifyStatus(StatusCode status) => status switch
	{
		StatusCode.Unavailable => ErrorClass.Transport,
		StatusCode.DeadlineExceeded => ErrorClass.ServerNotListening,
		StatusCode.NotFound => ErrorClass.Filesystem,
		StatusCode.PermissionDenied => ErrorClass.Filesystem,
		StatusCode.AlreadyExists => ErrorClass.Filesystem,
		StatusCode.InvalidArgument => ErrorClass.Filesystem,
		StatusCode.FailedPrecondition => ErrorClass.Filesystem,
		StatusCode.ResourceExhausted => ErrorClass.DiskSpace,
		StatusCode.Unauthenticated => ErrorClass.CertificateExpired,
		_ => ErrorClass.Unknown,
	};

	/// <summary>
	/// The exception worth classifying. A faulted task hands back an aggregate, and a continuation
	/// that faults gives an aggregate of an aggregate; only the innermost one says what happened.
	/// An aggregate of several failures has no single kind, so it is left unnamed.
	/// </summary>
	private static Exception? Reason(Exception? exception) => exception switch
	{
		null => null,
		AggregateException aggregate when aggregate.InnerExceptions.Count == 1 =>
			Reason(aggregate.InnerExceptions[0]),
		AggregateException => null,
		_ => exception,
	};

	private static bool IsOutOfSpace(IOException io) =>
		io.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase)
		|| io.Message.Contains("ENOSPC", StringComparison.OrdinalIgnoreCase)
		|| io.Message.Contains("disk full", StringComparison.OrdinalIgnoreCase)
		|| io.Message.Contains("not enough space", StringComparison.OrdinalIgnoreCase);
}
