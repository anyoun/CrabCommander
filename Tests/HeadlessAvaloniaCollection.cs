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

using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Serializes all tests that host a <see cref="HeadlessAvaloniaFixture"/> session.
/// Avalonia binds <c>Application.Current</c> and <c>Dispatcher.UIThread</c> globally, so running
/// multiple <see cref="Avalonia.Headless.HeadlessUnitTestSession"/> dispatchers concurrently across
/// xUnit test collections causes cross-thread dispatcher checks and theme/resource races.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HeadlessAvaloniaCollection : ICollectionFixture<HeadlessAvaloniaFixture>
{
	public const string Name = "headless-avalonia";
}
