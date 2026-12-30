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

namespace CrabCommander.Common.Preview;

/// <summary>
/// Read-only random-access byte source backed either by local OS file I/O or by
/// <see cref="IFileProvider.ReadFileRange"/> over gRPC.
/// </summary>
public interface IFileByteSource : IDisposable
{
    string FullPath { get; }
    string FileName { get; }
    long TotalSize { get; }

    Task<byte[]> ReadRangeAsync(long offset, int length, CancellationToken cancellationToken = default);
}

public sealed class LocalFileByteSource : IFileByteSource
{
    private readonly FileStream _stream;

    public LocalFileByteSource(string fullPath)
    {
        FullPath = fullPath;
        FileName = Path.GetFileName(fullPath);
        _stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536,
            useAsync: true);
        TotalSize = _stream.Length;
    }

    public string FullPath { get; }
    public string FileName { get; }
    public long TotalSize { get; }

    public async Task<byte[]> ReadRangeAsync(long offset, int length, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || length <= 0 || offset >= TotalSize)
        {
            return [];
        }

        var toRead = (int)Math.Min(Math.Min(length, 1_048_576), TotalSize - offset);
        var buf = new byte[toRead];
        lock (_stream)
        {
            _stream.Seek(offset, SeekOrigin.Begin);
            var read = 0;
            while (read < toRead)
            {
                var n = _stream.Read(buf, read, toRead - read);
                if (n == 0)
                {
                    break;
                }
                read += n;
            }

            if (read < buf.Length)
            {
                Array.Resize(ref buf, read);
            }
        }

        return await Task.FromResult(buf).ConfigureAwait(false);
    }

    public void Dispose() => _stream.Dispose();
}

public sealed class ProviderFileByteSource(IFileProvider provider, string fullPath, string fileName, long knownSize) : IFileByteSource
{
    private long _totalSize = knownSize;

    public string FullPath { get; } = fullPath;
    public string FileName { get; } = fileName;
    public long TotalSize => Volatile.Read(ref _totalSize);

    public async Task<byte[]> ReadRangeAsync(long offset, int length, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || length <= 0)
        {
            return [];
        }

        var clamped = Math.Clamp(length, 1, 1_048_576);
        var result = await provider.ReadFileRange(FullPath, offset, clamped, cancellationToken).ConfigureAwait(false);
        if (result.TotalSize > 0)
        {
            Volatile.Write(ref _totalSize, result.TotalSize);
        }
        return result.Data;
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Wraps any <see cref="IFileByteSource"/> in a bounded aligned 64 KB LRU block cache so scattered
/// parser header/trailer seeks coalesce cleanly over SSH.
/// </summary>
public sealed class BlockCachedByteSource : IFileByteSource
{
    public const int BlockSize = 65_536;

    private readonly IFileByteSource _inner;
    private readonly int _maxBlocks;
    private readonly object _gate = new();
    private readonly Dictionary<long, LinkedListNode<(long BlockIndex, byte[] Data)>> _map = [];
    private readonly LinkedList<(long BlockIndex, byte[] Data)> _lru = [];
    private readonly SemaphoreSlim _ioGate = new(1, 1);

    public BlockCachedByteSource(IFileByteSource inner, int maxBlocks = 128)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _maxBlocks = Math.Max(4, maxBlocks);
    }

    public string FullPath => _inner.FullPath;
    public string FileName => _inner.FileName;
    public long TotalSize => _inner.TotalSize;

    public async Task<byte[]> ReadRangeAsync(long offset, int length, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || length <= 0)
        {
            return [];
        }

        var maxLen = Math.Clamp(length, 1, 1_048_576);
        var knownTotal = _inner.TotalSize;
        if (knownTotal > 0 && offset >= knownTotal)
        {
            return [];
        }

        using var ms = new MemoryStream(Math.Min(maxLen, 65536));
        var remaining = maxLen;
        var cursor = offset;

        while (remaining > 0)
        {
            var blockIndex = cursor / BlockSize;
            var blockOffset = (int)(cursor % BlockSize);
            var blockData = await GetBlockAsync(blockIndex, cancellationToken).ConfigureAwait(false);
            if (blockOffset >= blockData.Length)
            {
                break;
            }

            var take = Math.Min(remaining, blockData.Length - blockOffset);
            ms.Write(blockData, blockOffset, take);
            cursor += take;
            remaining -= take;

            if (blockData.Length < BlockSize)
            {
                break;
            }
        }

        return ms.ToArray();
    }

    private async Task<byte[]> GetBlockAsync(long blockIndex, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(blockIndex, out var existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return existing.Value.Data;
            }
        }

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_map.TryGetValue(blockIndex, out var existing))
                {
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                    return existing.Value.Data;
                }
            }

            var data = await _inner.ReadRangeAsync(blockIndex * BlockSize, BlockSize, cancellationToken)
                .ConfigureAwait(false);

            lock (_gate)
            {
                if (!_map.ContainsKey(blockIndex))
                {
                    var node = new LinkedListNode<(long, byte[])>((blockIndex, data));
                    _lru.AddFirst(node);
                    _map[blockIndex] = node;

                    while (_map.Count > _maxBlocks && _lru.Last is { } victim)
                    {
                        _lru.RemoveLast();
                        _map.Remove(victim.Value.BlockIndex);
                    }
                }
            }

            return data;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public void Dispose()
    {
        _inner.Dispose();
        _ioGate.Dispose();
    }
}
