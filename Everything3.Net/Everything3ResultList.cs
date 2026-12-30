// SPDX-License-Identifier: MIT

namespace Everything3.Net;

/// <summary>
/// A single file or directory hit returned by Everything 1.5.
/// </summary>
public sealed class Everything3ResultItem
{
    private readonly Dictionary<Everything3PropertyId, object?> _properties;

    public Everything3ResultItem(bool isFolder, IReadOnlyDictionary<Everything3PropertyId, object?> properties)
    {
        IsFolder = isFolder;
        _properties = new Dictionary<Everything3PropertyId, object?>(properties);
    }

    public bool IsFolder { get; }

    public IReadOnlyDictionary<Everything3PropertyId, object?> Properties => _properties;

    public bool TryGetProperty<T>(Everything3PropertyId propertyId, out T? value)
    {
        if (_properties.TryGetValue(propertyId, out var raw) && raw is T typed)
        {
            value = typed;
            return true;
        }

        value = default;
        return false;
    }

    public string GetName() => TryGetProperty<string>(Everything3PropertyId.Name, out var v) ? v ?? string.Empty : string.Empty;

    public string GetPath() => TryGetProperty<string>(Everything3PropertyId.Path, out var v) ? v ?? string.Empty : string.Empty;

    public string GetFullPathAndName()
    {
        if (TryGetProperty<string>(Everything3PropertyId.FullPathAndName, out var full) && !string.IsNullOrEmpty(full))
        {
            return full;
        }

        var path = GetPath();
        var name = GetName();
        if (string.IsNullOrEmpty(path))
        {
            return name;
        }

        if (string.IsNullOrEmpty(name))
        {
            return path;
        }

        return path.EndsWith('\\') || path.EndsWith('/') ? path + name : path + "\\" + name;
    }

    public long? GetSize()
    {
        if (!_properties.TryGetValue(Everything3PropertyId.Size, out var raw) || raw is null)
        {
            return null;
        }

        return raw switch
        {
            long l when l >= 0 => l,
            ulong ul when ul <= long.MaxValue => (long)ul,
            uint ui => ui,
            int i when i >= 0 => i,
            _ => null,
        };
    }

    public DateTime? GetDateModifiedUtc() =>
        TryGetProperty<DateTime>(Everything3PropertyId.DateModified, out var dt) ? dt : null;

    public DateTime? GetDateCreatedUtc() =>
        TryGetProperty<DateTime>(Everything3PropertyId.DateCreated, out var dt) ? dt : null;

    public DateTime? GetDateAccessedUtc() =>
        TryGetProperty<DateTime>(Everything3PropertyId.DateAccessed, out var dt) ? dt : null;

    public uint? GetAttributes()
    {
        if (!_properties.TryGetValue(Everything3PropertyId.Attributes, out var raw) || raw is null)
        {
            return null;
        }

        var value = raw switch
        {
            uint u => u,
            int i when i >= 0 => (uint)i,
            ulong ul when ul <= uint.MaxValue => (uint)ul,
            _ => (uint?)null,
        };

        return value == uint.MaxValue ? null : value;
    }
}

/// <summary>
/// A paginated result set returned by <see cref="Everything3Client.SearchAsync"/>.
/// </summary>
public sealed class Everything3ResultList
{
    public Everything3ResultList(
        ulong totalFolderCount,
        ulong totalFileCount,
        uint viewportOffset,
        uint viewportCount,
        IReadOnlyList<Everything3ResultItem> items,
        ulong? totalResultSize = null)
    {
        TotalFolderCount = totalFolderCount;
        TotalFileCount = totalFileCount;
        ViewportOffset = viewportOffset;
        ViewportCount = viewportCount;
        Items = items;
        TotalResultSize = totalResultSize;
    }

    public ulong TotalFolderCount { get; }

    public ulong TotalFileCount { get; }

    public ulong TotalItemCount => TotalFolderCount + TotalFileCount;

    public ulong? TotalResultSize { get; }

    public uint ViewportOffset { get; }

    public uint ViewportCount { get; }

    public IReadOnlyList<Everything3ResultItem> Items { get; }

    public string GetName(int index) => Items[index].GetName();

    public string GetPath(int index) => Items[index].GetPath();

    public string GetFullPathAndName(int index) => Items[index].GetFullPathAndName();

    public long? GetSize(int index) => Items[index].GetSize();

    public DateTime? GetDateModifiedUtc(int index) => Items[index].GetDateModifiedUtc();

    public uint? GetAttributes(int index) => Items[index].GetAttributes();

    public bool IsFolder(int index) => Items[index].IsFolder;
}
