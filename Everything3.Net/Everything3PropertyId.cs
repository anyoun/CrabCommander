// SPDX-License-Identifier: MIT

namespace Everything3.Net;

/// <summary>
/// Standard Everything SDK 3 property identifiers.
/// Matches <c>EVERYTHING3_PROPERTY_ID_*</c> in <c>include/Everything3.h</c>.
/// </summary>
public enum Everything3PropertyId : uint
{
    Name = 0,
    Path = 1,
    Size = 2,
    Extension = 3,
    Type = 4,
    DateModified = 5,
    DateCreated = 6,
    DateAccessed = 7,
    Attributes = 8,
    FullPathAndName = 240,
}

/// <summary>
/// Wire encoding type tags for serialized property values in a search response header.
/// Matches <c>EVERYTHING3_PROPERTY_VALUE_TYPE_*</c> in <c>include/Everything3.h</c>.
/// </summary>
public enum Everything3PropertyValueType : byte
{
    Null = 0,
    Byte = 1,
    Word = 2,
    Dword = 3,
    DwordFixedQ1K = 4,
    UInt64 = 5,
    UInt128 = 6,
    Dimensions = 7,
    PString = 8,
    PStringMultiString = 9,
    PStringStringReference = 10,
    SizeT = 11,
    Int32FixedQ1K = 12,
    Int32FixedQ1M = 13,
    PStringFolderReference = 14,
    PStringFileOrFolderReference = 15,
    Blob8 = 16,
    DwordGetText = 17,
    WordGetText = 18,
    Blob16 = 19,
    ByteGetText = 20,
    PropVariant = 21,
}

/// <summary>
/// Folder ordering mode for Everything SDK 3 search results.
/// </summary>
public enum Everything3FoldersFirst : byte
{
    Ascending = 0,
    Always = 1,
    Never = 2,
    Descending = 3,
}

/// <summary>
/// Sort order direction for an Everything search sort specification.
/// </summary>
public enum Everything3SortDirection : byte
{
    Descending = 0,
    Ascending = 1,
}

/// <summary>
/// A single property sort clause attached to an <see cref="Everything3SearchState"/>.
/// </summary>
public sealed record Everything3SortSpec(Everything3PropertyId PropertyId, Everything3SortDirection Direction);
