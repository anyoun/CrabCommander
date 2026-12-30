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

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace CrabCommander.Common.Security;

/// <summary>
/// The wire format that carries the ephemeral mTLS material from the client (which generates it) to
/// the server, over the child's standard input. It never touches disk, the argument list or the
/// environment, and it is only ever written to a pipe or an SSH channel that belongs to this process
/// pair.
///
/// Layout: the literal <c>CCMTLS/1\n</c>, then three records, each a big-endian <see cref="uint"/>
/// length followed by that many UTF-8 bytes: the server certificate, the server's PKCS#8 private
/// key, and the client certificate. The client keeps the client private key and the server's public
/// key pin; neither private key is ever sent to the side that does not own it.
/// </summary>
public static class CertificateFrame
{
	private static readonly byte[] Magic = "CCMTLS/1\n"u8.ToArray();

	// Every record is a short PEM document; a larger length means the stream is not what we think it is.
	private const int MaxRecordLength = 64 * 1024;

	public static void Write(
		Stream stream,
		string serverCertificatePem,
		string serverPrivateKeyPem,
		string clientCertificatePem)
	{
		stream.Write(Magic, 0, Magic.Length);
		WriteRecord(stream, serverCertificatePem);
		WriteRecord(stream, serverPrivateKeyPem);
		WriteRecord(stream, clientCertificatePem);
		stream.Flush();
	}

	/// <summary>
	/// Reads the frame, waiting at most <paramref name="timeout"/> before throwing
	/// <see cref="TimeoutException"/> so a server launched without a client fails fast instead of
	/// blocking indefinitely on standard input.
	/// </summary>
	public static CertificateFrameContent Read(Stream stream, TimeSpan timeout)
	{
		if (timeout == Timeout.InfiniteTimeSpan)
			return Read(stream);
		if (timeout < TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(nameof(timeout));

		var readTask = Task.Factory.StartNew(
			() => Read(stream),
			CancellationToken.None,
			TaskCreationOptions.LongRunning,
			TaskScheduler.Default);

		try
		{
			return readTask.WaitAsync(timeout).GetAwaiter().GetResult();
		}
		catch (TimeoutException)
		{
			_ = readTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
			throw new TimeoutException(
				$"Timed out after {timeout.TotalSeconds:0.#}s waiting for the CCMTLS/1 certificate frame on standard input.");
		}
	}

	/// <summary>
	/// Reads the frame, throwing <see cref="InvalidDataException"/> if the stream does not begin with
	/// the magic or a record is out of range, rather than treating a stray stream as certificate data.
	/// </summary>
	public static CertificateFrameContent Read(Stream stream)
	{
		var magic = new byte[Magic.Length];
		ReadExactly(stream, magic);
		if (!magic.AsSpan().SequenceEqual(Magic))
			throw new InvalidDataException("Standard input did not begin with the CCMTLS/1 certificate frame.");

		var serverCertificatePem = ReadRecord(stream);
		var serverPrivateKeyPem = ReadRecord(stream);
		var clientCertificatePem = ReadRecord(stream);
		return new CertificateFrameContent(serverCertificatePem, serverPrivateKeyPem, clientCertificatePem);
	}

	private static void WriteRecord(Stream stream, string value)
	{
		byte[]? bytes = null;
		try
		{
			bytes = Encoding.UTF8.GetBytes(value);
			Span<byte> length = stackalloc byte[4];
			BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
			stream.Write(length);
			stream.Write(bytes, 0, bytes.Length);
		}
		finally
		{
			if (bytes is not null)
				CryptographicOperations.ZeroMemory(bytes);
		}
	}

	private static string ReadRecord(Stream stream)
	{
		Span<byte> length = stackalloc byte[4];
		ReadExactly(stream, length);
		var rawCount = BinaryPrimitives.ReadUInt32BigEndian(length);
		if (rawCount == 0 || rawCount > MaxRecordLength)
			throw new InvalidDataException($"Certificate frame record length {rawCount} is out of range.");

		var count = (int)rawCount;
		var bytes = new byte[count];
		try
		{
			ReadExactly(stream, bytes);
			return Encoding.UTF8.GetString(bytes);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(bytes);
		}
	}

	private static void ReadExactly(Stream stream, Span<byte> buffer)
	{
		var read = 0;
		while (read < buffer.Length)
		{
			var count = stream.Read(buffer[read..]);
			if (count <= 0)
				throw new EndOfStreamException("The certificate frame ended before it was complete.");
			read += count;
		}
	}
}

/// <summary>The three PEM records carried by a <see cref="CertificateFrame"/>.</summary>
public readonly record struct CertificateFrameContent(
	string ServerCertificatePem,
	string ServerPrivateKeyPem,
	string ClientCertificatePem);
