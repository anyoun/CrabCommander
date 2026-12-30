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
using Avalonia.Controls;
using CrabCommander.Common;
using CrabCommander.Common.Search;
using CrabCommander.DecoderWorker;
using CrabCommander.UI.Preview;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.Tests.Search;

[Collection(HeadlessAvaloniaCollection.Name)]
public sealed class PreviewJumpToLineTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public PreviewJumpToLineTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public void ApplyNavigationTarget_FirstPage_SelectsMatchSubstringAndIncrementsVersion()
    {
        using var vm = new PreviewViewModel(() => { }, () => { }, () => { }, () => { }, () => { });
        var reply = new ReadTextPageReply
        {
            ByteOffset = 0,
            NextOffset = 100,
            HasMore = false,
            IsBinaryFallback = false,
        };
        reply.Lines.Add(new TextLine { Text = "line one" });
        reply.Lines.Add(new TextLine { Text = "line two" });
        reply.Lines.Add(new TextLine { Text = "prefix NEEDLE suffix" });

        vm.SetTextPage(reply, append: false, forceHex: false);
        var beforeVersion = vm.JumpSelectionVersion;

        var jumped = vm.ApplyNavigationTarget(lineNumber: 3, findQuery: "NEEDLE", chunkStartedAtZero: true);
        Assert.True(jumped);
        Assert.Equal(3, vm.HighlightedLineNumber);
        Assert.Equal(beforeVersion + 1, vm.JumpSelectionVersion);
        Assert.Equal("NEEDLE", vm.DisplayText.Substring(vm.SelectionStart, vm.SelectionEnd - vm.SelectionStart));
    }

    [Fact]
    public void ApplyNavigationTarget_DeepOffsetChunk_SelectsFirstMatchingOccurrence()
    {
        using var vm = new PreviewViewModel(() => { }, () => { }, () => { }, () => { }, () => { });
        var reply = new ReadTextPageReply
        {
            ByteOffset = 300_000,
            NextOffset = 300_500,
            HasMore = true,
            IsBinaryFallback = false,
        };
        reply.Lines.Add(new TextLine { Text = "context line before" });
        reply.Lines.Add(new TextLine { Text = "deep ApplyZstd hit here" });

        vm.SetTextPage(reply, append: false, forceHex: false);
        var jumped = vm.ApplyNavigationTarget(lineNumber: 5400, findQuery: "ApplyZstd", chunkStartedAtZero: false);
        Assert.True(jumped);
        Assert.Equal(5400, vm.HighlightedLineNumber);
        Assert.Equal("ApplyZstd", vm.DisplayText.Substring(vm.SelectionStart, vm.SelectionEnd - vm.SelectionStart));
    }

    [Fact]
    public void BuildNavigationTarget_ExtractsOffsetAndLineFromSearchMatchRow()
    {
        var file = new FileOrDirectory { Name = "Server.cs", FullPath = "/repo/Server.cs", File = new PlainFile { SizeBytes = 500_000 } };
        var sr = new SearchResultFileViewModel(file, "repo/", hitCount: 1, isGroupedContentRow: true, isExpanded: true);
        var match = new SearchMatchLineFileViewModel(sr, lineNumber: 118, absoluteByteOffset: 4200, lineText: "ApplyZstd();", lineTruncated: false, isContext: false);

        var target = PreviewController.BuildNavigationTarget(match, pane: null);
        Assert.NotNull(target);
        Assert.Equal(4200L, target!.InitialByteOffset);
        Assert.Equal(118, target.HighlightLine);

        Assert.Null(PreviewController.BuildNavigationTarget(sr, pane: null));
        Assert.Equal("ApplyZstd();", target.MatchLineText);
    }

    [Fact]
    public void ApplyNavigationTarget_DeepOffsetRegexAndLookbackCollision_SelectsClosestLineText()
    {
        using var vm = new PreviewViewModel(() => { }, () => { }, () => { }, () => { }, () => { });
        var line0Text = "NEEDLE earlier inside lookback";
        var line1Text = "padding line one two three";
        var line2Text = "NEEDLE exact target match";
        var expectedLine2Start = line0Text.Length + Environment.NewLine.Length + line1Text.Length + Environment.NewLine.Length;
        var reply = new ReadTextPageReply
        {
            ByteOffset = 292_000,
            NextOffset = 293_000,
            HasMore = true,
            IsBinaryFallback = false,
        };
        reply.Lines.Add(new TextLine { Text = line0Text });
        reply.Lines.Add(new TextLine { Text = line1Text });
        reply.Lines.Add(new TextLine { Text = line2Text });

        vm.SetTextPage(reply, append: false, forceHex: false);

        // Deep regex match (findQuery == null) located via MatchLineText.
        var regexJumped = vm.ApplyNavigationTarget(
            lineNumber: 9000,
            findQuery: null,
            chunkStartedAtZero: false,
            matchLineText: line2Text,
            approxTargetByteOffsetInChunk: expectedLine2Start);
        Assert.True(regexJumped);
        Assert.Equal(line2Text, vm.DisplayText.Substring(vm.SelectionStart, vm.SelectionEnd - vm.SelectionStart));

        // Duplicate literal token disambiguated by approxTargetByteOffsetInChunk (skips lookback hit).
        var dupJumped = vm.ApplyNavigationTarget(
            lineNumber: 9000,
            findQuery: "NEEDLE",
            chunkStartedAtZero: false,
            matchLineText: null,
            approxTargetByteOffsetInChunk: expectedLine2Start);
        Assert.True(dupJumped);
        Assert.Equal(expectedLine2Start, vm.SelectionStart);
    }

    [Fact]
    public void PreviewContentControl_InstantiatesWithTunnelKeyHandlerAndTextBox()
    {
        var ok = _avalonia.OnUiThread(() =>
        {
            using var vm = new PreviewViewModel(() => { }, () => { }, () => { }, () => { }, () => { });
            var ctrl = new UI.Views.PreviewContentControl { DataContext = vm, IsQuickView = true };
            try
            {
                return ctrl.FindControl<Avalonia.Controls.TextBox>("PreviewTextBox") is not null;
            }
            finally
            {
                ctrl.DataContext = null;
            }
        });
        Assert.True(ok);
    }

    [Fact]
    public void ComputeInitialTextPageWindow_SmallFileWithOver2000ShortLines_LoadsPastLine2000AndHighlightsTarget()
    {
        // ~5.2 KiB file with 2,600 short lines; deepOffset < 8 KiB yields startOffset == 0.
        var target = new PreviewNavigationTarget(HighlightLine: 2500, InitialFindQuery: "TARGET_2500", InitialByteOffset: 5000);
        var (startOffset, maxLines) = PreviewController.ComputeInitialTextPageWindow(target);
        Assert.Equal(0L, startOffset);
        Assert.Equal(2700, maxLines);

        // Even higher line numbers clamp maxLines to 4000.
        var highTarget = new PreviewNavigationTarget(HighlightLine: 5000, InitialFindQuery: "DEEP", InitialByteOffset: 6000);
        Assert.Equal((0L, 4000), PreviewController.ComputeInitialTextPageWindow(highTarget));

        using var vm = new PreviewViewModel(() => { }, () => { }, () => { }, () => { }, () => { });
        var reply = new ReadTextPageReply { ByteOffset = 0, NextOffset = 5200, HasMore = false, IsBinaryFallback = false };
        for (var i = 1; i <= maxLines && i <= 2600; i++)
        {
            reply.Lines.Add(new TextLine { Text = i == 2500 ? "TARGET_2500" : "x" });
        }

        vm.SetTextPage(reply, append: false, forceHex: false);
        var jumped = vm.ApplyNavigationTarget(2500, "TARGET_2500", chunkStartedAtZero: startOffset == 0);
        Assert.True(jumped);
        Assert.Equal(2500, vm.HighlightedLineNumber);
        Assert.Equal("TARGET_2500", vm.DisplayText.Substring(vm.SelectionStart, vm.SelectionEnd - vm.SelectionStart));

        // ClearModes resets HighlightedLineNumber so subsequent modes/files do not retain stale line highlights.
        vm.ShowFallback("file.txt", "/repo/file.txt", "Fallback", "No preview available.");
        Assert.Null(vm.HighlightedLineNumber);
    }
}
