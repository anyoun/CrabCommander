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

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace CrabCommander.Benchmarks;

/// <summary>
/// Unprivileged in-process loopback TCP proxy that enforces configurable bidirectional bandwidth
/// caps (token-bucket pacing) and one-way propagation latency (FIFO delay pipeline) while
/// counting actual wire bytes forwarded in each direction.
/// </summary>
public sealed class SimulatedSlowLinkProxy : IAsyncDisposable, IDisposable
{
	private readonly IPAddress _targetAddress;
	private readonly int _targetPort;
	private readonly double? _bandwidthMegabitsPerSecond;
	private readonly double _oneWayLatencyMs;
	private readonly int _chunkSizeBytes;

	private readonly TcpListener _listener;
	private readonly CancellationTokenSource _cts = new();
	private readonly ConcurrentDictionary<long, ActiveConnection> _connections = new();
	private readonly Task _acceptTask;

	private long _nextConnectionId;
	private long _bytesClientToServer;
	private long _bytesServerToClient;
	private int _disposed;

	public SimulatedSlowLinkProxy(
		int targetPort,
		double? bandwidthMegabitsPerSecond = 10.0,
		double oneWayLatencyMs = 20.0,
		IPAddress? targetAddress = null,
		int chunkSizeBytes = 8192)
	{
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetPort, 0);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(targetPort, 65535);
		if (bandwidthMegabitsPerSecond is <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(bandwidthMegabitsPerSecond), "Bandwidth must be positive or null for unthrottled.");
		}

		ArgumentOutOfRangeException.ThrowIfNegative(oneWayLatencyMs);
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(chunkSizeBytes, 0);

		_targetAddress = targetAddress ?? IPAddress.Loopback;
		_targetPort = targetPort;
		_bandwidthMegabitsPerSecond = bandwidthMegabitsPerSecond;
		_oneWayLatencyMs = oneWayLatencyMs;
		_chunkSizeBytes = chunkSizeBytes;

		_listener = new TcpListener(IPAddress.Loopback, 0);
		_listener.Start();
		ListenEndPoint = (IPEndPoint)_listener.LocalEndpoint;
		ListenPort = ListenEndPoint.Port;
		ListenUri = new Uri($"https://127.0.0.1:{ListenPort}");

		_acceptTask = Task.Run(AcceptLoopAsync);
	}

	public int ListenPort { get; }

	public IPEndPoint ListenEndPoint { get; }

	public Uri ListenUri { get; }

	public double? BandwidthMegabitsPerSecond => _bandwidthMegabitsPerSecond;

	public double OneWayLatencyMs => _oneWayLatencyMs;

	public double RoundTripLatencyMs => _oneWayLatencyMs * 2.0;

	public long BytesClientToServer => Interlocked.Read(ref _bytesClientToServer);

	public long BytesServerToClient => Interlocked.Read(ref _bytesServerToClient);

	public long TotalWireBytes => BytesClientToServer + BytesServerToClient;

	public void ResetCounters()
	{
		Interlocked.Exchange(ref _bytesClientToServer, 0);
		Interlocked.Exchange(ref _bytesServerToClient, 0);
	}

	private async Task AcceptLoopAsync()
	{
		try
		{
			while (!_cts.IsCancellationRequested)
			{
				Socket clientSocket;
				try
				{
					clientSocket = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					break;
				}
				catch (ObjectDisposedException)
				{
					break;
				}
				catch (SocketException) when (_cts.IsCancellationRequested)
				{
					break;
				}

				var connectionId = Interlocked.Increment(ref _nextConnectionId);
				_ = HandleConnectionAsync(connectionId, clientSocket);
			}
		}
		catch (Exception) when (_cts.IsCancellationRequested)
		{
		}
	}

	private async Task HandleConnectionAsync(long connectionId, Socket clientSocket)
	{
		Socket? targetSocket = null;
		using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);

		try
		{
			clientSocket.NoDelay = true;
			targetSocket = new Socket(_targetAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
			{
				NoDelay = true,
			};

			await targetSocket.ConnectAsync(_targetAddress, _targetPort, connectionCts.Token).ConfigureAwait(false);

			var active = new ActiveConnection(clientSocket, targetSocket, Task.CompletedTask);
			var relayTask = RelayBidirectionalAsync(clientSocket, targetSocket, connectionCts.Token);
			_connections[connectionId] = active with { RelayTask = relayTask };
			await relayTask.ConfigureAwait(false);
		}
		catch (Exception)
		{
			// Connection closed or aborted on shutdown.
		}
		finally
		{
			_connections.TryRemove(connectionId, out _);
			CloseSocketQuietly(clientSocket);
			CloseSocketQuietly(targetSocket);
		}
	}

	private async Task RelayBidirectionalAsync(Socket clientSocket, Socket targetSocket, CancellationToken ct)
	{
		var c2s = PumpDirectionAsync(
			clientSocket,
			targetSocket,
			bytes => Interlocked.Add(ref _bytesClientToServer, bytes),
			ct);
		var s2c = PumpDirectionAsync(
			targetSocket,
			clientSocket,
			bytes => Interlocked.Add(ref _bytesServerToClient, bytes),
			ct);

		await Task.WhenAll(c2s, s2c).ConfigureAwait(false);
	}

	private async Task PumpDirectionAsync(
		Socket source,
		Socket destination,
		Action<int> recordBytes,
		CancellationToken ct)
	{
		var oneWayLatencyTicks = (long)Math.Round(_oneWayLatencyMs * Stopwatch.Frequency / 1000.0);
		var pacer = _bandwidthMegabitsPerSecond is double mbps
			? new TokenBucketPacer(mbps, _chunkSizeBytes)
			: null;

		var pipe = Channel.CreateBounded<(byte[] Buffer, int Length, long DeliverAtTimestamp)>(
			new BoundedChannelOptions(64)
			{
				SingleReader = true,
				SingleWriter = true,
				FullMode = BoundedChannelFullMode.Wait,
			});

		var readerTask = Task.Run(async () =>
		{
			try
			{
				while (!ct.IsCancellationRequested)
				{
					var buffer = ArrayPool<byte>.Shared.Rent(_chunkSizeBytes);
					int read;
					try
					{
						read = await source.ReceiveAsync(buffer.AsMemory(0, _chunkSizeBytes), SocketFlags.None, ct).ConfigureAwait(false);
					}
					catch
					{
						ArrayPool<byte>.Shared.Return(buffer);
						throw;
					}

					if (read == 0)
					{
						ArrayPool<byte>.Shared.Return(buffer);
						pipe.Writer.TryComplete();
						break;
					}

					recordBytes(read);

					if (pacer is not null)
					{
						await pacer.WaitForTokensAsync(read, ct).ConfigureAwait(false);
					}

					var deliverAt = Stopwatch.GetTimestamp() + oneWayLatencyTicks;
					try
					{
						await pipe.Writer.WriteAsync((buffer, read, deliverAt), ct).ConfigureAwait(false);
					}
					catch
					{
						ArrayPool<byte>.Shared.Return(buffer);
						throw;
					}
				}
			}
			catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
			{
				pipe.Writer.TryComplete();
			}
		}, CancellationToken.None);

		var writerTask = Task.Run(async () =>
		{
			try
			{
				await foreach (var (buffer, length, deliverAt) in pipe.Reader.ReadAllAsync(ct).ConfigureAwait(false))
				{
					try
					{
						if (oneWayLatencyTicks > 0)
						{
							var remainingTicks = deliverAt - Stopwatch.GetTimestamp();
							if (remainingTicks > 0)
							{
								var delayMs = (int)Math.Ceiling(remainingTicks * 1000.0 / Stopwatch.Frequency);
								if (delayMs > 0)
								{
									await Task.Delay(delayMs, ct).ConfigureAwait(false);
								}
							}
						}

						var sent = 0;
						while (sent < length)
						{
							var n = await destination.SendAsync(buffer.AsMemory(sent, length - sent), SocketFlags.None, ct).ConfigureAwait(false);
							if (n == 0)
							{
								return;
							}

							sent += n;
						}
					}
					finally
					{
						ArrayPool<byte>.Shared.Return(buffer);
					}
				}

				try
				{
					destination.Shutdown(SocketShutdown.Send);
				}
				catch (SocketException)
				{
				}
				catch (ObjectDisposedException)
				{
				}
			}
			catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
			{
				while (pipe.Reader.TryRead(out var leftover))
				{
					ArrayPool<byte>.Shared.Return(leftover.Buffer);
				}
			}
		}, CancellationToken.None);

		await Task.WhenAll(readerTask, writerTask).ConfigureAwait(false);
	}

	private static void CloseSocketQuietly(Socket? socket)
	{
		if (socket is null)
		{
			return;
		}

		try
		{
			socket.Close();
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
			await _cts.CancelAsync().ConfigureAwait(false);
		}
		catch (ObjectDisposedException)
		{
		}

		try
		{
			_listener.Stop();
		}
		catch
		{
		}

		foreach (var kvp in _connections)
		{
			CloseSocketQuietly(kvp.Value.ClientSocket);
			CloseSocketQuietly(kvp.Value.TargetSocket);
		}

		try
		{
			await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
		}
		catch
		{
		}

		var pendingRelays = _connections.Values.Select(c => c.RelayTask).ToArray();
		if (pendingRelays.Length > 0)
		{
			try
			{
				await Task.WhenAll(pendingRelays).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
			}
			catch
			{
			}
		}

		_connections.Clear();
		_cts.Dispose();
		GC.SuppressFinalize(this);
	}

	public void Dispose()
	{
		DisposeAsync().AsTask().GetAwaiter().GetResult();
		GC.SuppressFinalize(this);
	}

	private readonly record struct ActiveConnection(Socket ClientSocket, Socket TargetSocket, Task RelayTask);

	private sealed class TokenBucketPacer
	{
		private readonly double _bytesPerSecond;
		private readonly double _capacityBytes;
		private double _tokens;
		private long _lastTimestamp;

		public TokenBucketPacer(double bandwidthMegabitsPerSecond, int chunkSizeBytes)
		{
			_bytesPerSecond = bandwidthMegabitsPerSecond * 1_000_000.0 / 8.0;
			_capacityBytes = Math.Max(chunkSizeBytes, _bytesPerSecond * 0.02);
			_tokens = 0;
			_lastTimestamp = Stopwatch.GetTimestamp();
		}

		public async ValueTask WaitForTokensAsync(int byteCount, CancellationToken cancellationToken)
		{
			var now = Stopwatch.GetTimestamp();
			var elapsedSeconds = (double)(now - _lastTimestamp) / Stopwatch.Frequency;
			_lastTimestamp = now;
			_tokens = Math.Min(_capacityBytes, _tokens + elapsedSeconds * _bytesPerSecond);

			if (_tokens < byteCount)
			{
				var deficit = byteCount - _tokens;
				var waitSeconds = deficit / _bytesPerSecond;
				var delayMs = (int)Math.Ceiling(waitSeconds * 1000.0);
				if (delayMs > 0)
				{
					await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
					var after = Stopwatch.GetTimestamp();
					var waitedSeconds = (double)(after - _lastTimestamp) / Stopwatch.Frequency;
					_lastTimestamp = after;
					_tokens = Math.Min(_capacityBytes, _tokens + waitedSeconds * _bytesPerSecond);
				}
			}

			_tokens -= byteCount;
		}
	}
}
