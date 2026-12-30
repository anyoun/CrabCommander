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
using CrabCommander.Common;
using Google.Protobuf;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// The extension -> category rules, including the two sides of "will double-clicking this launch
/// something": the executable bit on Linux/macOS, the extension on Windows.
/// </summary>
public class FileTyperTests
{
    private static FileOrDirectory Dir(string name) => new()
    {
        Name = name,
        FullPath = "/tmp/" + name,
        Directory = new CrabCommander.Directory(),
    };

    private static FileOrDirectory File(string name, bool executable = false) => new()
    {
        Name = name,
        FullPath = "/tmp/" + name,
        File = new PlainFile { SizeBytes = 10, IsExecutable = executable },
    };

    [Fact]
    public void ADirectoryIsADirectory() =>
        Assert.Equal(FileTypeCategory.Directory, FileTyper.GetCategory(Dir("src")));

    [Theory]
    [InlineData("photo.PNG", FileTypeCategory.Image)]
    [InlineData("clip.mp4", FileTypeCategory.Video)]
    [InlineData("song.FLAC", FileTypeCategory.Audio)]
    [InlineData("report.pdf", FileTypeCategory.Document)]
    [InlineData("notes.md", FileTypeCategory.Document)]
    [InlineData("budget.xlsx", FileTypeCategory.Spreadsheet)]
    [InlineData("budget.csv", FileTypeCategory.Spreadsheet)]
    [InlineData("deck.pptx", FileTypeCategory.Presentation)]
    [InlineData("backup.tar.gz", FileTypeCategory.Archive)]
    [InlineData("archive.7z", FileTypeCategory.Archive)]
    [InlineData("Program.cs", FileTypeCategory.Code)]
    [InlineData("script.PY", FileTypeCategory.Code)]
    [InlineData("query.sql", FileTypeCategory.Code)]
    public void TheExtensionDecidesTheCategory(string name, FileTypeCategory expected) =>
        Assert.Equal(expected, FileTyper.GetCategory(File(name)));

    [Theory]
    [InlineData("README")]
    [InlineData("notes.zzz")]
    [InlineData(".gitignore")]
    public void UnknownOrMissingExtensionsAreGenericFiles(string name) =>
        Assert.Equal(FileTypeCategory.GenericFile, FileTyper.GetCategory(File(name)));

    [Fact]
    public void TheExecutableBitMakesAFileExecutableOnUnix()
    {
        // The tests run on Linux and macOS as well as Windows; on a platform without the bit the
        // extension rule replaces it, so this asserts the bit rule only where it applies.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(FileTypeCategory.Executable, FileTyper.GetCategory(File("build", executable: true)));
        Assert.Equal(FileTypeCategory.Executable, FileTyper.GetCategory(File("run.sh", executable: true)));
    }

    [Fact]
    public void AFileWithoutTheExecutableBitIsNotExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // No bit on this platform means no launch: a .sh that was not chmod +x is not one.
        Assert.Equal(FileTypeCategory.Code, FileTyper.GetCategory(File("build.sh")));
        Assert.Equal(FileTypeCategory.GenericFile, FileTyper.GetCategory(File("build")));
    }

    [Fact]
    public void ALibraryIsNeverLaunchedEvenWhenItHasTheExecutableBit()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // A +x .so is still a shared library: the library rule is decided before the bit.
        Assert.Equal(FileTypeCategory.Library, FileTyper.GetCategory(File("libfoo.so", executable: true)));
        Assert.Equal(FileTypeCategory.Library, FileTyper.GetCategory(File("libfoo.so")));
        Assert.Equal(FileTypeCategory.Library, FileTyper.GetCategory(File("CrabCommander.dll")));
    }

    [Theory]
    [InlineData(".exe", true)]
    [InlineData(".EXE", true)]
    [InlineData(".bat", true)]
    [InlineData(".cmd", true)]
    [InlineData(".msi", true)]
    [InlineData(".ps1", true)]
    [InlineData(".dll", false)]
    [InlineData(".lib", false)]
    [InlineData(".txt", false)]
    [InlineData(".sh", false)]
    public void TheWindowsRuleIsAnExtensionTable(string extension, bool launches) =>
        Assert.Equal(launches, FileTypes.IsWindowsExecutableExtension(extension));

    [Theory]
    [InlineData(".exe", false)]
    public void LegacyAbsentExecutableFlag_StillChecksExtensionOnlyOnWindows(string extension, bool _unused)
    {
        _ = _unused;
        var file = new FileOrDirectory
        {
            Name = "app" + extension,
            FullPath = "/tmp/app" + extension,
            File = new PlainFile { SizeBytes = 10 },
        };

        var expected = OperatingSystem.IsWindows() ? FileTypeCategory.Executable : FileTypeCategory.GenericFile;
        Assert.Equal(expected, FileTyper.GetCategory(file));
    }

    [Fact]
    public void ServerReportedExecutableFlagOverridesClientOs()
    {
        // Linux remote server reporting +x on an extensionless binary (even when client is Windows)
        Assert.Equal(FileTypeCategory.Executable, FileTyper.GetCategory(File("build", executable: true)));

        // Linux remote server explicitly reporting IsExecutable = false on a .exe file
        Assert.Equal(FileTypeCategory.GenericFile, FileTyper.GetCategory(File("app.exe", executable: false)));
    }

    [Fact]
    public void ExtensionComesFromFileNameWhenFullPathHasOtherOsSeparators()
    {
        var file = new FileOrDirectory
        {
            Name = "README",
            FullPath = @"C:\dir.d\README",
            File = new PlainFile { SizeBytes = 10, IsExecutable = false },
        };

        Assert.Equal(FileTypeCategory.GenericFile, FileTyper.GetCategory(file));

        var codeFile = new FileOrDirectory
        {
            Name = "Program.cs",
            FullPath = @"C:\dir.zip\Program.cs",
            File = new PlainFile { SizeBytes = 10, IsExecutable = false },
        };

        Assert.Equal(FileTypeCategory.Code, FileTyper.GetCategory(codeFile));
    }

    [Theory]
    [InlineData(".so", true)]
    [InlineData(".SO", true)]
    [InlineData(".dylib", true)]
    [InlineData(".a", true)]
    [InlineData(".lib", true)]
    [InlineData(".dll", true)]
    [InlineData(".o", true)]
    [InlineData(".exe", false)]
    [InlineData(".txt", false)]
    public void TheLibraryRuleIsAnExtensionTable(string extension, bool isLibrary) =>
        Assert.Equal(isLibrary, FileTypes.IsLibraryExtension(extension));

    [Theory]
    [InlineData("photo.png", FileTypeCategory.Image)]
    [InlineData("report.pdf", FileTypeCategory.Document)]
    [InlineData("notes.txt", FileTypeCategory.Document)]
    [InlineData("clip.mp4", FileTypeCategory.Video)]
    [InlineData("song.mp3", FileTypeCategory.Audio)]
    [InlineData("budget.xlsx", FileTypeCategory.Spreadsheet)]
    [InlineData("deck.pptx", FileTypeCategory.Presentation)]
    [InlineData("release.tar.gz", FileTypeCategory.Archive)]
    [InlineData("Program.cs", FileTypeCategory.Code)]
    [InlineData("config.yaml", FileTypeCategory.Code)]
    [InlineData("index.html", FileTypeCategory.Code)]
    [InlineData("data.json", FileTypeCategory.Code)]
    public void NonRunnableExtensionsIgnoreExecutableFlag(string name, FileTypeCategory expected) =>
        Assert.Equal(expected, FileTyper.GetCategory(File(name, executable: true)));

    [Theory]
    [InlineData("deploy.sh")]
    [InlineData("tool.py")]
    [InlineData("run.bash")]
    [InlineData("script.rb")]
    [InlineData("cli.js")]
    public void RunnableScriptsAreExecutableWhenMarkedAndCodeOtherwise(string name)
    {
        Assert.Equal(FileTypeCategory.Executable, FileTyper.GetCategory(File(name, executable: true)));
        Assert.Equal(FileTypeCategory.Code, FileTyper.GetCategory(File(name, executable: false)));
    }

    [Theory]
    [InlineData("CrabCommander")]
    [InlineData("build")]
    [InlineData("tool.AppImage")]
    [InlineData("firmware.bin")]
    public void ExtensionlessAndUnknownFilesFollowExecutableFlag(string name)
    {
        Assert.Equal(FileTypeCategory.Executable, FileTyper.GetCategory(File(name, executable: true)));
        Assert.Equal(FileTypeCategory.GenericFile, FileTyper.GetCategory(File(name, executable: false)));
    }

    [Theory]
    [InlineData(".sh", true)]
    [InlineData(".SH", true)]
    [InlineData(".bash", true)]
    [InlineData(".zsh", true)]
    [InlineData(".py", true)]
    [InlineData(".rb", true)]
    [InlineData(".js", true)]
    [InlineData(".ps1", true)]
    [InlineData(".cs", false)]
    [InlineData(".yaml", false)]
    [InlineData(".png", false)]
    [InlineData(".pdf", false)]
    [InlineData(".txt", false)]
    public void TheScriptRuleIdentifiesRunnableScripts(string extension, bool isScript) =>
        Assert.Equal(isScript, FileTypes.IsScriptExtension(extension));
}

/// <summary>
/// <c>is_executable</c> is the newest field on PlainFile: an old peer that does not know it must
/// keep working, and a provider that sets it must not lose it on the way to the client.
/// </summary>
public class PlainFileWireTests
{
    [Fact]
    public void TheExecutableFlagSurvivesTheWire()
    {
        var original = new FileOrDirectory
        {
            Name = "run",
            FullPath = "/tmp/run",
            File = new PlainFile { SizeBytes = 10, IsExecutable = true },
        };

        var parsed = FileOrDirectory.Parser.ParseFrom(original.ToByteArray());

        Assert.True(parsed.File.HasIsExecutable);
        Assert.True(parsed.File.IsExecutable);
    }

    [Fact]
    public void AnAbsentExecutableFlagReadsAsFalse()
    {
        var original = new FileOrDirectory
        {
            Name = "notes.txt",
            FullPath = "/tmp/notes.txt",
            File = new PlainFile { SizeBytes = 10 },
        };

        var parsed = FileOrDirectory.Parser.ParseFrom(original.ToByteArray());

        Assert.False(parsed.File.HasIsExecutable);
        Assert.False(parsed.File.IsExecutable);
    }
}
