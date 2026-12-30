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
using CrabCommander.Common.Search;
using CrabCommander.Common.Settings;
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.Tests.Search;

public sealed class JumpFrecencyTests
{
    [Fact]
    public void JumpFrecencyStore_PartitionsAllVsThisFolder_AndDecaysByRecency()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cc-jump-frecency-{Guid.NewGuid():N}.db");
        try
        {
            var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
            var clock = now;
            var dbOpts = new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={dbPath}").Options;
            var store = new JumpFrecencyStore(() => new SettingsDbContext(dbOpts), () => clock);

            // Global All visit
            store.RecordVisit("local", JumpScopeMode.All, "/repoA", "/global/notes");
            // Older visits inside repoA (14 days ago -> half weight)
            clock = now.AddDays(-28);
            store.RecordVisit("local", JumpScopeMode.ThisFolder, "/repoA", "/repoA/old.cs");
            store.RecordVisit("local", JumpScopeMode.ThisFolder, "/repoA", "/repoA/old.cs");

            // Recent visit inside repoA
            clock = now;
            store.RecordVisit("local", JumpScopeMode.ThisFolder, "/repoA", "/repoA/recent.cs");
            // Separate project repoB must not pollute repoA
            store.RecordVisit("local", JumpScopeMode.ThisFolder, "/repoB", "/repoB/other.cs");

            var allEntries = store.GetEntries("local", JumpScopeMode.All, "/repoB");
            Assert.Single(allEntries);
            Assert.Equal("/global/notes", allEntries[0].TargetPath);
            Assert.Equal(string.Empty, allEntries[0].ScopeRoot);

            var repoAEntries = store.GetEntries("local", JumpScopeMode.ThisFolder, "/repoA");
            Assert.Equal(2, repoAEntries.Count);
            Assert.Equal("/repoA/recent.cs", repoAEntries[0].TargetPath);
            Assert.Equal("/repoA/old.cs", repoAEntries[1].TargetPath);

            var repoBEntries = store.GetEntries("local", JumpScopeMode.ThisFolder, "/repoB");
            Assert.Single(repoBEntries);
            Assert.Equal("/repoB/other.cs", repoBEntries[0].TargetPath);

            store.RemoveTarget("local", "/repoA/recent.cs");
            Assert.Single(store.GetEntries("local", JumpScopeMode.ThisFolder, "/repoA"));

            store.RecordVisit("local", JumpScopeMode.All, "/repoA", "/repoA/src", isDirectory: true);
            var folderRec = store.GetEntries("local", JumpScopeMode.All, "/repoA")[0];
            Assert.True(folderRec.TargetPath == "/repoA/src" ? folderRec.IsDirectory : store.GetEntries("local", JumpScopeMode.All, "/repoA")[1].IsDirectory);
        }
        finally
        {
            TryDelete(dbPath);
        }
    }

    [Fact]
    public void JumpNoiseFilter_IgnoresDefaultVcsBuildAndSystemPaths()
    {
        var filter = JumpNoiseFilter.Default;

        Assert.True(filter.IsIgnored("/home/user/app/node_modules/lodash/index.js"));
        Assert.True(filter.IsIgnored("/home/user/app/.git/HEAD"));
        Assert.True(filter.IsIgnored("/home/user/app/bin/Debug/net10.0"));
        Assert.True(filter.IsIgnored("/usr/lib/x86_64-linux-gnu/libc.so"));
        Assert.True(filter.IsIgnored(@"C:\Windows\WinSxS\amd64_foo"));
        Assert.False(filter.IsIgnored("/home/user/app/UI/ViewModels/MainViewModel.cs"));
        Assert.False(filter.IsIgnored("/home/user/app/binary_parser.cs"));
    }

    private static void TryDelete(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                if (File.Exists(path + suffix))
                {
                    File.Delete(path + suffix);
                }
            }
            catch
            {
            }
        }
    }
}
