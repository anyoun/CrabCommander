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

using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia.Media.Imaging;

namespace CrabCommander.UI.Preview;

/// <summary>
/// Bounded in-memory L1 LRU cache of decoded Avalonia <see cref="Bitmap"/> instances.
/// Entries are reference-counted via <see cref="BitmapLease"/> so eviction or <see cref="Clear"/>
/// never disposes a bitmap while a render pass is still drawing it.
/// </summary>
public sealed class BitmapL1Cache : IDisposable
{
    public const int DefaultCapacity = 256;

    internal sealed class CacheEntry
    {
        private int _refCount = 1; // 1 ref owned by the cache itself.

        public CacheEntry(string key, Bitmap bitmap)
        {
            Key = key;
            Bitmap = bitmap;
        }

        public string Key { get; }
        public Bitmap Bitmap { get; }

        public bool TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                try { Bitmap.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// Active borrow of a cached <see cref="Avalonia.Media.Imaging.Bitmap"/> that keeps the underlying
    /// native Skia surface alive until disposed, even if evicted from the LRU cache mid-frame.
    /// </summary>
    public sealed class BitmapLease : IDisposable
    {
        private CacheEntry? _entry;

        internal BitmapLease(CacheEntry entry)
        {
            _entry = entry;
        }

        public Bitmap Bitmap => (_entry ?? throw new ObjectDisposedException(nameof(BitmapLease))).Bitmap;

        public void Dispose()
        {
            Interlocked.Exchange(ref _entry, null)?.Release();
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();
    private int _capacity;

    public BitmapL1Cache(int capacity = DefaultCapacity)
    {
        _capacity = Math.Clamp(capacity, 8, 8192);
    }

    /// <summary>Raised after <see cref="Clear"/> empties the cache so active thumbnail views can repaint.</summary>
    public event EventHandler? Cleared;

    public int Capacity
    {
        get => Volatile.Read(ref _capacity);
        set
        {
            var clamped = Math.Clamp(value, 8, 8192);
            List<CacheEntry> evicted;
            lock (_gate)
            {
                _capacity = clamped;
                evicted = TrimLocked();
            }

            ReleaseAll(evicted);
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _map.Count;
            }
        }
    }

    public bool Contains(string cacheKey)
    {
        lock (_gate)
        {
            return _map.ContainsKey(cacheKey);
        }
    }

    /// <summary>
    /// Acquires a ref-counted <see cref="BitmapLease"/> for <paramref name="cacheKey"/>, promoting it
    /// to most-recently-used. Callers must dispose the returned lease after drawing.
    /// </summary>
    public bool TryAcquire(string cacheKey, out BitmapLease? lease)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(cacheKey, out var node) && node.Value.TryAddRef())
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                lease = new BitmapLease(node.Value);
                return true;
            }
        }

        lease = null;
        return false;
    }

    public bool TryGet(string cacheKey, out Bitmap? bitmap)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(cacheKey, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }

        bitmap = null;
        return false;
    }

    public void Put(string cacheKey, Bitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        List<CacheEntry> toRelease = [];
        lock (_gate)
        {
            if (_map.TryGetValue(cacheKey, out var existing))
            {
                _lru.Remove(existing);
                _map.Remove(cacheKey);
                if (!ReferenceEquals(existing.Value.Bitmap, bitmap))
                {
                    toRelease.Add(existing.Value);
                }
            }

            var entry = new CacheEntry(cacheKey, bitmap);
            var node = new LinkedListNode<CacheEntry>(entry);
            _lru.AddFirst(node);
            _map[cacheKey] = node;
            toRelease.AddRange(TrimLocked());
        }

        ReleaseAll(toRelease);
    }

    public void Clear()
    {
        List<CacheEntry> toRelease;
        lock (_gate)
        {
            toRelease = new List<CacheEntry>(_lru);
            _lru.Clear();
            _map.Clear();
        }

        ReleaseAll(toRelease);
        Cleared?.Invoke(this, EventArgs.Empty);
    }

    private List<CacheEntry> TrimLocked()
    {
        List<CacheEntry> victims = [];
        while (_map.Count > _capacity && _lru.Last is { } victim)
        {
            _lru.RemoveLast();
            _map.Remove(victim.Value.Key);
            victims.Add(victim.Value);
        }
        return victims;
    }

    private static void ReleaseAll(List<CacheEntry> entries)
    {
        foreach (var entry in entries)
        {
            entry.Release();
        }
    }

    public void Dispose() => Clear();
}
