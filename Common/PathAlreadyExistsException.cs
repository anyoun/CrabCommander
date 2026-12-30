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
using System.IO;

namespace CrabCommander.Common;

/// <summary>
/// Raised when creating or renaming an entry would collide with a file or directory that already
/// exists at the target path.
/// </summary>
public sealed class PathAlreadyExistsException : IOException
{
	public PathAlreadyExistsException(string message)
		: base(message)
	{
	}

	public PathAlreadyExistsException(string message, Exception? innerException)
		: base(message, innerException)
	{
	}
}
