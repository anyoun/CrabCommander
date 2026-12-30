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

using CrabCommander.DecoderWorker;
using Google.Protobuf;

namespace CrabCommander.DecoderWorkerHost;

/// <summary>
/// Seekable read-only <see cref="Stream"/> that fetches byte ranges from the parent FM process
/// via <see cref="ReadRangeRequest"/> frames over stdout/stdin.
/// </summary>
public sealed class ReadRangeStream : Stream
{
    private const int CacheBlockSize = 65_536;
    private const int MaxCachedBlocks = 16;

    private readonly ulong _fileId;
    private readonly long _length;
    private readonly Func<ulong, long, int, CancellationToken, Task<ReadRangeReply>> _readRange;
    private readonly Dictionary<long, byte[]> _blocks = [];
    private readonly LinkedList<long> _lru = [];
    private long _position;

    public ReadRangeStream(
        ulong fileId,
        long length,
        Func<ulong, long, int, CancellationToken, Task<ReadRangeReply>> readRange)
    {
        _fileId = fileId;
        _length = Math.Max(0, length);
        _readRange = readRange;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var next = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        ArgumentOutOfRangeException.ThrowIfNegative(next);
        _position = next;
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        await ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0 || (_length > 0 && _position >= _length))
        {
            return 0;
        }

        var remaining = buffer.Length;
        if (_length > 0)
        {
            remaining = (int)Math.Min(remaining, _length - _position);
        }

        var written = 0;
        while (written < remaining)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var blockIndex = _position / CacheBlockSize;
            var blockOffset = (int)(_position % CacheBlockSize);
            var block = await GetOrFetchBlockAsync(blockIndex, cancellationToken).ConfigureAwait(false);
            if (blockOffset >= block.Length)
            {
                break;
            }

            var take = Math.Min(remaining - written, block.Length - blockOffset);
            block.AsSpan(blockOffset, take).CopyTo(buffer.Span.Slice(written, take));
            _position += take;
            written += take;

            if (block.Length < CacheBlockSize)
            {
                break;
            }
        }

        return written;
    }

    private async Task<byte[]> GetOrFetchBlockAsync(long blockIndex, CancellationToken cancellationToken)
    {
        if (_blocks.TryGetValue(blockIndex, out var cached))
        {
            _lru.Remove(blockIndex);
            _lru.AddFirst(blockIndex);
            return cached;
        }

        var reply = await _readRange(_fileId, blockIndex * CacheBlockSize, CacheBlockSize, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrEmpty(reply.ErrorMessage))
        {
            throw new IOException(reply.ErrorMessage);
        }

        var bytes = reply.Data.ToByteArray();
        _blocks[blockIndex] = bytes;
        _lru.AddFirst(blockIndex);
        while (_blocks.Count > MaxCachedBlocks && _lru.Last is { } victim)
        {
            _lru.RemoveLast();
            _blocks.Remove(victim.Value);
        }

        return bytes;
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
