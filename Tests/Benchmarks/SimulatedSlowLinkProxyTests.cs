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

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using CrabCommander.Benchmarks;
using Xunit;

namespace CrabCommander.Tests.Benchmarks;

public class SimulatedSlowLinkProxyTests
{
	[Fact(Timeout = 30_000)]
	public async Task ForwardsBytesExactBidirectionallyAndTracksWireCounters()
	{
		using var echo = new EchoServer();
		await using var proxy = new SimulatedSlowLinkProxy(
			echo.Port,
			bandwidthMegabitsPerSecond: null,
			oneWayLatencyMs: 0);

		var payload = new byte[96 * 1024];
		RandomNumberGenerator.Fill(payload);

		using var client = new TcpClient();
		await client.ConnectAsync(IPAddress.Loopback, proxy.ListenPort);
		client.NoDelay = true;
		await using var stream = client.GetStream();

		var writeTask = Task.Run(async () =>
		{
			await stream.WriteAsync(payload);
			client.Client.Shutdown(SocketShutdown.Send);
		});

		var received = new byte[payload.Length];
		var offset = 0;
		while (offset < received.Length)
		{
			var n = await stream.ReadAsync(received.AsMemory(offset, received.Length - offset));
			if (n == 0)
			{
				break;
			}

			offset += n;
		}

		await writeTask;

		Assert.Equal(payload.Length, offset);
		Assert.Equal(payload, received);
		Assert.Equal(payload.Length, proxy.BytesClientToServer);
		Assert.Equal(payload.Length, proxy.BytesServerToClient);
	}

	[Fact(Timeout = 30_000)]
	public async Task EnforcesConfiguredBandwidthCap()
	{
		const double capMbps = 2.0;
		const int payloadBytes = 256 * 1024; // 2,097,152 bits -> ~1.049 s at 2.0 Mbit/s

		using var sink = new SinkServer();
		await using var proxy = new SimulatedSlowLinkProxy(
			sink.Port,
			bandwidthMegabitsPerSecond: capMbps,
			oneWayLatencyMs: 0,
			chunkSizeBytes: 8192);

		var payload = new byte[payloadBytes];
		RandomNumberGenerator.Fill(payload);

		using var client = new TcpClient();
		await client.ConnectAsync(IPAddress.Loopback, proxy.ListenPort);
		client.NoDelay = true;

		var sw = Stopwatch.StartNew();
		await using (var stream = client.GetStream())
		{
			await stream.WriteAsync(payload);
			client.Client.Shutdown(SocketShutdown.Send);
			await sink.WaitForBytesAsync(payloadBytes, TimeSpan.FromSeconds(15));
		}
		sw.Stop();

		var measuredMbps = payloadBytes * 8.0 / (sw.Elapsed.TotalSeconds * 1_000_000.0);
		Assert.True(
			measuredMbps <= capMbps * 1.15,
			$"Expected throughput <= {capMbps * 1.15:F2} Mbit/s, but measured {measuredMbps:F2} Mbit/s over {sw.Elapsed.TotalMilliseconds:F1} ms.");
		Assert.Equal(payloadBytes, proxy.BytesClientToServer);
	}

	[Fact(Timeout = 30_000)]
	public async Task AddsConfiguredRoundTripLatency()
	{
		const double oneWayMs = 25.0; // 50 ms RTT

		using var echo = new EchoServer();
		await using var proxy = new SimulatedSlowLinkProxy(
			echo.Port,
			bandwidthMegabitsPerSecond: null,
			oneWayLatencyMs: oneWayMs);

		using var client = new TcpClient();
		await client.ConnectAsync(IPAddress.Loopback, proxy.ListenPort);
		client.NoDelay = true;
		await using var stream = client.GetStream();

		var request = new byte[32];
		var response = new byte[32];

		// Warm up connection setup before timing individual RPC-like turns.
		await ExchangeExactAsync(stream, request, response);

		var turnLatenciesMs = new List<double>();
		for (var i = 0; i < 4; i++)
		{
			var sw = Stopwatch.StartNew();
			await ExchangeExactAsync(stream, request, response);
			sw.Stop();
			turnLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
		}

		foreach (var rtt in turnLatenciesMs)
		{
			Assert.True(rtt >= oneWayMs * 2.0 * 0.90, $"Expected RTT >= {oneWayMs * 2.0 * 0.90:F1} ms, got {rtt:F1} ms.");
		}
	}

	[Fact(Timeout = 15_000)]
	public async Task DisposeAsync_StopsCleanlyWithActiveConnection()
	{
		using var echo = new EchoServer();
		var proxy = new SimulatedSlowLinkProxy(echo.Port, bandwidthMegabitsPerSecond: 1.0, oneWayLatencyMs: 50.0);

		using var client = new TcpClient();
		await client.ConnectAsync(IPAddress.Loopback, proxy.ListenPort);

		var sw = Stopwatch.StartNew();
		await proxy.DisposeAsync();
		sw.Stop();

		Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"DisposeAsync took {sw.Elapsed.TotalMilliseconds:F0} ms.");
	}

	private static async Task ExchangeExactAsync(NetworkStream stream, byte[] request, byte[] response)
	{
		await stream.WriteAsync(request);
		var offset = 0;
		while (offset < response.Length)
		{
			var n = await stream.ReadAsync(response.AsMemory(offset, response.Length - offset));
			if (n == 0)
			{
				throw new EndOfStreamException();
			}

			offset += n;
		}
	}

	private sealed class EchoServer : IDisposable
	{
		private readonly TcpListener _listener;
		private readonly CancellationTokenSource _cts = new();
		private readonly Task _acceptLoop;

		public EchoServer()
		{
			_listener = new TcpListener(IPAddress.Loopback, 0);
			_listener.Start();
			Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
			_acceptLoop = Task.Run(RunAsync);
		}

		public int Port { get; }

		private async Task RunAsync()
		{
			try
			{
				while (!_cts.IsCancellationRequested)
				{
					var client = await _listener.AcceptTcpClientAsync(_cts.Token);
					_ = Task.Run(async () =>
					{
						using (client)
						{
							client.NoDelay = true;
							await using var stream = client.GetStream();
							var buffer = new byte[16 * 1024];
							while (!_cts.IsCancellationRequested)
							{
								var read = await stream.ReadAsync(buffer, _cts.Token);
								if (read == 0)
								{
									client.Client.Shutdown(SocketShutdown.Send);
									break;
								}

								await stream.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
							}
						}
					});
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (ObjectDisposedException)
			{
			}
		}

		public void Dispose()
		{
			_cts.Cancel();
			_listener.Stop();
			try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
			_cts.Dispose();
		}
	}

	private sealed class SinkServer : IDisposable
	{
		private readonly TcpListener _listener;
		private readonly CancellationTokenSource _cts = new();
		private readonly TaskCompletionSource<long> _bytesTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly Task _acceptLoop;
		private long _totalBytes;

		public SinkServer()
		{
			_listener = new TcpListener(IPAddress.Loopback, 0);
			_listener.Start();
			Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
			_acceptLoop = Task.Run(RunAsync);
		}

		public int Port { get; }

		public async Task WaitForBytesAsync(long expected, TimeSpan timeout)
		{
			using var timeoutCts = new CancellationTokenSource(timeout);
			while (Interlocked.Read(ref _totalBytes) < expected)
			{
				timeoutCts.Token.ThrowIfCancellationRequested();
				await Task.Delay(10, timeoutCts.Token);
			}
		}

		private async Task RunAsync()
		{
			try
			{
				while (!_cts.IsCancellationRequested)
				{
					var client = await _listener.AcceptTcpClientAsync(_cts.Token);
					_ = Task.Run(async () =>
					{
						using (client)
						{
							await using var stream = client.GetStream();
							var buffer = new byte[16 * 1024];
							while (!_cts.IsCancellationRequested)
							{
								var read = await stream.ReadAsync(buffer, _cts.Token);
								if (read == 0)
								{
									break;
								}

								Interlocked.Add(ref _totalBytes, read);
							}
						}
					});
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (ObjectDisposedException)
			{
			}
		}

		public void Dispose()
		{
			_cts.Cancel();
			_listener.Stop();
			try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
			_cts.Dispose();
		}
	}
}
