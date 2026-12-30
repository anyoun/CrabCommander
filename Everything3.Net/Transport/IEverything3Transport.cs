// SPDX-License-Identifier: MIT

namespace Everything3.Net.Transport;

/// <summary>
/// Byte-stream transport abstraction for Everything 1.5 named-pipe IPC so wire-codec tests
/// execute cross-platform over in-memory duplex streams.
/// </summary>
public interface IEverything3Transport : IAsyncDisposable
{
    Stream Stream { get; }

    bool IsConnected { get; }

    string EndpointDescription { get; }

    ValueTask ConnectAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>
/// Creates <see cref="IEverything3Transport"/> instances for a given Everything instance name.
/// </summary>
public interface IEverything3TransportFactory
{
    IEverything3Transport Create(string? instanceName = null);
}
