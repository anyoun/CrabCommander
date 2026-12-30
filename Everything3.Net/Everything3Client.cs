// SPDX-License-Identifier: MIT

using Everything3.Net.Protocol;
using Everything3.Net.Transport;

namespace Everything3.Net;

/// <summary>
/// Managed async client for the Everything 1.5 named-pipe IPC protocol (SDK 3).
/// Zero native DLLs and zero Win32 message pumps required.
/// </summary>
public sealed class Everything3Client : IAsyncDisposable
{
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromMilliseconds(500);

    private readonly IEverything3Transport _transport;
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;
    private int _faulted;

    private Everything3Client(IEverything3Transport transport)
    {
        _transport = transport;
    }

    public bool IsConnected =>
        Volatile.Read(ref _disposed) == 0 &&
        Volatile.Read(ref _faulted) == 0 &&
        _transport.IsConnected;

    public string EndpointDescription => _transport.EndpointDescription;

    public static Task<Everything3Client> ConnectAsync(
        string? instanceName = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(NamedPipeEverything3TransportFactory.Shared, instanceName, timeout, cancellationToken);

    public static async Task<Everything3Client> ConnectAsync(
        IEverything3TransportFactory transportFactory,
        string? instanceName = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transportFactory);
        var transport = transportFactory.Create(instanceName);
        try
        {
            await transport.ConnectAsync(timeout ?? DefaultConnectTimeout, cancellationToken).ConfigureAwait(false);
            return new Everything3Client(transport);
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<Everything3Client> ConnectWithTransportAsync(
        IEverything3Transport transport,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (!transport.IsConnected)
        {
            try
            {
                await transport.ConnectAsync(timeout ?? DefaultConnectTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transport.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return new Everything3Client(transport);
    }

    public async Task<uint> GetIpcPipeVersionAsync(CancellationToken cancellationToken = default)
    {
        var payload = await SendCommandAsync(IpcCommandCode.GetIpcPipeVersion, ReadOnlyMemory<byte>.Empty, cancellationToken)
            .ConfigureAwait(false);
        return IpcWireCodec.DecodeUInt32(payload);
    }

    /// <summary>
    /// Queries the Everything server version and maps it to <see cref="Version"/> in
    /// <c>major.minor.revision.build</c> string order (note that <see cref="Version.Build"/>
    /// holds Everything's revision number and <see cref="Version.Revision"/> holds Everything's
    /// build number).
    /// </summary>
    public async Task<Version> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        var major = (int)IpcWireCodec.DecodeUInt32(
            await SendCommandAsync(IpcCommandCode.GetMajorVersion, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false));
        var minor = (int)IpcWireCodec.DecodeUInt32(
            await SendCommandAsync(IpcCommandCode.GetMinorVersion, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false));
        var revision = (int)IpcWireCodec.DecodeUInt32(
            await SendCommandAsync(IpcCommandCode.GetRevision, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false));
        var build = (int)IpcWireCodec.DecodeUInt32(
            await SendCommandAsync(IpcCommandCode.GetBuildNumber, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false));

        return new Version(
            Math.Max(0, major),
            Math.Max(0, minor),
            Math.Max(0, revision),
            Math.Max(0, build));
    }

    public async Task<bool> IsDbLoadedAsync(CancellationToken cancellationToken = default)
    {
        var payload = await SendCommandAsync(IpcCommandCode.IsDbLoaded, ReadOnlyMemory<byte>.Empty, cancellationToken)
            .ConfigureAwait(false);
        return IpcWireCodec.DecodeBool(payload);
    }

    public async Task<Everything3ResultList> SearchAsync(
        Everything3SearchState searchState,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(searchState);
        var encoded = IpcWireCodec.EncodeSearchRequest(searchState);
        var response = await SendCommandAsync(IpcCommandCode.Search, encoded, cancellationToken).ConfigureAwait(false);
        return IpcWireCodec.DecodeSearchResponse(response);
    }

    private async Task<byte[]> SendCommandAsync(
        IpcCommandCode command,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        }
        catch (ObjectDisposedException ex)
        {
            throw new ObjectDisposedException(nameof(Everything3Client), ex);
        }

        using var linkedScope = linkedCts;
        var acquired = false;
        try
        {
            await _requestLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            acquired = true;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _faulted) != 0 || !_transport.IsConnected)
            {
                throw new Everything3Exception(Everything3ErrorCode.Disconnected, "Everything IPC transport is disconnected.");
            }

            var writeStarted = false;
            var responseStarted = false;
            try
            {
                writeStarted = true;
                await IpcWireCodec.WriteFrameAsync(_transport.Stream, (uint)command, payload, linkedCts.Token).ConfigureAwait(false);
                responseStarted = true;
                return await IpcWireCodec.ReadResponsePayloadAsync(_transport.Stream, linkedCts.Token).ConfigureAwait(false);
            }
            catch (Everything3Exception ex)
            {
                if (!ex.IsStreamAlignedServerError)
                {
                    if (responseStarted || ex.ErrorCode != Everything3ErrorCode.BadRequest)
                    {
                        await FaultTransportAsync().ConfigureAwait(false);
                    }

                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        throw new ObjectDisposedException(nameof(Everything3Client), ex);
                    }
                }

                throw;
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
            {
                await FaultTransportAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(Everything3Client));
            }
            catch (OperationCanceledException) when (writeStarted)
            {
                await FaultTransportAsync().ConfigureAwait(false);
                throw;
            }
            catch (IOException ex)
            {
                await FaultTransportAsync().ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(Everything3Client), ex);
                }

                throw new Everything3Exception(Everything3ErrorCode.Disconnected, "Everything IPC I/O error.", ex);
            }
            catch (ObjectDisposedException ex)
            {
                await FaultTransportAsync().ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(Everything3Client), ex);
                }

                throw new Everything3Exception(Everything3ErrorCode.Disconnected, "Everything IPC transport was closed.", ex);
            }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(Everything3Client));
        }
        finally
        {
            if (acquired)
            {
                _requestLock.Release();
            }
        }
    }

    private async ValueTask FaultTransportAsync()
    {
        Volatile.Write(ref _faulted, 1);
        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
        }

        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _disposeCts.Dispose();
        }
    }
}
