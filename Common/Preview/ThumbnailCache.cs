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

using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.Common.Preview;

public sealed record ThumbnailCacheStats(int EntryCount, long TotalDiskBytes, int PoisonPillCount);

public sealed record CachedThumbnailData(byte[] WebpBytes, int Width, int Height);

/// <summary>
/// Client-side per-server LRU disk cache storing compact WebP thumbnails alongside a dedicated
/// SQLite index (<c>thumbnails.db</c>), strictly separated from <c>settings.db</c>.
/// </summary>
public sealed class ThumbnailCache : IDisposable
{
    public const int DefaultDiskBudgetMb = 512;

    private readonly string _cacheDir;
    private readonly string _dbPath;
    private readonly DbContextOptions<ThumbnailCacheDbContext> _dbOptions;
    private readonly object _gate = new();
    private long _maxDiskBytes;

    public ThumbnailCache(
        string serverKey,
        long maxDiskBytes = DefaultDiskBudgetMb * 1024L * 1024L,
        string? cacheRootDirectory = null)
    {
        ServerKey = string.IsNullOrWhiteSpace(serverKey) ? "local" : serverKey;
        _maxDiskBytes = Math.Max(4 * 1024 * 1024L, maxDiskBytes);
        var root = cacheRootDirectory ?? GetDefaultCacheRoot();
        _cacheDir = GetServerDirectory(root, ServerKey);
        System.IO.Directory.CreateDirectory(_cacheDir);
        _dbPath = Path.Combine(_cacheDir, "thumbnails.db");
        _dbOptions = new DbContextOptionsBuilder<ThumbnailCacheDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;

        lock (_gate)
        {
            using var db = CreateDb();
            db.Database.EnsureCreated();
        }
    }

    public string ServerKey { get; }
    public string CacheDirectory => _cacheDir;
    public string DatabasePath => _dbPath;

    public long MaxDiskBytes
    {
        get => Interlocked.Read(ref _maxDiskBytes);
        set
        {
            Interlocked.Exchange(ref _maxDiskBytes, Math.Max(1024 * 1024L, value));
            EnforceBudget();
        }
    }

    public static string GetDefaultCacheRoot() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CrabCommander",
            "thumb-cache");

    public static string GetServerDirectory(string rootDir, string serverKey) =>
        Path.Combine(rootDir, SanitizeServerKey(serverKey));

    public static string SanitizeServerKey(string serverKey)
    {
        if (string.IsNullOrWhiteSpace(serverKey))
        {
            return "local";
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(serverKey.Trim()));
        var hash = Convert.ToHexString(bytes)[..12].ToLowerInvariant();
        var sb = new StringBuilder();
        foreach (var ch in serverKey)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '_');
            if (sb.Length >= 32) break;
        }
        var prefix = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(prefix) ? hash : $"{prefix}-{hash}";
    }

    public static string ComputeCacheKey(string fullPath, long fileSize, long mtimeUtcTicks, int bucketSize)
    {
        var raw = $"{fullPath}|{fileSize}|{mtimeUtcTicks}|{bucketSize}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    public CachedThumbnailData? TryGet(string fullPath, long fileSize, long mtimeUtcTicks, int bucketSize)
    {
        var key = ComputeCacheKey(fullPath, fileSize, mtimeUtcTicks, bucketSize);
        lock (_gate)
        {
            using var db = CreateDb();
            var entry = db.ThumbCacheEntries.Find(key);
            if (entry is null)
            {
                return null;
            }

            var diskPath = Path.Combine(_cacheDir, entry.RelativeFilePath);
            if (!File.Exists(diskPath))
            {
                db.ThumbCacheEntries.Remove(entry);
                db.SaveChanges();
                return null;
            }

            try
            {
                var bytes = File.ReadAllBytes(diskPath);
                entry.LastAccessedUtcTicks = DateTime.UtcNow.Ticks;
                db.SaveChanges();
                return new CachedThumbnailData(bytes, entry.Width, entry.Height);
            }
            catch
            {
                return null;
            }
        }
    }

    public bool IsPoisonPill(string fullPath, long fileSize, long mtimeUtcTicks, int bucketSize)
    {
        var key = ComputeCacheKey(fullPath, fileSize, mtimeUtcTicks, bucketSize);
        lock (_gate)
        {
            using var db = CreateDb();
            return db.PoisonPillEntries.Any(p => p.CacheKey == key);
        }
    }

    public void RecordPoisonPill(string fullPath, long fileSize, long mtimeUtcTicks, int bucketSize, string errorMessage)
    {
        var key = ComputeCacheKey(fullPath, fileSize, mtimeUtcTicks, bucketSize);
        lock (_gate)
        {
            using var db = CreateDb();
            var existing = db.PoisonPillEntries.Find(key);
            if (existing is null)
            {
                db.PoisonPillEntries.Add(new PoisonPillEntry
                {
                    CacheKey = key,
                    FullPath = fullPath,
                    FileSize = fileSize,
                    MtimeUtcTicks = mtimeUtcTicks,
                    ErrorMessage = errorMessage,
                    RecordedUtcTicks = DateTime.UtcNow.Ticks,
                });
            }
            else
            {
                existing.ErrorMessage = errorMessage;
                existing.RecordedUtcTicks = DateTime.UtcNow.Ticks;
            }
            db.SaveChanges();
        }
    }

    public void Put(
        string fullPath,
        long fileSize,
        long mtimeUtcTicks,
        int bucketSize,
        int width,
        int height,
        byte[] webpBytes)
    {
        var key = ComputeCacheKey(fullPath, fileSize, mtimeUtcTicks, bucketSize);
        var relPath = Path.Combine(key[..2], $"{key}.webp");
        var absPath = Path.Combine(_cacheDir, relPath);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(absPath)!);
        File.WriteAllBytes(absPath, webpBytes);

        lock (_gate)
        {
            using var db = CreateDb();

            // Remove stale variants for the same file path & bucket size
            var stale = db.ThumbCacheEntries
                .Where(e => e.FullPath == fullPath && e.BucketSize == bucketSize && e.CacheKey != key)
                .ToList();
            foreach (var old in stale)
            {
                DeleteFileQuietly(Path.Combine(_cacheDir, old.RelativeFilePath));
                db.ThumbCacheEntries.Remove(old);
            }

            // Clear any earlier poison-pill on success
            var pill = db.PoisonPillEntries.Find(key);
            if (pill is not null)
            {
                db.PoisonPillEntries.Remove(pill);
            }

            var existing = db.ThumbCacheEntries.Find(key);
            var now = DateTime.UtcNow.Ticks;
            if (existing is null)
            {
                db.ThumbCacheEntries.Add(new ThumbCacheEntry
                {
                    CacheKey = key,
                    FullPath = fullPath,
                    FileSize = fileSize,
                    MtimeUtcTicks = mtimeUtcTicks,
                    BucketSize = bucketSize,
                    Width = width,
                    Height = height,
                    DiskBytes = webpBytes.Length,
                    RelativeFilePath = relPath,
                    LastAccessedUtcTicks = now,
                });
            }
            else
            {
                existing.Width = width;
                existing.Height = height;
                existing.DiskBytes = webpBytes.Length;
                existing.RelativeFilePath = relPath;
                existing.LastAccessedUtcTicks = now;
            }

            db.SaveChanges();
            EvictOverBudgetLocked(db);
        }
    }

    public void EnforceBudget()
    {
        lock (_gate)
        {
            using var db = CreateDb();
            EvictOverBudgetLocked(db);
        }
    }

    private void EvictOverBudgetLocked(ThumbnailCacheDbContext db)
    {
        var budget = MaxDiskBytes;
        var total = db.ThumbCacheEntries.Sum(e => (long?)e.DiskBytes) ?? 0L;
        if (total <= budget)
        {
            return;
        }

        var victims = db.ThumbCacheEntries
            .OrderBy(e => e.LastAccessedUtcTicks)
            .ToList();

        foreach (var victim in victims)
        {
            if (total <= budget)
            {
                break;
            }

            total -= victim.DiskBytes;
            DeleteFileQuietly(Path.Combine(_cacheDir, victim.RelativeFilePath));
            db.ThumbCacheEntries.Remove(victim);
        }

        db.SaveChanges();
    }

    public ThumbnailCacheStats GetStats()
    {
        lock (_gate)
        {
            using var db = CreateDb();
            var count = db.ThumbCacheEntries.Count();
            var bytes = db.ThumbCacheEntries.Sum(e => (long?)e.DiskBytes) ?? 0L;
            var pills = db.PoisonPillEntries.Count();
            return new ThumbnailCacheStats(count, bytes, pills);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            using var db = CreateDb();
            var files = db.ThumbCacheEntries.Select(e => e.RelativeFilePath).ToList();
            db.ThumbCacheEntries.RemoveRange(db.ThumbCacheEntries);
            db.PoisonPillEntries.RemoveRange(db.PoisonPillEntries);
            db.SaveChanges();

            foreach (var rel in files)
            {
                DeleteFileQuietly(Path.Combine(_cacheDir, rel));
            }
        }
    }

    public static ThumbnailCacheStats GetStatsAcrossServers(string? cacheRootDirectory = null)
    {
        var root = cacheRootDirectory ?? GetDefaultCacheRoot();
        if (!System.IO.Directory.Exists(root))
        {
            return new ThumbnailCacheStats(0, 0, 0);
        }

        var count = 0;
        long bytes = 0;
        var pills = 0;
        foreach (var dir in System.IO.Directory.GetDirectories(root))
        {
            var dbFile = Path.Combine(dir, "thumbnails.db");
            if (!File.Exists(dbFile))
            {
                continue;
            }

            try
            {
                var opts = new DbContextOptionsBuilder<ThumbnailCacheDbContext>()
                    .UseSqlite($"Data Source={dbFile}")
                    .Options;
                using var db = new ThumbnailCacheDbContext(opts);
                count += db.ThumbCacheEntries.Count();
                bytes += db.ThumbCacheEntries.Sum(e => (long?)e.DiskBytes) ?? 0L;
                pills += db.PoisonPillEntries.Count();
            }
            catch
            {
            }
        }

        return new ThumbnailCacheStats(count, bytes, pills);
    }

    public static void ClearAllServers(string? cacheRootDirectory = null)
    {
        var root = cacheRootDirectory ?? GetDefaultCacheRoot();
        if (!System.IO.Directory.Exists(root))
        {
            return;
        }

        foreach (var dir in System.IO.Directory.GetDirectories(root))
        {
            var dbFile = Path.Combine(dir, "thumbnails.db");
            if (File.Exists(dbFile))
            {
                try
                {
                    var opts = new DbContextOptionsBuilder<ThumbnailCacheDbContext>()
                        .UseSqlite($"Data Source={dbFile}")
                        .Options;
                    using var db = new ThumbnailCacheDbContext(opts);
                    db.ThumbCacheEntries.RemoveRange(db.ThumbCacheEntries);
                    db.PoisonPillEntries.RemoveRange(db.PoisonPillEntries);
                    db.SaveChanges();
                }
                catch
                {
                }
            }

            foreach (var sub in System.IO.Directory.GetDirectories(dir))
            {
                try { System.IO.Directory.Delete(sub, recursive: true); } catch { }
            }
        }
    }

    private ThumbnailCacheDbContext CreateDb() => new(_dbOptions);

    private static void DeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
    }
}
