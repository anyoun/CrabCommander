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

using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Every test class that starts a local server shares one socket path - <see cref="CrabCommander.Common.gRpc.ChannelHelper.UDS_PATH"/>
/// is generated once per process - and leaves a <c>Server.Grpc</c> process behind while it runs.
/// The collection is therefore exclusive: a second server alive at the same time clears the path
/// the first one is listening on, and the integration tests that assert no server process is left
/// behind (<c>ps -eo args | grep -c '[S]erver.Grpc'</c>) count the other test's server. Either way
/// the innocent test fails with "the response ended prematurely" instead of a real defect.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class UdsServerCollection
{
	public const string Name = "uds-server";
}
