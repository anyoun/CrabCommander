// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using Everything3.Net.Protocol;
using Everything3.Net.Transport;

namespace Everything3.Net.Tests;

public sealed class Everything3WireCodecTests
{
    [Fact]
    public void NamedPipeNames_FormatDefaultSessionAndInstanceCorrectly()
    {
        Assert.Equal("Everything IPC", NamedPipeEverything3Transport.ResolvePipeName(null));
        Assert.Equal("Everything IPC", NamedPipeEverything3Transport.ResolvePipeName("   "));
        Assert.Equal("Everything IPC (1.5a)", NamedPipeEverything3Transport.ResolvePipeName("1.5a"));
        Assert.Equal("Everything IPC (foo%25bar%3Abaz)", NamedPipeEverything3Transport.ResolvePipeName("foo%bar:baz"));
        Assert.Equal("Everything IPC Session 2", NamedPipeEverything3Transport.ResolvePipeName(null, sessionId: 2));
        Assert.Equal("Everything IPC Session 2 (1.5a)", NamedPipeEverything3Transport.ResolvePipeName("1.5a", sessionId: 2));

        var candidates = NamedPipeEverything3Transport.GetCandidatePipeNames("1.5a", sessionId: 3);
        Assert.Equal(["Everything IPC Session 3 (1.5a)", "Everything IPC (1.5a)"], candidates);
    }

    [Fact]
    public async Task Client_HandshakeVersionAndDbLoaded_RoundTripOverDuplexStream()
    {
        await using var harness = new DuplexTestHarness(async (command, _, serverStream, ct) =>
        {
            var payload = command switch
            {
                IpcCommandCode.GetIpcPipeVersion => IpcWireCodec.EncodeUInt32(1),
                IpcCommandCode.GetMajorVersion => IpcWireCodec.EncodeUInt32(1),
                IpcCommandCode.GetMinorVersion => IpcWireCodec.EncodeUInt32(5),
                IpcCommandCode.GetRevision => IpcWireCodec.EncodeUInt32(0),
                IpcCommandCode.GetBuildNumber => IpcWireCodec.EncodeUInt32(1383),
                IpcCommandCode.IsDbLoaded => IpcWireCodec.EncodeBool(true),
                _ => throw new InvalidOperationException($"Unexpected command {command}"),
            };
            await IpcWireCodec.WriteFrameAsync(serverStream, (uint)IpcResponseCode.Ok, payload, ct);
        });

        await using var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());

        Assert.Equal(1u, await client.GetIpcPipeVersionAsync());
        Assert.Equal(new Version(1, 5, 0, 1383), await client.GetVersionAsync());
        Assert.True(await client.IsDbLoadedAsync());
    }

    [Fact]
    public async Task Client_SearchAsync_PreservesAllFlagsSortsPropertiesAndMultiFrameReassembly()
    {
        Everything3SearchState? capturedRequest = null;
        var modifiedUtc = new DateTime(2026, 12, 15, 18, 42, 0, DateTimeKind.Utc);
        var createdUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        await using var harness = new DuplexTestHarness(async (command, reqPayload, serverStream, ct) =>
        {
            Assert.Equal(IpcCommandCode.Search, command);
            capturedRequest = IpcWireCodec.DecodeSearchRequest(reqPayload);

            var response = new Everything3ResultList(
                totalFolderCount: 1,
                totalFileCount: 1,
                viewportOffset: capturedRequest.ViewportOffset,
                viewportCount: capturedRequest.ViewportCount,
                items:
                [
                    new Everything3ResultItem(
                        isFolder: false,
                        new Dictionary<Everything3PropertyId, object?>
                        {
                            [Everything3PropertyId.Name] = "App.cs",
                            [Everything3PropertyId.Path] = @"C:\src\Crab",
                            [Everything3PropertyId.FullPathAndName] = @"C:\src\Crab\App.cs",
                            [Everything3PropertyId.Size] = 4096L,
                            [Everything3PropertyId.DateModified] = modifiedUtc,
                            [Everything3PropertyId.DateCreated] = createdUtc,
                            [Everything3PropertyId.Attributes] = 0x20u,
                        }),
                    new Everything3ResultItem(
                        isFolder: true,
                        new Dictionary<Everything3PropertyId, object?>
                        {
                            [Everything3PropertyId.Name] = "日本語",
                            [Everything3PropertyId.Path] = @"C:\src",
                        }),
                ]);

            var encoded = IpcWireCodec.EncodeSearchResponse(response);
            var splitAt = encoded.Length / 2;

            await IpcWireCodec.WriteFrameAsync(serverStream, (uint)IpcResponseCode.OkMoreData, encoded.AsMemory(0, splitAt), ct);
            await IpcWireCodec.WriteFrameAsync(serverStream, (uint)IpcResponseCode.Ok, encoded.AsMemory(splitAt), ct);
        });

        var state = new Everything3SearchState
        {
            SearchText = "App ext:cs",
            MatchCase = true,
            MatchWholeWord = true,
            MatchPath = true,
            MatchDiacritics = true,
            MatchPrefix = true,
            MatchSuffix = true,
            IgnorePunctuation = true,
            IgnoreWhitespace = true,
            Regex = true,
            FoldersOnly = false,
            FilesOnly = false,
            ViewportOffset = 10,
            ViewportCount = 250,
        };
        state.AddSort(Everything3PropertyId.DateModified, ascending: false)
             .AddSort(Everything3PropertyId.Name, ascending: true)
             .AddPropertyRequest(Everything3PropertyId.Name)
             .AddPropertyRequest(Everything3PropertyId.Path)
             .AddPropertyRequest(Everything3PropertyId.FullPathAndName)
             .AddPropertyRequest(Everything3PropertyId.Size)
             .AddPropertyRequest(Everything3PropertyId.DateModified)
             .AddPropertyRequest(Everything3PropertyId.Attributes);

        await using var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
        var results = await client.SearchAsync(state);

        Assert.NotNull(capturedRequest);
        Assert.Equal("App ext:cs", capturedRequest!.SearchText);
        Assert.True(capturedRequest.MatchCase);
        Assert.True(capturedRequest.MatchWholeWord);
        Assert.True(capturedRequest.MatchPath);
        Assert.True(capturedRequest.MatchDiacritics);
        Assert.True(capturedRequest.MatchPrefix);
        Assert.True(capturedRequest.MatchSuffix);
        Assert.True(capturedRequest.IgnorePunctuation);
        Assert.True(capturedRequest.IgnoreWhitespace);
        Assert.True(capturedRequest.Regex);
        Assert.False(capturedRequest.FoldersOnly);
        Assert.False(capturedRequest.FilesOnly);
        Assert.Equal(10u, capturedRequest.ViewportOffset);
        Assert.Equal(250u, capturedRequest.ViewportCount);
        Assert.Equal(2, capturedRequest.Sorts.Count);
        Assert.Equal(Everything3PropertyId.DateModified, capturedRequest.Sorts[0].PropertyId);
        Assert.Equal(Everything3SortDirection.Descending, capturedRequest.Sorts[0].Direction);
        Assert.Equal(Everything3PropertyId.Name, capturedRequest.Sorts[1].PropertyId);
        Assert.Equal(Everything3SortDirection.Ascending, capturedRequest.Sorts[1].Direction);
        Assert.Equal(6, capturedRequest.RequestedProperties.Count);

        Assert.Equal(1ul, results.TotalFolderCount);
        Assert.Equal(1ul, results.TotalFileCount);
        Assert.Equal(2ul, results.TotalItemCount);
        Assert.Equal(2, results.Items.Count);

        Assert.False(results.IsFolder(0));
        Assert.Equal("App.cs", results.GetName(0));
        Assert.Equal(@"C:\src\Crab", results.GetPath(0));
        Assert.Equal(@"C:\src\Crab\App.cs", results.GetFullPathAndName(0));
        Assert.Equal(4096L, results.GetSize(0));
        Assert.Equal(modifiedUtc, results.GetDateModifiedUtc(0));
        Assert.Equal(createdUtc, results.Items[0].GetDateCreatedUtc());
        Assert.Equal(0x20u, results.GetAttributes(0));

        Assert.True(results.IsFolder(1));
        Assert.Equal("日本語", results.GetName(1));
        Assert.Equal(@"C:\src\日本語", results.GetFullPathAndName(1));
    }

    [Theory]
    [InlineData(IpcResponseCode.BadRequest, Everything3ErrorCode.BadRequest)]
    [InlineData(IpcResponseCode.Cancelled, Everything3ErrorCode.Cancelled)]
    [InlineData(IpcResponseCode.NotFound, Everything3ErrorCode.PropertyNotFound)]
    [InlineData(IpcResponseCode.OutOfMemory, Everything3ErrorCode.Server)]
    [InlineData(IpcResponseCode.InvalidCommand, Everything3ErrorCode.InvalidCommand)]
    [InlineData((IpcResponseCode)999, Everything3ErrorCode.BadResponse)]
    public async Task Client_MapsServerErrorResponsesToExpectedErrorCode(
        IpcResponseCode serverResponse,
        Everything3ErrorCode expectedError)
    {
        await using var harness = new DuplexTestHarness(async (_, _, serverStream, ct) =>
        {
            var errBytes = Encoding.UTF8.GetBytes("synthetic failure");
            await IpcWireCodec.WriteFrameAsync(serverStream, (uint)serverResponse, errBytes, ct);
        });

        await using var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
        var ex = await Assert.ThrowsAsync<Everything3Exception>(() => client.IsDbLoadedAsync());
        Assert.Equal(expectedError, ex.ErrorCode);
        Assert.Contains("synthetic failure", ex.Message);
    }

    [Fact]
    public async Task WireCodec_RejectsOversizedFrameHeader()
    {
        var header = new byte[IpcProtocolConstants.FrameHeaderSizeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), (uint)IpcResponseCode.Ok);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)IpcProtocolConstants.MaxFramePayloadBytes + 1u);

        using var ms = new MemoryStream(header);
        var ex = await Assert.ThrowsAsync<Everything3Exception>(
            async () => await IpcWireCodec.ReadFrameAsync(ms));
        Assert.Equal(Everything3ErrorCode.Server, ex.ErrorCode);
    }

    [Fact]
    public async Task WireCodec_ThrowsDisconnectedOnTruncatedStream()
    {
        using var ms = new MemoryStream([1, 2, 3]);
        var ex = await Assert.ThrowsAsync<Everything3Exception>(
            async () => await IpcWireCodec.ReadFrameAsync(ms));
        Assert.Equal(Everything3ErrorCode.Disconnected, ex.ErrorCode);
    }

    [Fact]
    public async Task Client_HonorsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        var serverSawRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = new DuplexTestHarness(async (_, _, _, ct) =>
        {
            serverSawRequest.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        });

        await using var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
        var call = client.IsDbLoadedAsync(cts.Token);
        await serverSawRequest.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public void SearchState_CloneProducesIndependentCopy()
    {
        var original = new Everything3SearchState { SearchText = "hello", MatchCase = true };
        original.AddSort(Everything3PropertyId.Size, ascending: false);
        original.AddPropertyRequest(Everything3PropertyId.Name);

        var clone = original.Clone();
        clone.SearchText = "world";
        clone.AddSort(Everything3PropertyId.Name, ascending: true);
        clone.AddPropertyRequest(Everything3PropertyId.Path);

        Assert.Equal("hello", original.SearchText);
        Assert.Single(original.Sorts);
        Assert.Single(original.RequestedProperties);
    }

    [Theory]
    [InlineData(@"a\b")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("bad\0name")]
    [InlineData("bad\nname")]
    public void NamedPipeTransport_RejectsInvalidInstanceNames(string invalidName)
    {
        Assert.Throws<ArgumentException>(() => new NamedPipeEverything3Transport(invalidName));
        Assert.Throws<ArgumentException>(() => NamedPipeEverything3Transport.ResolvePipeName(invalidName));
        Assert.Throws<ArgumentException>(() => NamedPipeEverything3Transport.GetCandidatePipeNames(invalidName));
    }

    [Fact]
    public async Task Client_MidFlightCancellation_FaultsTransportSoReuseThrowsDisconnected()
    {
        using var cts = new CancellationTokenSource();
        var serverSawRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = new DuplexTestHarness(async (_, _, _, ct) =>
        {
            serverSawRequest.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        });

        await using var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
        var call = client.IsDbLoadedAsync(cts.Token);
        await serverSawRequest.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.False(client.IsConnected);

        var ex = await Assert.ThrowsAsync<Everything3Exception>(() => client.IsDbLoadedAsync());
        Assert.Equal(Everything3ErrorCode.Disconnected, ex.ErrorCode);
    }

    [Fact]
    public async Task Client_DisposeAsync_UnblocksPendingReadAndRejectsSubsequentCalls()
    {
        var serverSawRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = new DuplexTestHarness(async (_, _, _, ct) =>
        {
            serverSawRequest.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        });

        var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
        var call = client.IsDbLoadedAsync();
        await serverSawRequest.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => call);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.IsDbLoadedAsync());
    }

    [Fact]
    public async Task Client_ConnectWithTransportAsync_DisposesTransportOnFailure()
    {
        var transport = new FailingConnectTransport();
        await Assert.ThrowsAsync<Everything3Exception>(
            () => Everything3Client.ConnectWithTransportAsync(transport));
        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task WireCodec_RejectsExcessiveZeroLengthOkMoreDataFrames()
    {
        using var ms = new MemoryStream();
        for (var i = 0; i <= IpcProtocolConstants.MaxMoreDataFrames; i++)
        {
            await IpcWireCodec.WriteFrameAsync(ms, (uint)IpcResponseCode.OkMoreData, ReadOnlyMemory<byte>.Empty);
        }

        ms.Position = 0;
        var ex = await Assert.ThrowsAsync<Everything3Exception>(
            async () => await IpcWireCodec.ReadResponsePayloadAsync(ms));
        Assert.Equal(Everything3ErrorCode.Server, ex.ErrorCode);
    }

    [Fact]
    public void WireCodec_AndResultItem_HandleBoundaryPropertyValues()
    {
        var response = new Everything3ResultList(
            totalFolderCount: 0,
            totalFileCount: 1,
            viewportOffset: 0,
            viewportCount: 1,
            items:
            [
                new Everything3ResultItem(
                    isFolder: false,
                    new Dictionary<Everything3PropertyId, object?>
                    {
                        [Everything3PropertyId.DateModified] = DateTime.MinValue,
                        [Everything3PropertyId.DateCreated] = ulong.MaxValue,
                        [Everything3PropertyId.Size] = ulong.MaxValue,
                        [Everything3PropertyId.Attributes] = 0x20u,
                    }),
            ]);

        var decoded = IpcWireCodec.DecodeSearchResponse(IpcWireCodec.EncodeSearchResponse(response));
        var item = Assert.Single(decoded.Items);
        Assert.Null(item.GetDateModifiedUtc());
        Assert.Null(item.GetDateCreatedUtc());
        Assert.Null(item.GetSize());
        Assert.Equal(0x20u, item.GetAttributes());

        var hugeSizeItem = new Everything3ResultItem(
            isFolder: false,
            new Dictionary<Everything3PropertyId, object?>
            {
                [Everything3PropertyId.Size] = (ulong)long.MaxValue + 1UL,
            });
        Assert.Null(hugeSizeItem.GetSize());
    }

    [Fact]
    public async Task Client_ConnectAsyncWithFactory_SucceedsAndDisposesOnFailure()
    {
        await using var harness = new DuplexTestHarness(async (command, _, serverStream, ct) =>
        {
            Assert.Equal(IpcCommandCode.IsDbLoaded, command);
            await IpcWireCodec.WriteFrameAsync(serverStream, (uint)IpcResponseCode.Ok, IpcWireCodec.EncodeBool(true), ct);
        });

        var successFactory = new DelegateTransportFactory(_ => harness.CreateClientTransport());
        await using (var client = await Everything3Client.ConnectAsync(successFactory, instanceName: "1.5a"))
        {
            Assert.True(await client.IsDbLoadedAsync());
        }

        FailingConnectTransport? created = null;
        var failingFactory = new DelegateTransportFactory(_ =>
        {
            created = new FailingConnectTransport();
            return created;
        });
        await Assert.ThrowsAsync<Everything3Exception>(() => Everything3Client.ConnectAsync(failingFactory));
        Assert.NotNull(created);
        Assert.True(created!.Disposed);
    }

    [Fact]
    public async Task Client_MidStreamFramingAndEofErrors_FaultTransport_WhileServerErrorKeepsItConnected()
    {
        // Stream-aligned server error leaves client connected and reusable.
        var callIndex = 0;
        await using (var harness = new DuplexTestHarness(async (_, _, serverStream, ct) =>
        {
            if (Interlocked.Increment(ref callIndex) == 1)
            {
                await IpcWireCodec.WriteFrameAsync(serverStream, (uint)IpcResponseCode.BadRequest, Encoding.UTF8.GetBytes("bad query"), ct);
            }
            else
            {
                await IpcWireCodec.WriteFrameAsync(serverStream, (uint)IpcResponseCode.Ok, IpcWireCodec.EncodeBool(true), ct);
            }
        }))
        {
            await using var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
            var err = await Assert.ThrowsAsync<Everything3Exception>(() => client.IsDbLoadedAsync());
            Assert.Equal(Everything3ErrorCode.BadRequest, err.ErrorCode);
            Assert.True(client.IsConnected);
            Assert.True(await client.IsDbLoadedAsync());
        }

        // Oversized response frame faults transport.
        await using (var harness = new DuplexTestHarness(async (_, _, serverStream, ct) =>
        {
            var header = new byte[IpcProtocolConstants.FrameHeaderSizeBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), (uint)IpcResponseCode.Ok);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)IpcProtocolConstants.MaxFramePayloadBytes + 1u);
            await serverStream.WriteAsync(header, ct);
        }))
        {
            await using var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
            var err = await Assert.ThrowsAsync<Everything3Exception>(() => client.IsDbLoadedAsync());
            Assert.Equal(Everything3ErrorCode.Server, err.ErrorCode);
            Assert.False(client.IsConnected);
            var reuseErr = await Assert.ThrowsAsync<Everything3Exception>(() => client.IsDbLoadedAsync());
            Assert.Equal(Everything3ErrorCode.Disconnected, reuseErr.ErrorCode);
        }

        // Truncated EOF faults transport.
        await using (var harness = new DuplexTestHarness(async (_, _, serverStream, ct) =>
        {
            await serverStream.WriteAsync(new byte[] { 1, 2, 3 }, ct);
            if (serverStream is InMemoryDuplexStream duplex)
            {
                duplex.CompleteWrites();
            }
        }))
        {
            await using var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
            var err = await Assert.ThrowsAsync<Everything3Exception>(() => client.IsDbLoadedAsync());
            Assert.Equal(Everything3ErrorCode.Disconnected, err.ErrorCode);
            Assert.False(client.IsConnected);
        }

        // Excessive OkMoreData frames fault transport.
        await using (var harness = new DuplexTestHarness(async (_, _, serverStream, ct) =>
        {
            for (var i = 0; i <= IpcProtocolConstants.MaxMoreDataFrames; i++)
            {
                await IpcWireCodec.WriteFrameAsync(serverStream, (uint)IpcResponseCode.OkMoreData, ReadOnlyMemory<byte>.Empty, ct);
            }
        }))
        {
            await using var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
            var err = await Assert.ThrowsAsync<Everything3Exception>(() => client.IsDbLoadedAsync());
            Assert.Equal(Everything3ErrorCode.Server, err.ErrorCode);
            Assert.False(client.IsConnected);
        }
    }

    [Fact]
    public async Task Client_DisposeAsync_TranslatesIoExceptionAndEofToObjectDisposedException()
    {
        // IOException path
        var ioEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ioRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ioStream = new SignalingFaultStream(ioEntered, ioRelease, throwIoOnRelease: true);
        var ioClient = await Everything3Client.ConnectWithTransportAsync(new MemoryTransport(ioStream));
        var ioCall = ioClient.IsDbLoadedAsync();
        await ioEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var ioDispose = ioClient.DisposeAsync().AsTask();
        ioRelease.TrySetResult();
        await ioDispose.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => ioCall);

        // EOF (0 bytes) path
        var eofEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eofRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eofStream = new SignalingFaultStream(eofEntered, eofRelease, throwIoOnRelease: false);
        var eofClient = await Everything3Client.ConnectWithTransportAsync(new MemoryTransport(eofStream));
        var eofCall = eofClient.IsDbLoadedAsync();
        await eofEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var eofDispose = eofClient.DisposeAsync().AsTask();
        eofRelease.TrySetResult();
        await eofDispose.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => eofCall);
    }

    [Fact]
    public async Task NamedPipeTransport_ConnectCandidates_PreservesAccessDeniedRetriesBusyAndFallsBack()
    {
        // Candidate 0 throws UnauthorizedAccessException, candidate 1 times out -> preserves UnauthorizedAccessException.
        var attempted = new List<string>();
        var ex = await Assert.ThrowsAsync<Everything3Exception>(async () =>
            await NamedPipeEverything3Transport.ConnectCandidatesAsync<int>(
                ["Everything IPC Session 1", "Everything IPC"],
                instanceName: null,
                timeout: TimeSpan.FromMilliseconds(200),
                (pipeName, _, _) =>
                {
                    if (pipeName == "Everything IPC Session 1")
                    {
                        throw new UnauthorizedAccessException("elevated");
                    }

                    throw new TimeoutException("missing fallback");
                },
                attempted.Add,
                CancellationToken.None));
        Assert.Equal(Everything3ErrorCode.IpcPipeNotFound, ex.ErrorCode);
        Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
        Assert.Contains("elevation", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["Everything IPC Session 1", "Everything IPC"], attempted);

        // ERROR_PIPE_BUSY retry succeeds.
        var busyAttempts = 0;
        var busyResult = await NamedPipeEverything3Transport.ConnectCandidatesAsync<string>(
            ["Everything IPC"],
            instanceName: null,
            timeout: TimeSpan.FromMilliseconds(500),
            (pipeName, _, _) =>
            {
                busyAttempts++;
                if (busyAttempts < 2)
                {
                    throw new IOException("pipe busy") { HResult = unchecked((int)0x800700E7) };
                }

                return ValueTask.FromResult(pipeName);
            },
            onCandidateAttempt: null,
            CancellationToken.None);
        Assert.Equal("Everything IPC", busyResult);
        Assert.Equal(2, busyAttempts);

        // Timeout on candidate 0 falls back cleanly to candidate 1.
        var fallbackResult = await NamedPipeEverything3Transport.ConnectCandidatesAsync<string>(
            ["Everything IPC Session 2", "Everything IPC"],
            instanceName: null,
            timeout: TimeSpan.FromMilliseconds(500),
            (pipeName, _, _) =>
                pipeName == "Everything IPC Session 2"
                    ? throw new OperationCanceledException("attempt timed out")
                    : ValueTask.FromResult(pipeName),
            onCandidateAttempt: null,
            CancellationToken.None);
        Assert.Equal("Everything IPC", fallbackResult);
    }

    [Fact]
    public async Task WireCodec_EnforcesSortPropertyItemAndMultiFrameByteCaps()
    {
        // DecodeSearchRequest > 64 sorts: flags[4] + searchLenVlq[1=0] + offset[8] + count[8] + sortCountVlq[1=65]
        var tooManySorts = new byte[4 + 1 + 8 + 8 + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(tooManySorts.AsSpan(0, 4), (uint)IpcSearchFlags.Is64Bit);
        tooManySorts[21] = 65;
        var sortEx = Assert.Throws<Everything3Exception>(() => IpcWireCodec.DecodeSearchRequest(tooManySorts));
        Assert.Equal(Everything3ErrorCode.BadRequest, sortEx.ErrorCode);

        // DecodeSearchRequest > 256 properties: sortCount=0 at 21, propCount=257 encoded as VLQ [0xFF, 0x02, 0x00]
        var tooManyReqProps = new byte[4 + 1 + 8 + 8 + 1 + 3];
        BinaryPrimitives.WriteUInt32LittleEndian(tooManyReqProps.AsSpan(0, 4), (uint)IpcSearchFlags.Is64Bit);
        tooManyReqProps[22] = 0xFF;
        tooManyReqProps[23] = 0x02;
        tooManyReqProps[24] = 0x00;
        var reqPropEx = Assert.Throws<Everything3Exception>(() => IpcWireCodec.DecodeSearchRequest(tooManyReqProps));
        Assert.Equal(Everything3ErrorCode.BadRequest, reqPropEx.ErrorCode);

        // DecodeSearchResponse > 100_000 items (64-bit header: valid_flags[4] + folders[8] + files[8] + offset[8] + count[8] + sortCount[1] + propCount[1])
        var tooManyItems = new byte[4 + 8 + 8 + 8 + 8 + 1 + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(tooManyItems.AsSpan(0, 4), (uint)IpcSearchFlags.Is64Bit);
        BinaryPrimitives.WriteUInt64LittleEndian(tooManyItems.AsSpan(28, 8), 100_001UL);
        var itemEx = Assert.Throws<Everything3Exception>(() => IpcWireCodec.DecodeSearchResponse(tooManyItems));
        Assert.Equal(Everything3ErrorCode.Server, itemEx.ErrorCode);

        // DecodeSearchResponse > 256 properties (propCount=257 -> VLQ [0xFF, 0x02, 0x00])
        var tooManyRespProps = new byte[4 + 8 + 8 + 8 + 8 + 1 + 3];
        BinaryPrimitives.WriteUInt32LittleEndian(tooManyRespProps.AsSpan(0, 4), (uint)IpcSearchFlags.Is64Bit);
        tooManyRespProps[37] = 0xFF;
        tooManyRespProps[38] = 0x02;
        tooManyRespProps[39] = 0x00;
        var respPropEx = Assert.Throws<Everything3Exception>(() => IpcWireCodec.DecodeSearchResponse(tooManyRespProps));
        Assert.Equal(Everything3ErrorCode.BadResponse, respPropEx.ErrorCode);

        // ReadResponsePayloadAsync multi-frame total byte limit overflow
        var frame1Header = new byte[IpcProtocolConstants.FrameHeaderSizeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(frame1Header.AsSpan(0, 4), (uint)IpcResponseCode.OkMoreData);
        BinaryPrimitives.WriteUInt32LittleEndian(frame1Header.AsSpan(4, 4), (uint)IpcProtocolConstants.MaxFramePayloadBytes);
        var frame2Header = new byte[IpcProtocolConstants.FrameHeaderSizeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(frame2Header.AsSpan(0, 4), (uint)IpcResponseCode.Ok);
        BinaryPrimitives.WriteUInt32LittleEndian(frame2Header.AsSpan(4, 4), 1u);
        var stream = new SyntheticMultiFrameStream(
            [frame1Header, new byte[IpcProtocolConstants.MaxFramePayloadBytes], frame2Header, [0x42]]);
        var overflowEx = await Assert.ThrowsAsync<Everything3Exception>(
            async () => await IpcWireCodec.ReadResponsePayloadAsync(stream));
        Assert.Equal(Everything3ErrorCode.Server, overflowEx.ErrorCode);
    }

    [Fact]
    public void ResultItem_GetFullPathAndName_HandlesEmptyPathAndTrailingSlash()
    {
        var emptyPath = new Everything3ResultItem(
            isFolder: false,
            new Dictionary<Everything3PropertyId, object?>
            {
                [Everything3PropertyId.Name] = "readme.md",
                [Everything3PropertyId.Path] = string.Empty,
            });
        Assert.Equal("readme.md", emptyPath.GetFullPathAndName());

        var trailingSlash = new Everything3ResultItem(
            isFolder: false,
            new Dictionary<Everything3PropertyId, object?>
            {
                [Everything3PropertyId.Name] = "readme.md",
                [Everything3PropertyId.Path] = @"C:\",
            });
        Assert.Equal(@"C:\readme.md", trailingSlash.GetFullPathAndName());
    }

    [Theory]
    [InlineData(0UL, new byte[] { 0x00 })]
    [InlineData(0xFEUL, new byte[] { 0xFE })]
    [InlineData(0xFFUL, new byte[] { 0xFF, 0x00, 0x00 })]
    [InlineData(0x100FDUL, new byte[] { 0xFF, 0xFE, 0xFF })]
    [InlineData(0x100FEUL, new byte[] { 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00 })]
    [InlineData(0x1000100FCUL, new byte[] { 0xFF, 0xFF, 0xFF, 0xFE, 0xFF, 0xFF, 0xFF })]
    [InlineData(0x1000100FDUL, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 })]
    public void WireCodec_VlqMatchesEverythingSdk3GoldenBytes(ulong value, byte[] expected)
    {
        Span<byte> buf = stackalloc byte[15];
        var written = IpcWireCodec.WriteVlq(buf, value);
        Assert.Equal(expected, buf[..written].ToArray());

        var decoded = IpcWireCodec.ReadVlq(expected, out var bytesRead);
        Assert.Equal(value, decoded);
        Assert.Equal(expected.Length, bytesRead);
    }

    [Fact]
    public void WireCodec_SearchRequestMatchesEverythingSdk3GoldenByteLayout()
    {
        var state = new Everything3SearchState
        {
            SearchText = "ab",
            MatchCase = true,
            Regex = true,
            ViewportOffset = 3,
            ViewportCount = 10,
        };
        state.AddSort(Everything3PropertyId.DateModified, ascending: false);
        state.AddPropertyRequest(Everything3PropertyId.Name);

        var bytes = IpcWireCodec.EncodeSearchRequest(state);
        // flags (MatchCase=0x1 | Regex=0x8 | Is64Bit=0x4000 = 0x4009)
        // search_len (2) + "ab"
        // viewport_offset (uint64 LE = 3)
        // viewport_count (uint64 LE = 10)
        // sort_count (1) + property_id (5) + sort_flags (1=descending)
        // property_request_count (1) + property_id (0) + request_flags (0)
        byte[] expected =
        [
            0x09, 0x40, 0x00, 0x00,
            0x02, (byte)'a', (byte)'b',
            0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x0A, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x01, 0x05, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
            0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        ];
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WireCodec_SearchResponseDecodes64BitAnd32BitHeadersAndTotalSize(bool is64Bit)
    {
        var list = new Everything3ResultList(
            totalFolderCount: 2,
            totalFileCount: 5,
            viewportOffset: 1,
            viewportCount: 1,
            items:
            [
                new Everything3ResultItem(
                    isFolder: false,
                    new Dictionary<Everything3PropertyId, object?>
                    {
                        [Everything3PropertyId.Name] = "notes.txt",
                        [Everything3PropertyId.Size] = 1234UL,
                    }),
            ],
            totalResultSize: 98765UL);

        var bytes = IpcWireCodec.EncodeSearchResponse(
            list,
            propertySchema:
            [
                new IpcPropertyDescriptor(Everything3PropertyId.Name, IpcPropertyRequestFlags.None, Everything3PropertyValueType.PStringStringReference),
                new IpcPropertyDescriptor(Everything3PropertyId.Size, IpcPropertyRequestFlags.None, Everything3PropertyValueType.UInt64),
            ],
            is64Bit: is64Bit);

        var decoded = IpcWireCodec.DecodeSearchResponse(bytes);
        Assert.Equal(2UL, decoded.TotalFolderCount);
        Assert.Equal(5UL, decoded.TotalFileCount);
        Assert.Equal(98765UL, decoded.TotalResultSize);
        Assert.Equal(1u, decoded.ViewportOffset);
        Assert.Equal(1u, decoded.ViewportCount);
        Assert.Single(decoded.Items);
        Assert.Equal("notes.txt", decoded.GetName(0));
        Assert.Equal(1234L, decoded.GetSize(0));
    }

    [Fact]
    public void WireCodec_IsDbLoadedRequiresFourByteDword_AndFindPropertyIsRawUtf8()
    {
        Assert.Equal([0x01, 0x00, 0x00, 0x00], IpcWireCodec.EncodeBool(true));
        Assert.Equal([0x00, 0x00, 0x00, 0x00], IpcWireCodec.EncodeBool(false));
        Assert.True(IpcWireCodec.DecodeBool([0x01, 0x00, 0x00, 0x00]));
        Assert.False(IpcWireCodec.DecodeBool([0x00, 0x00, 0x00, 0x00]));
        var shortBoolEx = Assert.Throws<Everything3Exception>(() => IpcWireCodec.DecodeBool([0x01]));
        Assert.Equal(Everything3ErrorCode.BadResponse, shortBoolEx.ErrorCode);
        var longBoolEx = Assert.Throws<Everything3Exception>(() => IpcWireCodec.DecodeBool([0x01, 0x00, 0x00, 0x00, 0x00]));
        Assert.Equal(Everything3ErrorCode.BadResponse, longBoolEx.ErrorCode);
        var shortUintEx = Assert.Throws<Everything3Exception>(() => IpcWireCodec.DecodeUInt32([0x01, 0x02]));
        Assert.Equal(Everything3ErrorCode.BadResponse, shortUintEx.ErrorCode);
        var longUintEx = Assert.Throws<Everything3Exception>(() => IpcWireCodec.DecodeUInt32([0x01, 0x00, 0x00, 0x00, 0x00]));
        Assert.Equal(Everything3ErrorCode.BadResponse, longUintEx.ErrorCode);

        Assert.Equal(Encoding.UTF8.GetBytes("System.Size"), IpcWireCodec.EncodeFindPropertyRequest("System.Size"));
        Assert.Equal(100u, (uint)IpcResponseCode.OkMoreData);
        Assert.Equal(200u, (uint)IpcResponseCode.Ok);
        Assert.Equal(7u, (uint)IpcCommandCode.Search);
    }

    [Fact]
    public void ResultItemAndWireCodec_MapInvalidFileAttributesMaxDwordToNull()
    {
        var item = new Everything3ResultItem(
            isFolder: false,
            new Dictionary<Everything3PropertyId, object?>
            {
                [Everything3PropertyId.Name] = "unknown.bin",
                [Everything3PropertyId.Attributes] = uint.MaxValue,
            });
        Assert.Null(item.GetAttributes());

        var list = new Everything3ResultList(0, 1, 0, 1, [item]);
        var encoded = IpcWireCodec.EncodeSearchResponse(
            list,
            propertySchema:
            [
                new IpcPropertyDescriptor(Everything3PropertyId.Name, IpcPropertyRequestFlags.None, Everything3PropertyValueType.PStringStringReference),
                new IpcPropertyDescriptor(Everything3PropertyId.Attributes, IpcPropertyRequestFlags.None, Everything3PropertyValueType.Dword),
            ],
            is64Bit: true);

        var decoded = IpcWireCodec.DecodeSearchResponse(encoded);
        Assert.Single(decoded.Items);
        Assert.Null(decoded.GetAttributes(0));
        Assert.Null(decoded.Items[0].Properties[Everything3PropertyId.Attributes]);

        // Round-trip null attributes back to uint.MaxValue sentinel and decode as null.
        var reencoded = IpcWireCodec.EncodeSearchResponse(
            decoded,
            propertySchema:
            [
                new IpcPropertyDescriptor(Everything3PropertyId.Name, IpcPropertyRequestFlags.None, Everything3PropertyValueType.PStringStringReference),
                new IpcPropertyDescriptor(Everything3PropertyId.Attributes, IpcPropertyRequestFlags.None, Everything3PropertyValueType.Dword),
            ],
            is64Bit: true);
        var redecoded = IpcWireCodec.DecodeSearchResponse(reencoded);
        Assert.Null(redecoded.GetAttributes(0));
    }

    [Theory]
    [InlineData(Everything3FoldersFirst.Ascending, IpcSearchFlags.FoldersFirstAscending)]
    [InlineData(Everything3FoldersFirst.Always, IpcSearchFlags.FoldersFirstAlways)]
    [InlineData(Everything3FoldersFirst.Never, IpcSearchFlags.FoldersFirstNever)]
    [InlineData(Everything3FoldersFirst.Descending, IpcSearchFlags.FoldersFirstDescending)]
    public void BuildAndApplySearchFlags_RoundTripsFoldersFirstAndAdditionalFlags(
        Everything3FoldersFirst foldersFirst,
        IpcSearchFlags expectedFolderFlag)
    {
        var state = new Everything3SearchState
        {
            FoldersFirst = foldersFirst,
            HideResultOmissions = true,
            SortMix = true,
            Force = true,
        };

        var flags = IpcWireCodec.BuildSearchFlags(state, include64BitFlag: true);
        Assert.Equal(expectedFolderFlag, flags & IpcSearchFlags.FoldersFirstMask);
        Assert.True((flags & IpcSearchFlags.HideResultOmissions) != 0);
        Assert.True((flags & IpcSearchFlags.SortMix) != 0);
        Assert.True((flags & IpcSearchFlags.Force) != 0);

        var roundTripped = new Everything3SearchState();
        IpcWireCodec.ApplySearchFlags(roundTripped, flags);
        Assert.Equal(foldersFirst, roundTripped.FoldersFirst);
        Assert.True(roundTripped.HideResultOmissions);
        Assert.True(roundTripped.SortMix);
        Assert.True(roundTripped.Force);
        Assert.True(roundTripped.Clone().HideResultOmissions);
        Assert.True(roundTripped.Clone().SortMix);
        Assert.True(roundTripped.Clone().Force);
        Assert.Equal(foldersFirst, roundTripped.Clone().FoldersFirst);

        var requestBytes = IpcWireCodec.EncodeSearchRequest(state);
        var encodedFlags = (IpcSearchFlags)BinaryPrimitives.ReadUInt32LittleEndian(requestBytes.AsSpan(0, 4));
        Assert.Equal(flags, encodedFlags);
    }

    [Fact]
    public async Task Client_SendCommandAsync_WrapsStreamObjectDisposedAsClientWhenDisposed()
    {
        var enteredWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new DelayedDisposedWriteStream(enteredWrite, releaseWrite);
        var transport = new RawStreamTransport(stream);

        var client = await Everything3Client.ConnectWithTransportAsync(transport);
        var callTask = client.IsDbLoadedAsync();
        await enteredWrite.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var disposeTask = client.DisposeAsync().AsTask();
        // Give DisposeAsync a moment to flip _disposed before releasing WriteAsync to throw ObjectDisposedException("InnerStream").
        await Task.Delay(10);
        releaseWrite.SetResult();
        await disposeTask;

        var ex = await Assert.ThrowsAsync<ObjectDisposedException>(() => callTask);
        Assert.Equal(nameof(Everything3Client), ex.Message);
        var inner = Assert.IsType<ObjectDisposedException>(ex.InnerException);
        Assert.Equal("InnerPipeStream", inner.ObjectName);
    }

    [Fact]
    public async Task Client_ConcurrentDispose_ThrowsObjectDisposedOfClientNotCts()
    {
        await using var harness = new DuplexTestHarness(async (_, _, serverStream, ct) =>
        {
            await IpcWireCodec.WriteFrameAsync(serverStream, (uint)IpcResponseCode.Ok, IpcWireCodec.EncodeBool(true), ct);
        });

        var client = await Everything3Client.ConnectWithTransportAsync(harness.CreateClientTransport());
        var disposeTask = Task.Run(async () => await client.DisposeAsync());
        var callTask = Task.Run(async () =>
        {
            try
            {
                await client.IsDbLoadedAsync();
            }
            catch (ObjectDisposedException ex)
            {
                Assert.Contains(nameof(Everything3Client), ex.ObjectName);
                Assert.DoesNotContain(nameof(CancellationTokenSource), ex.ObjectName);
            }
        });
        await Task.WhenAll(disposeTask, callTask);
    }

    [Fact]
    public void BuildEffectiveSearchText_FoldersOnlyAndFilesOnly_PrependModifiersWhenRegexDisabled()
    {
        Assert.Equal("folder:", IpcWireCodec.BuildEffectiveSearchText(new Everything3SearchState { FoldersOnly = true }));
        Assert.Equal("folder: App", IpcWireCodec.BuildEffectiveSearchText(new Everything3SearchState { SearchText = "App", FoldersOnly = true }));
        Assert.Equal("folder: App", IpcWireCodec.BuildEffectiveSearchText(new Everything3SearchState { SearchText = "folder: App", FoldersOnly = true }));

        Assert.Equal("file:", IpcWireCodec.BuildEffectiveSearchText(new Everything3SearchState { FilesOnly = true }));
        Assert.Equal("file: App", IpcWireCodec.BuildEffectiveSearchText(new Everything3SearchState { SearchText = "App", FilesOnly = true }));
        Assert.Equal("file: App", IpcWireCodec.BuildEffectiveSearchText(new Everything3SearchState { SearchText = "file: App", FilesOnly = true }));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void EncodeSearchRequest_RegexCombinedWithFoldersOnlyOrFilesOnly_ThrowsArgumentException(bool foldersOnly, bool filesOnly)
    {
        var state = new Everything3SearchState
        {
            SearchText = "^App.*\\.cs$",
            Regex = true,
            FoldersOnly = foldersOnly,
            FilesOnly = filesOnly,
        };

        var buildEx = Assert.Throws<ArgumentException>(() => IpcWireCodec.BuildEffectiveSearchText(state));
        Assert.Contains("inline 'regex:'", buildEx.Message);

        var encodeEx = Assert.Throws<ArgumentException>(() => IpcWireCodec.EncodeSearchRequest(state));
        Assert.Contains("inline 'regex:'", encodeEx.Message);
    }

    private sealed class DelegateTransportFactory(Func<string?, IEverything3Transport> factory) : IEverything3TransportFactory
    {
        public IEverything3Transport Create(string? instanceName = null) => factory(instanceName);
    }

    private sealed class SignalingFaultStream(
        TaskCompletionSource readEntered,
        TaskCompletionSource releaseRead,
        bool throwIoOnRelease) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            readEntered.TrySetResult();
            await releaseRead.Task.ConfigureAwait(false);
            if (throwIoOnRelease)
            {
                throw new IOException("Simulated close I/O error.");
            }

            return 0;
        }
    }

    private sealed class SyntheticMultiFrameStream(byte[][] chunks) : Stream
    {
        private int _chunkIndex;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_chunkIndex >= chunks.Length)
            {
                return ValueTask.FromResult(0);
            }

            var current = chunks[_chunkIndex];
            var toCopy = Math.Min(buffer.Length, current.Length - _offset);
            current.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            if (_offset >= current.Length)
            {
                _chunkIndex++;
                _offset = 0;
            }

            return ValueTask.FromResult(toCopy);
        }
    }

    private sealed class DuplexTestHarness : IAsyncDisposable
    {
        private readonly InMemoryDuplexStream _clientStream;
        private readonly InMemoryDuplexStream _serverStream;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _serverLoop;

        public DuplexTestHarness(Func<IpcCommandCode, byte[], Stream, CancellationToken, Task> handler)
        {
            (_clientStream, _serverStream) = InMemoryDuplexStream.CreatePair();
            _serverLoop = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.Token.IsCancellationRequested)
                    {
                        var (header, payload) = await IpcWireCodec.ReadFrameAsync(_serverStream, _cts.Token);
                        await handler((IpcCommandCode)header.Code, payload, _serverStream, _cts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Everything3Exception ex) when (ex.ErrorCode == Everything3ErrorCode.Disconnected)
                {
                }
            });
        }

        public IEverything3Transport CreateClientTransport() => new MemoryTransport(_clientStream);

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _clientStream.CompleteWrites();
            _serverStream.CompleteWrites();
            try
            {
                await _serverLoop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }

            _cts.Dispose();
        }
    }

    private sealed class MemoryTransport(Stream stream) : IEverything3Transport
    {
        private bool _connected = true;

        public Stream Stream => stream;

        public bool IsConnected => _connected;

        public string EndpointDescription => "memory://everything3-test";

        public ValueTask ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            _connected = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _connected = false;
            if (stream is InMemoryDuplexStream duplex)
            {
                duplex.CompleteWrites();
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class InMemoryDuplexStream : Stream
    {
        private readonly BlockingPipe _incoming;
        private readonly BlockingPipe _outgoing;

        private InMemoryDuplexStream(BlockingPipe incoming, BlockingPipe outgoing)
        {
            _incoming = incoming;
            _outgoing = outgoing;
        }

        public static (InMemoryDuplexStream A, InMemoryDuplexStream B) CreatePair()
        {
            var aToB = new BlockingPipe();
            var bToA = new BlockingPipe();
            return (new InMemoryDuplexStream(bToA, aToB), new InMemoryDuplexStream(aToB, bToA));
        }

        public void CompleteWrites() => _outgoing.Complete();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _incoming.ReadAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) =>
            _outgoing.Write(buffer.AsSpan(offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _outgoing.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private sealed class BlockingPipe
        {
            private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
            private byte[]? _current;
            private int _offset;

            public void Write(ReadOnlySpan<byte> data)
            {
                if (data.Length == 0)
                {
                    return;
                }

                _channel.Writer.TryWrite(data.ToArray());
            }

            public void Complete() => _channel.Writer.TryComplete();

            public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken)
            {
                if (destination.Length == 0)
                {
                    return 0;
                }

                while (_current is null || _offset >= _current.Length)
                {
                    if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return 0;
                    }

                    if (_channel.Reader.TryRead(out var next))
                    {
                        _current = next;
                        _offset = 0;
                    }
                }

                var toCopy = Math.Min(destination.Length, _current.Length - _offset);
                _current.AsSpan(_offset, toCopy).CopyTo(destination.Span);
                _offset += toCopy;
                return toCopy;
            }
        }
    }

    private sealed class FailingConnectTransport : IEverything3Transport
    {
        public Stream Stream => throw new InvalidOperationException("Not connected.");
        public bool IsConnected => false;
        public string EndpointDescription => "memory://fail";
        public bool Disposed { get; private set; }

        public ValueTask ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            throw new Everything3Exception(Everything3ErrorCode.IpcPipeNotFound, "Simulated connect failure.");

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RawStreamTransport(Stream stream) : IEverything3Transport
    {
        public Stream Stream => stream;
        public bool IsConnected { get; private set; } = true;
        public string EndpointDescription => "memory://raw";
        public ValueTask ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelayedDisposedWriteStream(TaskCompletionSource enteredWrite, TaskCompletionSource releaseWrite) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            enteredWrite.TrySetResult();
            await releaseWrite.Task.ConfigureAwait(false);
            throw new ObjectDisposedException("InnerPipeStream");
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
