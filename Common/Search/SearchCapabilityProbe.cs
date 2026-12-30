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
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using CrabCommander.Common.Search.Adapters;

namespace CrabCommander.Common.Search;

/// <summary>
/// Thread-safe per-session capability probe caching external indexer availability keyed by
/// custom tool/instance overrides.
/// </summary>
public sealed class SearchCapabilityProbe
{
    public static SearchToolStatus BuiltInFullTextStatus { get; } = new(
        ToolName: "internal",
        ResolvedPath: string.Empty,
        Version: ".NET 10 SIMD",
        IsAvailable: true,
        StatusCode: "ready",
        DiagnosticMessage: "Built-in .NET 10 SIMD + NonBacktracking content search engine.");

    public static readonly TimeSpan DefaultNegativeCacheTtl = TimeSpan.FromSeconds(10);

    private readonly string _hostOs;
    private readonly IIndexedSearchAdapter? _adapter;
    private readonly long _negativeCacheTtlTicks;
    private readonly Func<long> _clockTicks;
    private readonly ConcurrentDictionary<(string PlocatePath, string EverythingInstance), CachedProbeEntry> _cache = new();

    private sealed record CachedProbeEntry(SearchCapabilities Capabilities, long ExpiresAtTicks);

    public SearchCapabilityProbe(
        IIndexedSearchAdapter? adapter = null,
        string? hostOs = null,
        TimeSpan? negativeCacheTtl = null,
        Func<long>? clockTicks = null)
    {
        _hostOs = hostOs ?? DetectHostOs();
        _adapter = adapter ?? CreateDefaultAdapter(_hostOs);
        var ttl = negativeCacheTtl ?? DefaultNegativeCacheTtl;
        _negativeCacheTtlTicks = ttl <= TimeSpan.Zero ? 0 : (long)(ttl.TotalSeconds * Stopwatch.Frequency);
        _clockTicks = clockTicks ?? Stopwatch.GetTimestamp;
    }

    public IIndexedSearchAdapter? ActiveAdapter => _adapter;

    public string HostOs => _hostOs;

    public async Task<SearchCapabilities> ProbeAsync(
        SearchProbeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effective = options ?? new SearchProbeOptions();
        var key = (
            PlocatePath: effective.CustomPlocatePath?.Trim() ?? string.Empty,
            EverythingInstance: effective.CustomEverythingInstance?.Trim() ?? string.Empty);

        var now = _clockTicks();
        if (!effective.ForceRefresh && _cache.TryGetValue(key, out var cached) && now < cached.ExpiresAtTicks)
        {
            return cached.Capabilities;
        }

        SearchToolStatus indexedStatus;
        if (_adapter is null)
        {
            indexedStatus = new SearchToolStatus(
                ToolName: "none",
                ResolvedPath: string.Empty,
                Version: string.Empty,
                IsAvailable: false,
                StatusCode: "not_installed",
                DiagnosticMessage: $"No external indexer adapter is configured for '{_hostOs}'.");
        }
        else
        {
            indexedStatus = await _adapter.ProbeAsync(effective, cancellationToken).ConfigureAwait(false);
        }

        var capabilities = new SearchCapabilities(
            HostOs: _hostOs,
            IndexedSearch: indexedStatus,
            FullTextSearch: BuiltInFullTextStatus);

        var expiresAt = indexedStatus.IsAvailable
            ? long.MaxValue
            : _negativeCacheTtlTicks == 0
                ? long.MinValue
                : _clockTicks() + _negativeCacheTtlTicks;
        _cache[key] = new CachedProbeEntry(capabilities, expiresAt);
        return capabilities;
    }

    public static string DetectHostOs() =>
        OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
                : "linux";

    public static IIndexedSearchAdapter? CreateDefaultAdapter(string hostOs) => hostOs switch
    {
        "windows" => new EverythingSdk3Adapter(),
        "macos" => new SpotlightAdapter(),
        "linux" => new PlocateAdapter(),
        _ => null,
    };
}
