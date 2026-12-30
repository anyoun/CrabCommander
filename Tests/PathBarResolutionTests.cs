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

using CrabCommander.Common;
using Xunit;

namespace CrabCommander.Tests;

public class PathBarResolutionTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("  /etc/nginx  ", "/etc/nginx")]
    [InlineData("\"/etc/nginx\"", "/etc/nginx")]
    [InlineData("  '/tmp/my folder'  ", "/tmp/my folder")]
    [InlineData("\"C:\\Users\\neo\\Desktop\"", "C:\\Users\\neo\\Desktop")]
    [InlineData("\"/unmatched", "\"/unmatched")]
    public void StripSurroundingQuotes_NormalizesWhitespaceAndMatchingOuterQuotes(string? input, string expected)
    {
        Assert.Equal(expected, FileSystemPath.StripSurroundingQuotes(input));
    }

    [Theory]
    [InlineData(null, "/home/neo", "/home/neo", null)]
    [InlineData("   ", "/home/neo", "/home/neo", null)]
    [InlineData("/var/log/", "/home/neo", "/home/neo", "/var/log")]
    [InlineData("///var//log///", "/home/neo", "/home/neo", "/var/log")]
    [InlineData("/", "/home/neo", "/home/neo", "/")]
    [InlineData("///", "/home/neo", "/home/neo", "/")]
    [InlineData("\"  /etc/hosts  \"", "/home/neo", "/home/neo", "/etc/hosts")]
    [InlineData("~", "/etc", "/home/neo", "/home/neo")]
    [InlineData("~/projects/crab/", "/etc", "/home/neo", "/home/neo/projects/crab")]
    [InlineData("~/../other", "/etc", "/home/neo", "/home/other")]
    [InlineData("~\\docs", "/etc", "C:\\Users\\neo", "C:\\Users\\neo\\docs")]
    [InlineData("~", "/etc", "C:\\Users\\neo", "C:\\Users\\neo")]
    [InlineData("sub/dir", "/home/neo", "/home/neo", "/home/neo/sub/dir")]
    [InlineData("./sub/./dir/", "/home/neo/", "/home/neo", "/home/neo/sub/dir")]
    [InlineData("..", "/home/neo/work", "/home/neo", "/home/neo")]
    [InlineData("../sibling", "/home/neo/work", "/home/neo", "/home/neo/sibling")]
    [InlineData("../../../../etc", "/home/neo", "/home/neo", "/etc")]
    [InlineData("C:", "C:\\Users\\neo", "C:\\Users\\neo", "C:\\")]
    [InlineData("C:/Users/neo/", "C:\\", "C:\\Users\\neo", "C:\\Users\\neo")]
    [InlineData("Downloads\\2026", "C:\\Users\\neo", "C:\\Users\\neo", "C:\\Users\\neo\\Downloads\\2026")]
    [InlineData("..\\..\\Windows", "C:\\Users\\neo", "C:\\Users\\neo", "C:\\Windows")]
    [InlineData("..\\..\\..", "C:\\Users", "C:\\Users\\neo", "C:\\")]
    [InlineData(@"\\server\share\dir\", @"C:\", @"C:\Users\neo", @"\\server\share\dir")]
    [InlineData(@"\\server\share\..\..\other", @"C:\", @"C:\Users\neo", @"\\server\share\other")]
    [InlineData(@"sub\item", @"\\server\share\dir", @"C:\Users\neo", @"\\server\share\dir\sub\item")]
    [InlineData("//server/share/dir/", @"C:\", @"C:\Users\neo", @"\\server\share\dir")]
    [InlineData("//var/log", "/home/neo", "/home/neo", "/var/log")]
    [InlineData(@"\Windows", @"C:\Users\neo", @"C:\Users\neo", @"C:\Windows")]
    [InlineData(@"\other", @"\\server\share\dir", @"C:\Users\neo", @"\\server\share\other")]
    [InlineData(@"~/a\b", "/etc", "/home/neo", @"/home/neo/a\b")]
    public void ResolveUserInputPath_HandlesPosixWindowsRelativeHomeAndQuotes(
        string? rawInput,
        string? currentDirectory,
        string? homeDirectory,
        string? expected)
    {
        Assert.Equal(expected, FileSystemPath.ResolveUserInputPath(rawInput, currentDirectory, homeDirectory));
    }

    [Fact]
    public void TrySplitForCompletion_HandlesAbsoluteRelativeHomeAndWindowsPaths()
    {
        Assert.True(FileSystemPath.TrySplitForCompletion(
            "/home/ne",
            "/tmp",
            "/home/neo",
            out var parent1,
            out var prefix1,
            out var base1,
            out var sep1,
            out var win1));
        Assert.Equal("/home", parent1);
        Assert.Equal("ne", prefix1);
        Assert.Equal("/home/", base1);
        Assert.Equal('/', sep1);
        Assert.False(win1);

        Assert.True(FileSystemPath.TrySplitForCompletion(
            "Doc",
            "/home/neo",
            "/home/neo",
            out var parent2,
            out var prefix2,
            out var base2,
            out var sep2,
            out var win2));
        Assert.Equal("/home/neo", parent2);
        Assert.Equal("Doc", prefix2);
        Assert.Equal("", base2);
        Assert.Equal('/', sep2);
        Assert.False(win2);

        Assert.True(FileSystemPath.TrySplitForCompletion(
            "~/Do",
            "/tmp",
            "/home/neo",
            out var parent3,
            out var prefix3,
            out var base3,
            out var sep3,
            out var win3));
        Assert.Equal("/home/neo", parent3);
        Assert.Equal("Do", prefix3);
        Assert.Equal("~/", base3);
        Assert.Equal('/', sep3);
        Assert.False(win3);

        Assert.True(FileSystemPath.TrySplitForCompletion(
            "~",
            "/tmp",
            "/home/neo",
            out var parent4,
            out var prefix4,
            out var base4,
            out var sep4,
            out var win4));
        Assert.Equal("/home/neo", parent4);
        Assert.Equal("", prefix4);
        Assert.Equal("~/", base4);
        Assert.Equal('/', sep4);
        Assert.False(win4);

        Assert.True(FileSystemPath.TrySplitForCompletion(
            @"C:\Use",
            @"C:\",
            @"C:\Users\neo",
            out var parent5,
            out var prefix5,
            out var base5,
            out var sep5,
            out var win5));
        Assert.Equal(@"C:\", parent5);
        Assert.Equal("Use", prefix5);
        Assert.Equal(@"C:\", base5);
        Assert.Equal('\\', sep5);
        Assert.True(win5);

        Assert.False(FileSystemPath.TrySplitForCompletion(
            "   ",
            "/home/neo",
            "/home/neo",
            out _,
            out _,
            out _,
            out _,
            out _));
    }

    [Theory]
    [InlineData("sub/..", "/home/neo", "/home/neo", "/home/neo", "", "sub/../", '/', false)]
    [InlineData("sub/.", "/home/neo", "/home/neo", "/home/neo/sub", "", "sub/./", '/', false)]
    [InlineData("/var/log/..", "/home/neo", "/home/neo", "/var", "", "/var/log/../", '/', false)]
    [InlineData(@"C:\Users\alice\..", @"C:\", @"C:\Users\alice", @"C:\Users", "", @"C:\Users\alice\..\", '\\', true)]
    public void TrySplitForCompletion_AdvancesPastTrailingDotAndDotDotSegments(
        string rawInput,
        string currentDirectory,
        string homeDirectory,
        string expectedParent,
        string expectedPrefix,
        string expectedBase,
        char expectedSep,
        bool expectedWindows)
    {
        Assert.True(FileSystemPath.TrySplitForCompletion(
            rawInput,
            currentDirectory,
            homeDirectory,
            out var parent,
            out var prefix,
            out var displayBase,
            out var sep,
            out var isWindows));
        Assert.Equal(expectedParent, parent);
        Assert.Equal(expectedPrefix, prefix);
        Assert.Equal(expectedBase, displayBase);
        Assert.Equal(expectedSep, sep);
        Assert.Equal(expectedWindows, isWindows);
    }
}
