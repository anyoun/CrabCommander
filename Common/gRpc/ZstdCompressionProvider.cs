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

using System.IO.Compression;
using Grpc.Net.Compression;
using ZstdSharp;

namespace CrabCommander.Common.gRpc;

/// <summary>
/// gRPC <see cref="ICompressionProvider"/> backed by pure-managed Zstandard (<c>ZstdSharp.Port</c>).
/// </summary>
public sealed class ZstdCompressionProvider : ICompressionProvider
{
    public const string Name = "zstd";

    private readonly CompressionLevel _defaultCompressionLevel;

    public ZstdCompressionProvider(CompressionLevel? defaultCompressionLevel = null)
    {
        _defaultCompressionLevel = defaultCompressionLevel ?? CompressionLevel.Optimal;
    }

    public string EncodingName => Name;

    public Stream CreateCompressionStream(Stream stream, CompressionLevel? compressionLevel)
    {
        var level = MapLevel(compressionLevel ?? _defaultCompressionLevel);
        return new CompressionStream(stream, level: level, bufferSize: 0, leaveOpen: true);
    }

    public Stream CreateDecompressionStream(Stream stream)
    {
        return new DecompressionStream(stream, bufferSize: 0, checkEndOfStream: true, leaveOpen: true);
    }

    internal static int MapLevel(CompressionLevel level) => level switch
    {
        CompressionLevel.Fastest => 1,
        CompressionLevel.Optimal => 3,
        CompressionLevel.SmallestSize => 9,
        // Zstandard treats level 0 as default (level 3) rather than uncompressed, so map
        // NoCompression to the fastest valid compression level (1) if ever passed.
        CompressionLevel.NoCompression => 1,
        _ => 3,
    };
}
