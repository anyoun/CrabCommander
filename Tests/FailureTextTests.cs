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

using CrabCommander.UI.Utils;

namespace CrabCommander.Tests;

/// <summary>
/// What a failed task's text should look like on screen. A task hands back an AggregateException -
/// and a continuation that faults gives an aggregate of an aggregate - so the message the user
/// reads has to come from the innermost failure, which is the only one that says what went wrong.
/// </summary>
public class FailureTextTests
{
	[Fact]
	public void QuotesTheInnermostMessage() => Assert.Equal(
		"nothing is listening",
		FailureText.Describe(new AggregateException(new IOException("nothing is listening"))));

	[Fact]
	public void UnwrapsAnAggregateOfAnAggregate() => Assert.Equal(
		"nothing is listening",
		FailureText.Describe(new AggregateException(new AggregateException(new IOException("nothing is listening")))));

	[Fact]
	public void AnExceptionThatIsAlreadyTheReasonIsShownAsItIs() => Assert.Equal(
		"no such directory",
		FailureText.Describe(new IOException("no such directory")));

	/// <summary>Several failures at once have no single reason, so the aggregate is what it is.</summary>
	[Fact]
	public void AnAggregateOfSeveralFailuresIsLeftAlone()
	{
		var aggregate = new AggregateException(new IOException("one"), new IOException("two"));

		Assert.Same(aggregate, FailureText.Unwrap(aggregate));
	}
}
