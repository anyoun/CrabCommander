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
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using CrabCommander.Common;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Services;

public sealed class PlatformIntegrationService : IPlatformIntegrationService
{
    private static readonly string[] WindowsTerminalCandidates =
    [
        "wt.exe",
        "pwsh.exe",
        "powershell.exe",
        "cmd.exe",
    ];

    private readonly IProcessRunner _processRunner;
    private readonly Func<OSPlatform> _getOsPlatform;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _directoryExists;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string, bool> _showWindowsProperties;
    private readonly IReadOnlyList<string>? _macAppDirectories;

    public PlatformIntegrationService(
        IProcessRunner? processRunner = null,
        Func<OSPlatform>? getOsPlatform = null,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? directoryExists = null,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<string, bool>? showWindowsProperties = null,
        IReadOnlyList<string>? macAppDirectories = null)
    {
        _processRunner = processRunner ?? new ProcessRunner();
        _getOsPlatform = getOsPlatform ?? GetCurrentOsPlatform;
        _fileExists = fileExists ?? File.Exists;
        _directoryExists = directoryExists ?? System.IO.Directory.Exists;
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _showWindowsProperties = showWindowsProperties ?? TryShowWindowsNativeProperties;
        _macAppDirectories = macAppDirectories;
    }

    public bool IsLocalPathSupported(IFileProvider? provider) => provider is LocalFileProvider;

    public async Task<PlatformActionResult> OpenWithAsync(
        string path,
        bool isLocal,
        Func<IReadOnlyList<AppLauncherOption>, Task<AppLauncherOption?>> fallbackPicker)
    {
        ArgumentNullException.ThrowIfNull(fallbackPicker);

        if (string.IsNullOrWhiteSpace(path))
        {
            return new PlatformActionResult(PlatformActionOutcome.Failed, "No file path was provided.");
        }

        if (!isLocal)
        {
            return new PlatformActionResult(
                PlatformActionOutcome.Failed,
                "Open With is only available for local files.");
        }

        var os = _getOsPlatform();
        if (os == OSPlatform.Windows)
        {
            // Invoke Windows' native "Open with" dialog directly instead of Explorer shell extensions.
            var psi = new ProcessStartInfo("rundll32.exe")
            {
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("shell32.dll,OpenAs_RunDLL");
            psi.ArgumentList.Add(path);
            if (_processRunner.Start(psi))
            {
                return new PlatformActionResult(PlatformActionOutcome.NativeSucceeded);
            }
        }

        var discovered = DiscoverInstalledApplications(os);
        var chosen = await fallbackPicker(discovered);
        if (chosen is null || string.IsNullOrWhiteSpace(chosen.ExecutableOrCommand))
        {
            return new PlatformActionResult(PlatformActionOutcome.Cancelled);
        }

        var launchPsi = BuildCustomOpenStartInfo(chosen, path, os);
        if (launchPsi is not null && _processRunner.Start(launchPsi))
        {
            return new PlatformActionResult(PlatformActionOutcome.FallbackUsed);
        }

        return new PlatformActionResult(
            PlatformActionOutcome.Failed,
            $"Could not launch \"{chosen.DisplayName}\" for \"{path}\".");
    }

    public async Task<PlatformActionResult> ShowPropertiesAsync(
        IReadOnlyList<FileViewModel> items,
        bool isLocal,
        Func<Task> fallbackProperties)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(fallbackProperties);

        if (items.Count == 0)
        {
            return new PlatformActionResult(PlatformActionOutcome.Failed, "No items were selected.");
        }

        if (isLocal && items.Count == 1)
        {
            var path = items[0].FullPath;
            var os = _getOsPlatform();

            if (os == OSPlatform.Windows)
            {
                if (_showWindowsProperties(path))
                {
                    return new PlatformActionResult(PlatformActionOutcome.NativeSucceeded);
                }
            }
            else if (os == OSPlatform.OSX)
            {
                var osascript = _processRunner.FindExecutableInPath("osascript") ?? "/usr/bin/osascript";
                if (_fileExists(osascript))
                {
                    var psi = new ProcessStartInfo(osascript) { UseShellExecute = false };
                    psi.ArgumentList.Add("-e");
                    psi.ArgumentList.Add("on run argv\nset targetPath to POSIX file (item 1 of argv)\ntell application \"Finder\"\nactivate\nopen information window of targetPath\nend tell\nend run");
                    psi.ArgumentList.Add(path);
                    var run = await _processRunner.RunAsync(psi, TimeSpan.FromSeconds(3));
                    if (run.Succeeded)
                    {
                        return new PlatformActionResult(PlatformActionOutcome.NativeSucceeded);
                    }
                }
            }
            else if (os == OSPlatform.Linux &&
                     TryBuildFileUri(path, out var uri))
            {
                var gdbus = _processRunner.FindExecutableInPath("gdbus");
                if (!string.IsNullOrEmpty(gdbus))
                {
                    var escapedUri = uri
                        .Replace("\\", "\\\\", StringComparison.Ordinal)
                        .Replace("'", "\\'", StringComparison.Ordinal);
                    var psi = new ProcessStartInfo(gdbus) { UseShellExecute = false };
                    psi.ArgumentList.Add("call");
                    psi.ArgumentList.Add("--session");
                    psi.ArgumentList.Add("--dest");
                    psi.ArgumentList.Add("org.freedesktop.FileManager1");
                    psi.ArgumentList.Add("--object-path");
                    psi.ArgumentList.Add("/org/freedesktop/FileManager1");
                    psi.ArgumentList.Add("--method");
                    psi.ArgumentList.Add("org.freedesktop.FileManager1.ShowItemProperties");
                    psi.ArgumentList.Add($"['{escapedUri}']");
                    psi.ArgumentList.Add(string.Empty);
                    var run = await _processRunner.RunAsync(psi, TimeSpan.FromSeconds(2));
                    if (run.Succeeded)
                    {
                        return new PlatformActionResult(PlatformActionOutcome.NativeSucceeded);
                    }
                }

                // dbus-send array:string: splits on commas, so skip paths whose URI contains ','.
                if (!uri.Contains(',', StringComparison.Ordinal))
                {
                    var dbusSend = _processRunner.FindExecutableInPath("dbus-send");
                    if (!string.IsNullOrEmpty(dbusSend))
                    {
                        var psi = new ProcessStartInfo(dbusSend) { UseShellExecute = false };
                        psi.ArgumentList.Add("--session");
                        psi.ArgumentList.Add("--type=method_call");
                        psi.ArgumentList.Add("--dest=org.freedesktop.FileManager1");
                        psi.ArgumentList.Add("/org/freedesktop/FileManager1");
                        psi.ArgumentList.Add("org.freedesktop.FileManager1.ShowItemProperties");
                        psi.ArgumentList.Add($"array:string:{uri}");
                        psi.ArgumentList.Add("string:");
                        var run = await _processRunner.RunAsync(psi, TimeSpan.FromSeconds(2));
                        if (run.Succeeded)
                        {
                            return new PlatformActionResult(PlatformActionOutcome.NativeSucceeded);
                        }
                    }
                }
            }
        }

        await fallbackProperties();
        return new PlatformActionResult(PlatformActionOutcome.FallbackUsed);
    }

    public Task<PlatformActionResult> OpenTerminalHereAsync(string directoryPath, bool isLocal)
    {
        if (!isLocal)
        {
            return Task.FromResult(new PlatformActionResult(
                PlatformActionOutcome.Failed,
                "Open Terminal Here is only available for local folders."));
        }

        if (string.IsNullOrWhiteSpace(directoryPath) || !_directoryExists(directoryPath))
        {
            return Task.FromResult(new PlatformActionResult(
                PlatformActionOutcome.Failed,
                $"Directory \"{directoryPath}\" does not exist."));
        }

        var os = _getOsPlatform();
        if (os == OSPlatform.OSX)
        {
            var openPath = _processRunner.FindExecutableInPath("open") ?? "/usr/bin/open";
            if (_fileExists(openPath))
            {
                var psi = new ProcessStartInfo(openPath) { UseShellExecute = false };
                psi.ArgumentList.Add("-a");
                psi.ArgumentList.Add("Terminal");
                psi.ArgumentList.Add("--");
                psi.ArgumentList.Add(directoryPath);
                if (_processRunner.Start(psi))
                {
                    return Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));
                }
            }
        }
        else if (os == OSPlatform.Windows)
        {
            foreach (var candidate in WindowsTerminalCandidates)
            {
                var exe = _processRunner.FindExecutableInPath(candidate);
                if (string.IsNullOrEmpty(exe))
                {
                    continue;
                }

                var psi = new ProcessStartInfo(exe)
                {
                    WorkingDirectory = directoryPath,
                    UseShellExecute = true,
                };
                if (string.Equals(candidate, "wt.exe", StringComparison.OrdinalIgnoreCase))
                {
                    psi.ArgumentList.Add("-d");
                    psi.ArgumentList.Add(directoryPath);
                }

                if (_processRunner.Start(psi))
                {
                    return Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));
                }
            }
        }
        else
        {
            var customTerminal = _getEnvironmentVariable("TERMINAL");
            if (!string.IsNullOrWhiteSpace(customTerminal))
            {
                var envTokens = ExternalEditorLauncher.ParseCommandLine(customTerminal);
                if (envTokens.Count > 0 && !string.IsNullOrWhiteSpace(envTokens[0]))
                {
                    var envExe = _processRunner.FindExecutableInPath(envTokens[0]);
                    if (!string.IsNullOrEmpty(envExe))
                    {
                        var envPsi = new ProcessStartInfo(envExe)
                        {
                            WorkingDirectory = directoryPath,
                            UseShellExecute = false,
                        };
                        for (var i = 1; i < envTokens.Count; i++)
                        {
                            envPsi.ArgumentList.Add(envTokens[i]);
                        }

                        if (_processRunner.Start(envPsi))
                        {
                            return Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));
                        }
                    }
                }
            }

            foreach (var candidate in ExternalEditorLauncher.UnixTerminalCandidates)
            {
                var exe = _processRunner.FindExecutableInPath(candidate);
                if (string.IsNullOrEmpty(exe))
                {
                    continue;
                }

                var psi = new ProcessStartInfo(exe)
                {
                    WorkingDirectory = directoryPath,
                    UseShellExecute = false,
                };
                if (_processRunner.Start(psi))
                {
                    return Task.FromResult(new PlatformActionResult(PlatformActionOutcome.NativeSucceeded));
                }
            }
        }

        return Task.FromResult(new PlatformActionResult(
            PlatformActionOutcome.Failed,
            "No supported terminal emulator was found."));
    }

    internal IReadOnlyList<AppLauncherOption> DiscoverInstalledApplications(OSPlatform os)
    {
        var results = new List<AppLauncherOption>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (os == OSPlatform.OSX)
        {
            IReadOnlyList<string> appDirs = _macAppDirectories ??
            [
                "/Applications",
                "/System/Applications",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications"),
            ];

            foreach (var dir in appDirs)
            {
                if (!_directoryExists(dir))
                {
                    continue;
                }

                try
                {
                    foreach (var bundle in System.IO.Directory.EnumerateDirectories(dir, "*.app"))
                    {
                        var name = Path.GetFileNameWithoutExtension(bundle);
                        if (!string.IsNullOrWhiteSpace(name) && seenNames.Add(name))
                        {
                            results.Add(new AppLauncherOption(name, bundle, IsMacAppBundle: true));
                        }
                    }
                }
                catch
                {
                }
            }
        }
        else if (os == OSPlatform.Linux)
        {
            foreach (var dir in GetLinuxApplicationDirectories())
            {
                if (!_directoryExists(dir))
                {
                    continue;
                }

                try
                {
                    foreach (var file in System.IO.Directory.EnumerateFiles(dir, "*.desktop"))
                    {
                        if (TryParseDesktopEntry(file, out var option, _processRunner.FindExecutableInPath) &&
                            seenNames.Add(option.DisplayName))
                        {
                            results.Add(option);
                        }
                    }
                }
                catch
                {
                }
            }
        }

        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return results;
    }

    internal IReadOnlyList<string> GetLinuxApplicationDirectories()
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        static string CombinePosix(string baseDir, string suffix) =>
            $"{baseDir.TrimEnd('/', '\\')}/{suffix.TrimStart('/')}";

        void AddAppDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var trimmed = path.Trim();
            var normalized = trimmed == "/" ? "/" : trimmed.TrimEnd('/');
            if (normalized.Length > 0 && seen.Add(normalized))
            {
                dirs.Add(normalized);
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var xdgDataHome = _getEnvironmentVariable("XDG_DATA_HOME");
        var dataHome = !string.IsNullOrWhiteSpace(xdgDataHome)
            ? xdgDataHome.Trim()
            : (string.IsNullOrWhiteSpace(home) ? null : CombinePosix(home.Replace('\\', '/'), ".local/share"));
        if (!string.IsNullOrWhiteSpace(dataHome))
        {
            AddAppDir(CombinePosix(dataHome, "applications"));
        }

        var xdgDataDirs = _getEnvironmentVariable("XDG_DATA_DIRS");
        if (!string.IsNullOrWhiteSpace(xdgDataDirs))
        {
            foreach (var entry in xdgDataDirs.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                AddAppDir(CombinePosix(entry, "applications"));
            }
        }

        if (!string.IsNullOrWhiteSpace(home))
        {
            AddAppDir(CombinePosix(home.Replace('\\', '/'), ".local/share/flatpak/exports/share/applications"));
        }

        AddAppDir("/var/lib/flatpak/exports/share/applications");
        AddAppDir("/var/lib/snapd/desktop/applications");
        AddAppDir("/usr/local/share/applications");
        AddAppDir("/usr/share/applications");

        return dirs;
    }

    internal static bool TryParseDesktopEntry(
        string desktopFilePath,
        out AppLauncherOption option,
        Func<string, string?>? findExecutable = null)
    {
        option = null!;
        string? name = null;
        string? exec = null;
        string? tryExec = null;
        string? entryType = null;
        var inDesktopEntry = false;
        var hidden = false;
        var runInTerminal = false;

        foreach (var rawLine in File.ReadLines(desktopFilePath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inDesktopEntry = string.Equals(line, "[Desktop Entry]", StringComparison.Ordinal);
                continue;
            }

            if (!inDesktopEntry)
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            if (key is "NoDisplay" or "Hidden")
            {
                if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
                {
                    hidden = true;
                }
            }
            else if (key == "Type" && entryType is null)
            {
                entryType = value;
            }
            else if (key == "Terminal")
            {
                runInTerminal = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }
            else if (key == "Name" && name is null)
            {
                name = value;
            }
            else if (key == "Exec" && exec is null)
            {
                exec = value;
            }
            else if (key == "TryExec" && tryExec is null)
            {
                tryExec = value;
            }
        }

        if (hidden ||
            !string.Equals(entryType, "Application", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(exec))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(tryExec))
        {
            var resolver = findExecutable ?? (cmd => ExternalEditorLauncher.FindExecutableInPath(
                cmd,
                Environment.GetEnvironmentVariable,
                OperatingSystem.IsWindows()));
            if (string.IsNullOrWhiteSpace(resolver(tryExec)))
            {
                return false;
            }
        }

        var parts = ExternalEditorLauncher.ParseCommandLine(exec)
            .Where(t => t is not ("%i" or "%c" or "%k"))
            .ToList();
        if (parts.Count == 0 || string.IsNullOrWhiteSpace(parts[0]))
        {
            return false;
        }

        var executable = parts[0];
        var args = parts.Count > 1 ? parts.Skip(1).ToArray() : null;
        option = new AppLauncherOption(name, executable, args, runInTerminal, desktopFilePath);
        return true;
    }

    internal ProcessStartInfo? BuildCustomOpenStartInfo(AppLauncherOption option, string filePath, OSPlatform os)
    {
        if (option is null || string.IsNullOrWhiteSpace(option.ExecutableOrCommand))
        {
            return null;
        }

        var executable = option.ExecutableOrCommand.Trim();
        var templateArgs = option.Arguments ?? Array.Empty<string>();
        var workingDirectory = FileSystemPath.GetParentDirectory(filePath) ?? Environment.CurrentDirectory;

        if (os == OSPlatform.OSX &&
            (option.IsMacAppBundle || executable.EndsWith(".app", StringComparison.OrdinalIgnoreCase)))
        {
            return BuildMacAppOpenStartInfo(executable, templateArgs, filePath, workingDirectory);
        }

        var resolved = _processRunner.FindExecutableInPath(executable) ?? executable;
        var startInfo = new ProcessStartInfo(resolved)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
        };

        var (args, hasPlaceholder) = ExpandLaunchArguments(templateArgs, filePath);
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (!hasPlaceholder)
        {
            startInfo.ArgumentList.Add(filePath);
        }

        if (os == OSPlatform.Linux &&
            (option.RunInTerminal || ExternalEditorLauncher.IsTerminalEditor(startInfo.FileName, startInfo.ArgumentList)))
        {
            return ExternalEditorLauncher.TryBuildUnixTerminalStartInfo(
                startInfo,
                _getEnvironmentVariable,
                _processRunner.FindExecutableInPath);
        }

        return startInfo;
    }

    private ProcessStartInfo BuildMacAppOpenStartInfo(
        string executable,
        IReadOnlyList<string> templateArgs,
        string filePath,
        string workingDirectory)
    {
        var openPath = _processRunner.FindExecutableInPath("open") ?? "/usr/bin/open";
        var psi = new ProcessStartInfo(openPath)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
        };

        var fileUri = TryBuildFileUri(filePath, out var builtUri) ? builtUri : filePath;
        var waitForApp = false;
        var substitutedInsideArg = false;
        var extraArgs = new List<string>(templateArgs.Count);
        var docTarget = filePath;

        foreach (var rawToken in templateArgs)
        {
            if (rawToken is "%i" or "%c" or "%k")
            {
                continue;
            }

            if (rawToken is "{file}" or "%f" or "%F")
            {
                docTarget = filePath;
                continue;
            }

            if (rawToken is "%u" or "%U")
            {
                docTarget = fileUri;
                continue;
            }

            var expanded = ExpandLaunchToken(rawToken, filePath, fileUri, out var tokenSubstituted);
            if (!tokenSubstituted &&
                (string.Equals(expanded, "-w", StringComparison.Ordinal) ||
                 string.Equals(expanded, "--wait", StringComparison.Ordinal)))
            {
                waitForApp = true;
                continue;
            }

            if (tokenSubstituted)
            {
                substitutedInsideArg = true;
            }

            extraArgs.Add(expanded);
        }

        if (waitForApp)
        {
            psi.ArgumentList.Add("-W");
        }

        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add(executable);

        if (extraArgs.Count == 0)
        {
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(docTarget);
        }
        else if (substitutedInsideArg)
        {
            psi.ArgumentList.Add("--args");
            foreach (var arg in extraArgs)
            {
                psi.ArgumentList.Add(arg);
            }
        }
        else
        {
            psi.ArgumentList.Add(docTarget.StartsWith('-') ? "./" + docTarget : docTarget);
            psi.ArgumentList.Add("--args");
            foreach (var arg in extraArgs)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        return psi;
    }

    private static (IReadOnlyList<string> Args, bool Substituted) ExpandLaunchArguments(
        IReadOnlyList<string> templateArgs,
        string filePath)
    {
        if (templateArgs.Count == 0)
        {
            return (Array.Empty<string>(), false);
        }

        var fileUri = TryBuildFileUri(filePath, out var builtUri) ? builtUri : filePath;
        var result = new List<string>(templateArgs.Count);
        var substituted = false;

        foreach (var rawToken in templateArgs)
        {
            if (rawToken is "%i" or "%c" or "%k")
            {
                continue;
            }

            result.Add(ExpandLaunchToken(rawToken, filePath, fileUri, out var tokenSubstituted));
            if (tokenSubstituted)
            {
                substituted = true;
            }
        }

        return (result, substituted);
    }

    private static string ExpandLaunchToken(
        string rawToken,
        string filePath,
        string fileUri,
        out bool substituted)
    {
        substituted = false;
        if (!rawToken.Contains('%') && !rawToken.Contains("{file}", StringComparison.Ordinal))
        {
            return rawToken;
        }

        var sb = new System.Text.StringBuilder(rawToken.Length);
        var i = 0;
        while (i < rawToken.Length)
        {
            if (rawToken.AsSpan(i).StartsWith("{file}", StringComparison.Ordinal))
            {
                sb.Append(filePath);
                substituted = true;
                i += 6;
                continue;
            }

            if (rawToken[i] == '%' && i + 1 < rawToken.Length)
            {
                var next = rawToken[i + 1];
                if (next == '%')
                {
                    sb.Append('%');
                    i += 2;
                    continue;
                }

                if (next is 'f' or 'F')
                {
                    sb.Append(filePath);
                    substituted = true;
                    i += 2;
                    continue;
                }

                if (next is 'u' or 'U')
                {
                    sb.Append(fileUri);
                    substituted = true;
                    i += 2;
                    continue;
                }
            }

            sb.Append(rawToken[i]);
            i++;
        }

        return sb.ToString();
    }

    private static bool TryBuildFileUri(string path, out string uri)
    {
        uri = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            if (path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal))
            {
                var encodedForUri = path
                    .Replace("%", "%25", StringComparison.Ordinal)
                    .Replace("#", "%23", StringComparison.Ordinal)
                    .Replace("?", "%3F", StringComparison.Ordinal);
                if (Uri.TryCreate("file://" + encodedForUri, UriKind.Absolute, out var posixUri) && posixUri.IsFile)
                {
                    uri = posixUri.AbsoluteUri;
                    return true;
                }
            }

            var candidate = Path.IsPathRooted(path) ? path : Path.GetFullPath(path);
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var parsed) && parsed.IsFile)
            {
                uri = parsed.AbsoluteUri;
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static OSPlatform GetCurrentOsPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return OSPlatform.Windows;
        }
        if (OperatingSystem.IsMacOS())
        {
            return OSPlatform.OSX;
        }
        return OSPlatform.Linux;
    }

    private static bool TryShowWindowsNativeProperties(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            fMask = SeeMaskInvokeIdList,
            lpVerb = "properties",
            lpFile = path,
            nShow = SwShow,
        };
        return ShellExecuteExW(ref info);
    }

    private const uint SeeMaskInvokeIdList = 0x0000000C;
    private const int SwShow = 5;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIconOrMonitor;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo lpExecInfo);
}
