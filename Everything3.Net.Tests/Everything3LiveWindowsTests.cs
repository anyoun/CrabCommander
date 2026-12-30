// SPDX-License-Identifier: MIT

using Everything3.Net.Transport;

namespace Everything3.Net.Tests;

/// <summary>
/// Skips live Everything 1.5 named-pipe tests on non-Windows hosts or when no Everything 1.5
/// IPC pipe is running (unless <c>EVERYTHING3_LIVE_TEST=1</c> forces execution).
/// </summary>
public sealed class Everything3LiveWindowsFactAttribute : FactAttribute
{
    public Everything3LiveWindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Live Everything 1.5 IPC tests require Windows.";
            return;
        }

        if (string.Equals(Environment.GetEnvironmentVariable("EVERYTHING3_LIVE_TEST"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var hasPipe = false;
        foreach (var instance in new string?[] { null, "1.5a" })
        {
            foreach (var pipeName in NamedPipeEverything3Transport.GetCandidatePipeNames(instance))
            {
                if (File.Exists($@"\\.\pipe\{pipeName}"))
                {
                    hasPipe = true;
                    break;
                }
            }

            if (hasPipe)
            {
                break;
            }
        }

        if (!hasPipe)
        {
            Skip = "No running Everything 1.5 named pipe detected (set EVERYTHING3_LIVE_TEST=1 to force).";
        }
    }
}

/// <summary>
/// Live integration smoke test for Windows Everything 1.5 Beta (unnamed) or Alpha ("1.5a") instances.
/// </summary>
public sealed class Everything3LiveWindowsTests
{
    [Everything3LiveWindowsFact]
    public async Task ConnectAndQuery_WhenWindowsEverything15Running_ReturnsResults()
    {
        Everything3Client? client = null;
        foreach (var instance in new string?[] { null, "1.5a" })
        {
            try
            {
                client = await Everything3Client.ConnectAsync(instance, TimeSpan.FromMilliseconds(500));
                break;
            }
            catch (Everything3Exception ex) when (ex.ErrorCode == Everything3ErrorCode.IpcPipeNotFound)
            {
            }
        }

        Assert.NotNull(client);
        await using (client!)
        {
            var pipeVersion = await client.GetIpcPipeVersionAsync();
            Assert.True(pipeVersion >= 1);

            var version = await client.GetVersionAsync();
            Assert.True(version.Major >= 1);

            var dbLoaded = await client.IsDbLoadedAsync();
            Assert.True(dbLoaded);

            var state = new Everything3SearchState
            {
                SearchText = "notepad.exe",
                ViewportCount = 20,
            };
            state.AddPropertyRequest(Everything3PropertyId.Name)
                 .AddPropertyRequest(Everything3PropertyId.Path)
                 .AddPropertyRequest(Everything3PropertyId.FullPathAndName)
                 .AddPropertyRequest(Everything3PropertyId.Size)
                 .AddPropertyRequest(Everything3PropertyId.DateModified);

            var results = await client.SearchAsync(state);
            Assert.NotNull(results);
            Assert.NotEmpty(results.Items);
            Assert.All(results.Items, item =>
            {
                Assert.False(string.IsNullOrWhiteSpace(item.GetName()));
                Assert.False(string.IsNullOrWhiteSpace(item.GetFullPathAndName()));
            });

            var folderState = new Everything3SearchState
            {
                SearchText = "Windows",
                FoldersOnly = true,
                ViewportCount = 10,
            };
            folderState.AddPropertyRequest(Everything3PropertyId.Name)
                       .AddPropertyRequest(Everything3PropertyId.FullPathAndName);

            var folderResults = await client.SearchAsync(folderState);
            Assert.NotNull(folderResults);
            Assert.NotEmpty(folderResults.Items);
            Assert.All(folderResults.Items, item => Assert.True(item.IsFolder));
        }

        var missingEx = await Assert.ThrowsAsync<Everything3Exception>(
            () => Everything3Client.ConnectAsync("cc-nonexistent-live-test-instance", TimeSpan.FromMilliseconds(500)));
        Assert.Equal(Everything3ErrorCode.IpcPipeNotFound, missingEx.ErrorCode);
    }
}
