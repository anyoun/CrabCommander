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

using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace CrabCommander.Common.Preview;

public sealed class ThumbCacheEntry
{
    [Key]
    public string CacheKey { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public long MtimeUtcTicks { get; set; }
    public int BucketSize { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long DiskBytes { get; set; }
    public string RelativeFilePath { get; set; } = string.Empty;
    public long LastAccessedUtcTicks { get; set; }
}

public sealed class PoisonPillEntry
{
    [Key]
    public string CacheKey { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public long MtimeUtcTicks { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
    public long RecordedUtcTicks { get; set; }
}

/// <summary>
/// Per-server client-side SQLite index for cached thumbnails and poison-pill entries.
/// Deliberately stored outside <c>settings.db</c> inside each server's thumb-cache folder.
/// </summary>
public sealed class ThumbnailCacheDbContext(DbContextOptions<ThumbnailCacheDbContext> options) : DbContext(options)
{
    public DbSet<ThumbCacheEntry> ThumbCacheEntries { get; set; }
    public DbSet<PoisonPillEntry> PoisonPillEntries { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ThumbCacheEntry>(e =>
        {
            e.HasKey(x => x.CacheKey);
            e.HasIndex(x => x.LastAccessedUtcTicks);
            e.HasIndex(x => new { x.FullPath, x.BucketSize });
        });

        modelBuilder.Entity<PoisonPillEntry>(e =>
        {
            e.HasKey(x => x.CacheKey);
            e.HasIndex(x => x.FullPath);
        });
    }
}
