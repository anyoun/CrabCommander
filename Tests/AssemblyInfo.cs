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

// The headless Avalonia tests (CommandPaletteGestureTests) start a real Avalonia dispatcher and
// compositor inside this process, and both are process-wide singletons: the first thread that touches
// Dispatcher.UIThread owns it for the rest of the run. Several other tests here construct Avalonia
// types (DialogService, fonts) without a headless session, so when xunit runs collections in parallel
// they can claim that dispatcher in between a headless test's reset and its platform initialization,
// and the compositor then throws "The calling thread cannot access this object because a different
// thread owns it". Running the collections one at a time removes the race; these tests are I/O bound,
// so the sequential run costs nothing measurable.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
