// SPDX-License-Identifier: MIT

namespace Everything3.Net;

/// <summary>
/// Mutable search query configuration sent over the Everything 1.5 named-pipe IPC protocol.
/// </summary>
public sealed class Everything3SearchState
{
    public const int DefaultViewportCount = 2000;

    private readonly List<Everything3SortSpec> _sorts = [];
    private readonly List<Everything3PropertyId> _requestedProperties = [];

    public string SearchText { get; set; } = string.Empty;

    public bool MatchCase { get; set; }

    public bool MatchWholeWord { get; set; }

    public bool MatchPath { get; set; }

    public bool MatchDiacritics { get; set; }

    public bool MatchPrefix { get; set; }

    public bool MatchSuffix { get; set; }

    public bool IgnorePunctuation { get; set; }

    public bool IgnoreWhitespace { get; set; }

    /// <summary>
    /// Enables Everything's global <c>REGEX</c> search flag on the wire.
    /// Cannot be combined with <see cref="FoldersOnly"/> or <see cref="FilesOnly"/> (throws <see cref="ArgumentException"/>);
    /// set <c>Regex = false</c> and use inline <c>regex:</c> syntax in <see cref="SearchText"/> instead.
    /// </summary>
    public bool Regex { get; set; }

    public Everything3FoldersFirst FoldersFirst { get; set; } = Everything3FoldersFirst.Ascending;

    public bool RequestTotalSize { get; set; }

    public bool HideResultOmissions { get; set; }

    public bool SortMix { get; set; }

    public bool Force { get; set; }

    /// <summary>
    /// Convenience filter mapped to Everything 1.5's <c>folder:</c> search syntax on the wire
    /// (Everything SDK 3 has no separate folders-only wire flag).
    /// Cannot be combined with <see cref="Regex"/> = <c>true</c> (throws <see cref="ArgumentException"/>);
    /// use inline <c>regex:</c> syntax in <see cref="SearchText"/> with <c>Regex = false</c> instead.
    /// </summary>
    public bool FoldersOnly { get; set; }

    /// <summary>
    /// Convenience filter mapped to Everything 1.5's <c>file:</c> search syntax on the wire
    /// (Everything SDK 3 has no separate files-only wire flag).
    /// Cannot be combined with <see cref="Regex"/> = <c>true</c> (throws <see cref="ArgumentException"/>);
    /// use inline <c>regex:</c> syntax in <see cref="SearchText"/> with <c>Regex = false</c> instead.
    /// </summary>
    public bool FilesOnly { get; set; }

    public uint ViewportOffset { get; set; }

    public uint ViewportCount { get; set; } = DefaultViewportCount;

    public IReadOnlyList<Everything3SortSpec> Sorts => _sorts;

    public IReadOnlyList<Everything3PropertyId> RequestedProperties => _requestedProperties;

    public Everything3SearchState AddPropertyRequest(Everything3PropertyId propertyId)
    {
        if (!_requestedProperties.Contains(propertyId))
        {
            _requestedProperties.Add(propertyId);
        }

        return this;
    }

    public Everything3SearchState SetSort(Everything3PropertyId propertyId, bool ascending = true)
    {
        _sorts.Clear();
        _sorts.Add(new Everything3SortSpec(
            propertyId,
            ascending ? Everything3SortDirection.Ascending : Everything3SortDirection.Descending));
        return this;
    }

    public Everything3SearchState AddSort(Everything3PropertyId propertyId, bool ascending = true)
    {
        _sorts.Add(new Everything3SortSpec(
            propertyId,
            ascending ? Everything3SortDirection.Ascending : Everything3SortDirection.Descending));
        return this;
    }

    public Everything3SearchState ClearSorts()
    {
        _sorts.Clear();
        return this;
    }

    public Everything3SearchState Clone()
    {
        var copy = new Everything3SearchState
        {
            SearchText = SearchText,
            MatchCase = MatchCase,
            MatchWholeWord = MatchWholeWord,
            MatchPath = MatchPath,
            MatchDiacritics = MatchDiacritics,
            MatchPrefix = MatchPrefix,
            MatchSuffix = MatchSuffix,
            IgnorePunctuation = IgnorePunctuation,
            IgnoreWhitespace = IgnoreWhitespace,
            Regex = Regex,
            FoldersFirst = FoldersFirst,
            RequestTotalSize = RequestTotalSize,
            HideResultOmissions = HideResultOmissions,
            SortMix = SortMix,
            Force = Force,
            FoldersOnly = FoldersOnly,
            FilesOnly = FilesOnly,
            ViewportOffset = ViewportOffset,
            ViewportCount = ViewportCount,
        };
        copy._sorts.AddRange(_sorts);
        copy._requestedProperties.AddRange(_requestedProperties);
        return copy;
    }
}
