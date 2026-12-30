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
using CrabCommander.Common;

namespace CrabCommander.UI.Utils;

/// <summary>
/// The text shown to the user when something failed. What was being attempted is the caller's to
/// add ("could not read ..."); this picks out the exception worth quoting, since a task hands back
/// an AggregateException wrapping the real one and only the innermost message says what went wrong.
/// </summary>
public static class FailureText
{
	/// <summary>The message to show, without the context of where it happened.</summary>
	public static string Describe(Exception exception)
	{
		var reason = Unwrap(exception);

		// A raw gRPC status is the one failure that arrives unnamed: "Status(StatusCode=..." says
		// nothing a user can act on. Everything the client maps itself already reads as a sentence,
		// so only the unmapped status is given a name here.
		if (!ErrorCatalog.IsUnmappedStatus(reason))
			return reason.Message;

		var name = ErrorCatalog.Name(ErrorCatalog.Classify(reason));
		return name is null ? reason.Message : $"{reason.Message} ({name})";
	}

	/// <summary>
	/// The exception worth showing. Unwrapping is recursive because a continuation that faults
	/// reports an aggregate of an aggregate.
	/// </summary>
	public static Exception Unwrap(Exception exception)
	{
		if (exception is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
			return Unwrap(aggregate.InnerExceptions[0]);

		if (exception is not AggregateException && exception.InnerException is PlatformNotSupportedException pns)
			return pns;

		return exception;
	}
}
