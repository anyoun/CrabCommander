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
using Google.Protobuf;

namespace CrabCommander.Common.Preview;

/// <summary>
/// 4-byte little-endian length-prefixed protobuf reader/writer used on stdin/stdout between
/// CrabCommander and <c>Decoder.Worker</c>.
/// </summary>
public static class WireFraming
{
    public const int MaxFrameBytes = 32 * 1024 * 1024;

    public static async Task WriteMessageAsync<T>(
        Stream stream,
        T message,
        CancellationToken cancellationToken = default) where T : IMessage<T>
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(message);

        var payload = message.ToByteArray();
        if (payload.Length > MaxFrameBytes)
        {
            throw new InvalidDataException(
                $"Serialized protobuf frame ({payload.Length} bytes) exceeds limit ({MaxFrameBytes} bytes).");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ReadMessageAsync<T>(
        Stream stream,
        MessageParser<T> parser,
        CancellationToken cancellationToken = default) where T : IMessage<T>
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(parser);

        var header = new byte[4];
        var headerRead = 0;
        while (headerRead < 4)
        {
            var n = await stream.ReadAsync(header.AsMemory(headerRead, 4 - headerRead), cancellationToken)
                .ConfigureAwait(false);
            if (n == 0)
            {
                if (headerRead == 0)
                {
                    return default;
                }

                throw new EndOfStreamException("Unexpected EOF while reading frame header.");
            }
            headerRead += n;
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length > MaxFrameBytes)
        {
            throw new InvalidDataException($"Frame length {length} exceeds maximum allowed ({MaxFrameBytes}).");
        }

        var payload = new byte[length];
        if (length > 0)
        {
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        return parser.ParseFrom(payload);
    }
}
