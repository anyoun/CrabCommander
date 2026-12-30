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
using System.Threading.Tasks;
using CrabCommander.UI.ViewModels;
using Xunit;

namespace CrabCommander.Tests;

public class LoadingDialogViewModelTests
{
    private static LoadingDialogViewModel CreateSample() => new(
        "Connecting to Remote Server",
        "Connecting to prod.example.com...",
        [
            ("ssh", "Connect over SSH", "neo@prod.example.com:22"),
            ("platform", "Detect remote platform", null),
            ("binary", "Prepare server binary", null),
        ]);

    [Fact]
    public void StepTransitions_UpdateStateGlyphDetailAndHeadline()
    {
        using var vm = CreateSample();

        Assert.All(vm.Steps, s =>
        {
            Assert.Equal(LoadingStepState.Pending, s.State);
            Assert.True(s.IsPending);
            Assert.Equal("○", s.StatusGlyph);
        });

        vm.StartStep("ssh", "Handshaking...", "Negotiating SSH keys");
        Assert.Equal("Negotiating SSH keys", vm.Headline);
        Assert.Equal(LoadingStepState.InProgress, vm.Steps[0].State);
        Assert.True(vm.Steps[0].IsInProgress);
        Assert.Equal(string.Empty, vm.Steps[0].StatusGlyph);
        Assert.Equal("Handshaking...", vm.Steps[0].Detail);

        vm.UpdateStepDetail("ssh", "Authenticated as will");
        Assert.Equal("Authenticated as will", vm.Steps[0].Detail);

        vm.CompleteStep("ssh", "Connected in 120ms");
        Assert.True(vm.Steps[0].IsCompleted);
        Assert.Equal("✓", vm.Steps[0].StatusGlyph);
        Assert.Equal("Connected in 120ms", vm.Steps[0].Detail);

        vm.SkipStep("platform", "Auto-detect skipped");
        Assert.True(vm.Steps[1].IsSkipped);
        Assert.Equal("–", vm.Steps[1].StatusGlyph);

        vm.FailStep("binary", "Permission denied");
        Assert.True(vm.Steps[2].IsFailed);
        Assert.Equal("✕", vm.Steps[2].StatusGlyph);
        Assert.Equal("Permission denied", vm.Steps[2].Detail);
    }

    [Fact]
    public void CancelCommand_CancelsTokenAndIsIdempotent()
    {
        using var vm = CreateSample();

        Assert.True(vm.CanCancel);
        Assert.False(vm.IsCancelled);
        Assert.False(vm.CancellationToken.IsCancellationRequested);

        vm.CancelCommand.Execute().Subscribe();

        Assert.True(vm.IsCancelled);
        Assert.False(vm.CanCancel);
        Assert.True(vm.HasStatusNote);
        Assert.Equal("Cancelling...", vm.StatusNote);
        Assert.True(vm.CancellationToken.IsCancellationRequested);

        // Second cancel call does not throw or corrupt state.
        vm.RequestCancel();
        Assert.True(vm.IsCancelled);
    }

    [Fact]
    public void Finish_SetsDialogResultStopsRunningAndRaisesRequestCloseOnce()
    {
        using var vm = CreateSample();
        var closeCount = 0;
        vm.RequestClose += (_, _) => closeCount++;

        vm.Finish(succeeded: true);
        vm.Finish(succeeded: false);

        Assert.Equal(1, closeCount);
        Assert.Equal(true, vm.DialogResult);
        Assert.False(vm.IsRunning);
        Assert.True(vm.IsFinished);
        Assert.False(vm.CanCancel);
    }

    [Fact]
    public async Task BackgroundThreadStepUpdates_ExecuteCleanlyWhenNoUiApplicationRunning()
    {
        using var vm = CreateSample();

        await Task.Run(() =>
        {
            vm.StartStep("ssh");
            vm.CompleteStep("ssh");
            vm.StartStep("platform", "linux-x64");
            vm.CompleteStep("platform");
            vm.Finish(true);
        });

        Assert.True(vm.Steps[0].IsCompleted);
        Assert.True(vm.Steps[1].IsCompleted);
        Assert.Equal("linux-x64", vm.Steps[1].Detail);
        Assert.True(vm.IsFinished);
    }
}
