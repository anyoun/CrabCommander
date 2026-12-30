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

using System.IO;
using System.Threading;

namespace CrabCommander.Common;

internal static class SafeDriveInfo
{
    private static readonly Lock EnumerationLock = new();

    /// <summary>
    /// Returns mounted drives safely across threads.
    /// On macOS and FreeBSD, .NET's <c>GetAllMountPoints</c> calls <c>getmntinfo(3)</c>, which owns a
    /// non-thread-safe static buffer that can be freed/reallocated concurrently, so calls are serialized
    /// on those platforms only.
    /// </summary>
    public static DriveInfo[] GetDrives()
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            lock (EnumerationLock)
            {
                return DriveInfo.GetDrives();
            }
        }

        return DriveInfo.GetDrives();
    }
}
