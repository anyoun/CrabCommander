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
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Search;

namespace CrabCommander.Tests.Search;

public sealed class ExternalProcessRunnerTests
{
    [Fact]
    public async Task RunCaptureAsync_NonExistentBinary_ReturnsStartFailed()
    {
        var result = await ExternalProcessRunner.Shared.RunCaptureAsync(
            "crabcommander-nonexistent-binary-9a8b7c",
            ["--version"],
            TimeSpan.FromSeconds(2));

        Assert.True(result.StartFailed);
        Assert.Equal(-1, result.ExitCode);
    }

    [Fact]
    public async Task StreamNullDelimitedAsync_StreamsItemsAndStopsAtLimit()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var items = new List<string>();
        NullDelimitedStreamOutcome? outcome = null;

        await foreach (var entry in ExternalProcessRunner.Shared.StreamNullDelimitedAsync(
            "/usr/bin/printf",
            ["--", @"%s\0%s\0%s\0%s\0", "alpha", "beta", "gamma", "delta"],
            maxItems: 2,
            TimeSpan.FromSeconds(5)))
        {
            if (entry.FinalOutcome is not null)
            {
                outcome = entry.FinalOutcome;
            }
            else if (entry.Value is not null)
            {
                items.Add(entry.Value);
            }
        }

        Assert.Equal(["alpha", "beta"], items);
        Assert.NotNull(outcome);
        Assert.True(outcome!.LimitReached);
    }

    [Fact]
    public async Task StreamNullDelimitedAsync_PassesDashTokensLiterallyWithoutShellInterpretation()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var items = new List<string>();
        await foreach (var entry in ExternalProcessRunner.Shared.StreamNullDelimitedAsync(
            "/usr/bin/printf",
            ["--", @"%s\0", "-regex;echo PWNED"],
            maxItems: 10,
            TimeSpan.FromSeconds(5)))
        {
            if (entry.Value is not null)
            {
                items.Add(entry.Value);
            }
        }

        Assert.Equal(["-regex;echo PWNED"], items);
    }

    [Fact]
    public async Task StreamNullDelimitedAsync_HonorsCancellationAndKillsProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in ExternalProcessRunner.Shared.StreamNullDelimitedAsync(
                "/bin/sh",
                ["-c", "sleep 30"],
                maxItems: 10,
                TimeSpan.FromSeconds(10),
                cts.Token))
            {
            }
        });
    }

    [Fact]
    public async Task StreamNullDelimitedAsync_DiscardsOversizedTokenWithoutSplicingIntoNext()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var items = new List<string>();
        await foreach (var entry in ExternalProcessRunner.Shared.StreamNullDelimitedAsync(
            "/bin/sh",
            ["-c", "head -c 70000 /dev/zero | tr '\\0' 'a'; printf '\\0clean-next\\0'"],
            maxItems: 10,
            TimeSpan.FromSeconds(5)))
        {
            if (entry.Value is not null)
            {
                items.Add(entry.Value);
            }
        }

        Assert.Equal(["clean-next"], items);
    }

    [Fact]
    public async Task StreamNullDelimitedAsync_PreservesExitCodeAndStderrAfterNormalStdoutEof()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        NullDelimitedStreamOutcome? outcome = null;
        await foreach (var entry in ExternalProcessRunner.Shared.StreamNullDelimitedAsync(
            "/bin/sh",
            ["-c", "exec 1>&-; sleep 0.1; printf 'db missing\\n' >&2; exit 1"],
            maxItems: 10,
            TimeSpan.FromSeconds(5)))
        {
            if (entry.FinalOutcome is not null)
            {
                outcome = entry.FinalOutcome;
            }
        }

        Assert.NotNull(outcome);
        Assert.Equal(1, outcome!.ExitCode);
        Assert.Contains("db missing", outcome.StdErr);
        Assert.False(outcome.LimitReached);
        Assert.False(outcome.TimedOut);
    }
}
