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

using CrabCommander.Tests.Integration;
using Xunit;

namespace CrabCommander.Tests.Benchmarks;

/// <summary>
/// The opt-in gate for the listing benchmarks. They are skipped, with a reason that names the switch,
/// unless <c>CRABCOMMANDER_BENCHMARKS=1</c> is set in the environment: a 10k/100k-entry run is not cheap
/// and its numbers are informational, so it must not lengthen the normal <c>dotnet test</c> sweep.
/// Same skip-with-a-reason shape as <c>IntegrationFactAttribute</c>.
/// </summary>
public sealed class BenchmarkFactAttribute : FactAttribute
{
	public const string EnableVariable = "CRABCOMMANDER_BENCHMARKS";

	/// <summary>
	/// <paramref name="requirements"/> reuses the integration checks, so a benchmark that needs dropbear
	/// on the machine skips with the same actionable reason instead of failing.
	/// </summary>
	public BenchmarkFactAttribute(IntegrationRequirements requirements = IntegrationRequirements.None)
	{
		// Generous: a 10k/100k corpus plus slow-link or remote deploy, measured repeatedly.
		Timeout = 900_000;

		if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
		{
			Skip = $"Benchmarks are opt-in and report only: set {EnableVariable}=1 to run them. " +
				"See docs/benchmark-runs/README.md for what each number means.";
		}
		else if (requirements.HasFlag(IntegrationRequirements.Dropbear) && DropbearServerFixture.LocateDropbear() is null)
		{
			Skip = DropbearServerFixture.DropbearMissingReason;
		}
		else if (requirements.HasFlag(IntegrationRequirements.SftpHelper) &&
			DropbearServerFixture.LocateSftpServer().Length == 0)
		{
			Skip = "dropbear on this machine has no usable sftp helper; set $DROPBEAR_SFTPSERVER to override.";
		}
		else if (requirements.HasFlag(IntegrationRequirements.ServerBinary) && !ServerBinary.IsAvailable)
		{
			Skip = ServerBinary.SkipReason;
		}
	}
}
