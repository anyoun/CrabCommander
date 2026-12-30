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

using System.Collections.Generic;
using CrabCommander.Common;
using CrabCommander.UI.Models;
using CrabCommander.UI.ViewModels;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// The one dialog both F5 and F6 go through: what it says, and the whole-batch collision answer
/// it hands back. Skip is the default, so nothing is overwritten without a choice.
/// </summary>
public class TransferConfirmViewModelTests
{
    private static TransferConfirmViewModel Create(TransferKind kind, params string[] sources)
        => new(new TransferOptions
        {
            SourcePaths = new List<string>(sources),
            DestinationDirectory = "/target",
            Kind = kind,
        });

    [Fact]
    public void Copy_OneFile_DescribesTheFileAndTheDestination()
    {
        var vm = Create(TransferKind.Copy, "/path/to/file.txt");

        Assert.Equal("Copy \"file.txt\" to", vm.SourceDescription);
        Assert.Equal("/target", vm.TargetPath);
    }

    [Fact]
    public void Move_OneFile_DescribesTheMove()
    {
        var vm = Create(TransferKind.Move, "/path/to/file.txt");

        Assert.Equal("Move \"file.txt\" to", vm.SourceDescription);
    }

    [Fact]
    public void Copy_SeveralFiles_CountsThem()
    {
        var vm = Create(TransferKind.Copy, "/path/to/file1.txt", "/path/to/file2.txt");

        Assert.Equal("Copy 2 item(s) to", vm.SourceDescription);
    }

    [Fact]
    public void Collision_DefaultsToSkipAndOffersAllThreeChoices()
    {
        var vm = Create(TransferKind.Copy, "/path/to/file.txt");

        Assert.Equal(
            new[] { TransferConfirmViewModel.SkipLabel, TransferConfirmViewModel.OverwriteLabel, TransferConfirmViewModel.RenameLabel },
            vm.CollisionChoices);
        Assert.Equal(TransferConfirmViewModel.SkipLabel, vm.SelectedCollision);
        Assert.Equal(TransferCollisionPolicy.Skip, vm.Collision);
    }

    [Fact]
    public void Collision_TranslatesTheChoiceIntoThePolicy()
    {
        var vm = Create(TransferKind.Copy, "/path/to/file.txt");

        vm.SelectedCollision = TransferConfirmViewModel.OverwriteLabel;
        Assert.Equal(TransferCollisionPolicy.Overwrite, vm.Collision);

        vm.SelectedCollision = TransferConfirmViewModel.RenameLabel;
        Assert.Equal(TransferCollisionPolicy.Rename, vm.Collision);

        vm.SelectedCollision = TransferConfirmViewModel.SkipLabel;
        Assert.Equal(TransferCollisionPolicy.Skip, vm.Collision);
    }

    [Fact]
    public void OkCommand_SetsDialogResultAndCloses()
    {
        var vm = Create(TransferKind.Copy, "file.txt");
        var closeCalled = false;
        vm.RequestClose += (_, _) => closeCalled = true;

        vm.OkCommand.Execute().Subscribe();

        Assert.True(vm.DialogResult);
        Assert.True(closeCalled);
    }

    [Fact]
    public void CancelCommand_SetsDialogResultAndCloses()
    {
        var vm = Create(TransferKind.Move, "file.txt");
        var closeCalled = false;
        vm.RequestClose += (_, _) => closeCalled = true;

        vm.CancelCommand.Execute().Subscribe();

        Assert.False(vm.DialogResult);
        Assert.True(closeCalled);
    }

    [Fact]
    public void FollowSymlinks_DefaultsToFalse_AndReflectsOptions()
    {
        var defaultVm = Create(TransferKind.Copy, "file.txt");
        Assert.False(defaultVm.FollowSymlinks);

        var optInVm = new TransferConfirmViewModel(new TransferOptions
        {
            SourcePaths = ["file.txt"],
            DestinationDirectory = "/target",
            Kind = TransferKind.Copy,
            FollowSymlinks = true,
        });
        Assert.True(optInVm.FollowSymlinks);
    }
}
