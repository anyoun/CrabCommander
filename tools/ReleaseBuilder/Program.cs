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

using CrabCommander.ReleaseBuilder;

if (!ReleaseOptions.TryParse(args, out var options, out var error))
{
	Console.Error.WriteLine(error);
	Console.Error.WriteLine(ReleaseOptions.UsageText);
	return 1;
}

if (options.ShowHelp)
{
	Console.WriteLine(ReleaseOptions.UsageText);
	return 0;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
	e.Cancel = true;
	cts.Cancel();
};

var repoRoot = ReleasePipeline.FindRepoRoot();
var pipeline = new ReleasePipeline(repoRoot, options);
return await pipeline.ExecuteAsync(cts.Token);
