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

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CrabCommander.Common.Preview;

/// <summary>
/// Launches <c>Decoder.Worker</c> on Windows 10/11 inside a zero-capability Win32 AppContainer
/// paired with a Job Object (memory ceiling, active process limit = 1, UI restrictions, kill on
/// close) and exploit-mitigation policies compatible with .NET 10 apphost, SkiaSharp, and PDFium
/// (no admin prep required).
/// </summary>
public sealed class WindowsAppContainerLauncher : ISandboxLauncher
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();
    private const string ProfileName = "CrabCommander.DecoderWorker.v1";
    private const int ErrorAlreadyExistsHr = unchecked((int)0x800700B7);
    /// <summary>
    /// Exploit-mitigation policy bits applied to the AppContainer worker process.
    /// Deliberately omits <c>WIN32K_SYSTEM_CALL_DISABLE_ALWAYS_ON</c> (<c>1UL &lt;&lt; 28</c>)
    /// because the .NET 10 apphost, <c>libSkiaSharp.dll</c>, and <c>pdfium.dll</c> statically
    /// import <c>USER32.dll</c> / <c>GDI32.dll</c>, which fail <c>DllMain</c> with
    /// <c>STATUS_DLL_INIT_FAILED</c> (<c>0xC0000142</c>) when Win32k syscalls are disabled.
    /// </summary>
    public const ulong ProcessMitigationPolicy =
        (1UL << 12) | // PROCESS_CREATION_MITIGATION_POLICY_HEAP_TERMINATE_ALWAYS_ON
        (1UL << 16) | // PROCESS_CREATION_MITIGATION_POLICY_BOTTOM_UP_ASLR_ALWAYS_ON
        (1UL << 20) | // PROCESS_CREATION_MITIGATION_POLICY_HIGH_ENTROPY_ASLR_ALWAYS_ON
        (1UL << 24) | // PROCESS_CREATION_MITIGATION_POLICY_STRICT_HANDLE_CHECKS_ALWAYS_ON
        (1UL << 32) | // PROCESS_CREATION_MITIGATION_POLICY_EXTENSION_POINT_DISABLE_ALWAYS_ON
        (1UL << 56);  // PROCESS_CREATION_MITIGATION_POLICY_IMAGE_LOAD_NO_LOW_LABEL_ALWAYS_ON

    private readonly static object ProfileGate = new();
    private static string? _workerDirGranted;

    public string BackendName => "Windows AppContainer + Job Object";
    public bool IsSandboxed => true;

    public static string BuildCommandLine(WorkerLaunchSpec spec) =>
        spec.UsesDotnetMuxer
            ? $"\"{spec.HostMuxerPath}\" \"{spec.WorkerExecutablePath}\""
            : $"\"{spec.WorkerExecutablePath}\"";

    public static uint BuildCreationFlags(WorkerLaunchSpec spec)
    {
        const uint createSuspended = 0x00000004;
        const uint createUnicodeEnvironment = 0x00000400;
        const uint createNoWindow = 0x08000000;
        const uint extendedStartupInfo = 0x00080000;
        const uint belowNormal = 0x00004000;
        var flags = createSuspended | createUnicodeEnvironment | createNoWindow | extendedStartupInfo;
        if (spec.BelowNormalPriority)
        {
            flags |= belowNormal;
        }
        return flags;
    }

    public static byte[] BuildUnicodeEnvironmentBlock(System.Collections.IDictionary? baseEnvironment = null)
    {
        var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var source = baseEnvironment ?? Environment.GetEnvironmentVariables();
        foreach (System.Collections.DictionaryEntry entry in source)
        {
            if (entry.Key is string key && !string.IsNullOrEmpty(key) && entry.Value is string val)
            {
                merged[key] = val;
            }
        }

        // Disable diagnostic IPC named pipes and TieredPGO inside zero-capability AppContainers so
        // the .NET 10 runtime starts cleanly without failing pipe creation under AppContainer ACLs.
        merged["DOTNET_EnableDiagnostics"] = "0";
        merged["COMPlus_EnableDiagnostics"] = "0";
        merged["DOTNET_TieredPGO"] = "0";

        var sb = new StringBuilder();
        foreach (var kvp in merged)
        {
            sb.Append(kvp.Key).Append('=').Append(kvp.Value).Append('\0');
        }
        sb.Append('\0');
        return Encoding.Unicode.GetBytes(sb.ToString());
    }

    public SandboxProbeResult Probe(WorkerLaunchSpec spec)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new SandboxProbeResult(false, BackendName, "Not running on Windows.");
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            return new SandboxProbeResult(false, BackendName, "Requires Windows 10 1809 or newer.");
        }

        try
        {
            EnsureProfileAndWorkerAcl(spec.WorkerDirectory);
            return new SandboxProbeResult(true, BackendName, "AppContainer + hardened Job Object ready.");
        }
        catch (Exception ex)
        {
            Logger.Error($"Windows AppContainer Probe failed for '{spec.WorkerDirectory}': {ex}");
            return new SandboxProbeResult(false, BackendName, $"AppContainer setup failed: {ex.Message}");
        }
    }

    public ISandboxedProcess Spawn(WorkerLaunchSpec spec)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WindowsAppContainerLauncher is only supported on Windows.");
        }

        return SpawnWindowsAppContainer(spec);
    }

    [SupportedOSPlatform("windows")]
    private static void EnsureProfileAndWorkerAcl(string workerDir)
    {
        lock (ProfileGate)
        {
            var hr = CreateAppContainerProfile(
                ProfileName,
                "CrabCommander Decoder Worker",
                "Headless zero-capability sandbox for CrabCommander file decoders.",
                IntPtr.Zero,
                0,
                out var sid);

            if (hr == ErrorAlreadyExistsHr)
            {
                hr = DeriveAppContainerSidFromAppContainerName(ProfileName, out sid);
                if (hr != 0)
                {
                    throw CreateWin32Failure(hr, "DeriveAppContainerSidFromAppContainerName failed", $"Profile={ProfileName}");
                }
            }
            else if (hr != 0)
            {
                throw CreateWin32Failure(hr, "CreateAppContainerProfile failed", $"Profile={ProfileName}");
            }

            try
            {
                if (!string.Equals(_workerDirGranted, workerDir, StringComparison.OrdinalIgnoreCase) &&
                    System.IO.Directory.Exists(workerDir))
                {
                    try
                    {
                        var securityIdentifier = new SecurityIdentifier(sid);
                        var dirInfo = new DirectoryInfo(workerDir);
                        var security = dirInfo.GetAccessControl();
                        security.AddAccessRule(new FileSystemAccessRule(
                            securityIdentifier,
                            FileSystemRights.ReadAndExecute,
                            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                            PropagationFlags.None,
                            AccessControlType.Allow));
                        dirInfo.SetAccessControl(security);
                        _workerDirGranted = workerDir;
                    }
                    catch (Exception aclEx)
                    {
                        Logger.Warn($"Could not update ACL on worker directory '{workerDir}' (continuing): {aclEx.Message}");
                    }
                }
            }
            finally
            {
                if (sid != IntPtr.Zero)
                {
                    FreeSid(sid);
                }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static ISandboxedProcess SpawnWindowsAppContainer(WorkerLaunchSpec spec)
    {
        EnsureProfileAndWorkerAcl(spec.WorkerDirectory);

        var hr = DeriveAppContainerSidFromAppContainerName(ProfileName, out var containerSid);
        if (hr != 0)
        {
            throw CreateWin32Failure(hr, "DeriveAppContainerSidFromAppContainerName failed", $"Profile={ProfileName}");
        }

        SafeFileHandle? stdinRead = null, stdinWrite = null;
        SafeFileHandle? stdoutRead = null, stdoutWrite = null;
        SafeFileHandle? stderrRead = null, stderrWrite = null;
        SafeFileHandle? jobHandle = null;
        var attrList = IntPtr.Zero;
        var secCapPtr = IntPtr.Zero;
        var mitigationPtr = IntPtr.Zero;
        var handleListPtr = IntPtr.Zero;
        var envPtr = IntPtr.Zero;

        try
        {
            CreateInheritablePipe(out stdinRead, out stdinWrite, parentWrites: true);
            CreateInheritablePipe(out stdoutRead, out stdoutWrite, parentWrites: false);
            CreateInheritablePipe(out stderrRead, out stderrWrite, parentWrites: false);

            var secCap = new SECURITY_CAPABILITIES
            {
                AppContainerSid = containerSid,
                Capabilities = IntPtr.Zero,
                CapabilityCount = 0,
                Reserved = 0,
            };
            secCapPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_CAPABILITIES>());
            Marshal.StructureToPtr(secCap, secCapPtr, false);

            mitigationPtr = Marshal.AllocHGlobal(sizeof(ulong));
            Marshal.WriteInt64(mitigationPtr, unchecked((long)ProcessMitigationPolicy));

            handleListPtr = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handleListPtr, 0, stdinRead.DangerousGetHandle());
            Marshal.WriteIntPtr(handleListPtr, IntPtr.Size, stdoutWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handleListPtr, IntPtr.Size * 2, stderrWrite.DangerousGetHandle());

            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 3, 0, ref size);
            attrList = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attrList, 3, 0, ref size))
            {
                throw CreateWin32Failure(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed");
            }

            if (!UpdateProcThreadAttribute(
                    attrList,
                    0,
                    (IntPtr)PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES,
                    secCapPtr,
                    (IntPtr)Marshal.SizeOf<SECURITY_CAPABILITIES>(),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw CreateWin32Failure(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute (SECURITY_CAPABILITIES) failed");
            }

            if (!UpdateProcThreadAttribute(
                    attrList,
                    0,
                    (IntPtr)PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY,
                    mitigationPtr,
                    (IntPtr)sizeof(ulong),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw CreateWin32Failure(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute (MITIGATION_POLICY) failed");
            }

            if (!UpdateProcThreadAttribute(
                    attrList,
                    0,
                    (IntPtr)PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                    handleListPtr,
                    (IntPtr)(IntPtr.Size * 3),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw CreateWin32Failure(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute (HANDLE_LIST) failed");
            }

            jobHandle = CreateRestrictedJob(spec.MemoryLimitBytes);

            var applicationName = spec.UsesDotnetMuxer ? spec.HostMuxerPath : spec.WorkerExecutablePath;
            var commandLine = new StringBuilder(BuildCommandLine(spec));

            var startupInfo = new STARTUPINFOEX
            {
                StartupInfo = new STARTUPINFO
                {
                    cb = Marshal.SizeOf<STARTUPINFOEX>(),
                    dwFlags = STARTF_USESTDHANDLES,
                    hStdInput = stdinRead.DangerousGetHandle(),
                    hStdOutput = stdoutWrite.DangerousGetHandle(),
                    hStdError = stderrWrite.DangerousGetHandle(),
                },
                lpAttributeList = attrList,
            };

            var envBytes = BuildUnicodeEnvironmentBlock();
            envPtr = Marshal.AllocHGlobal(envBytes.Length);
            Marshal.Copy(envBytes, 0, envPtr, envBytes.Length);

            var flags = BuildCreationFlags(spec);

            if (!CreateProcessW(
                    applicationName,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: true,
                    flags,
                    envPtr,
                    spec.WorkerDirectory,
                    ref startupInfo,
                    out var procInfo))
            {
                var err = Marshal.GetLastWin32Error();
                throw CreateWin32Failure(
                    err,
                    "CreateProcessW failed for AppContainer Decoder.Worker",
                    $"App=\"{applicationName}\", CmdLine={commandLine}, WorkDir=\"{spec.WorkerDirectory}\", Flags=0x{flags:X}");
            }

            try
            {
                if (!AssignProcessToJobObject(jobHandle, procInfo.hProcess))
                {
                    throw CreateWin32Failure(Marshal.GetLastWin32Error(), "AssignProcessToJobObject failed");
                }

                if (ResumeThread(procInfo.hThread) == uint.MaxValue)
                {
                    throw CreateWin32Failure(Marshal.GetLastWin32Error(), "ResumeThread failed");
                }
            }
            catch
            {
                TerminateProcess(procInfo.hProcess, 1);
                CloseHandle(procInfo.hProcess);
                CloseHandle(procInfo.hThread);
                throw;
            }

            Logger.Info($"Spawned Windows AppContainer Decoder.Worker (PID={procInfo.dwProcessId}, App=\"{applicationName}\", WorkDir=\"{spec.WorkerDirectory}\").");

            CloseHandle(procInfo.hThread);
            stdinRead.Dispose();
            stdoutWrite.Dispose();
            stderrWrite.Dispose();

            return new WindowsJobSandboxedProcess(
                procInfo.hProcess,
                (int)procInfo.dwProcessId,
                jobHandle,
                stdinWrite,
                stdoutRead,
                stderrRead);
        }
        catch
        {
            stdinRead?.Dispose();
            stdinWrite?.Dispose();
            stdoutRead?.Dispose();
            stdoutWrite?.Dispose();
            stderrRead?.Dispose();
            stderrWrite?.Dispose();
            jobHandle?.Dispose();
            throw;
        }
        finally
        {
            if (attrList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }
            if (secCapPtr != IntPtr.Zero) Marshal.FreeHGlobal(secCapPtr);
            if (mitigationPtr != IntPtr.Zero) Marshal.FreeHGlobal(mitigationPtr);
            if (handleListPtr != IntPtr.Zero) Marshal.FreeHGlobal(handleListPtr);
            if (envPtr != IntPtr.Zero) Marshal.FreeHGlobal(envPtr);
            FreeSid(containerSid);
        }
    }

    private static Win32Exception CreateWin32Failure(int error, string step, string? context = null)
    {
        var osMessage = new Win32Exception(error).Message;
        var full = string.IsNullOrWhiteSpace(context)
            ? $"{step} (Win32 0x{error:X8} / {error}: {osMessage})."
            : $"{step} (Win32 0x{error:X8} / {error}: {osMessage}) [{context}].";
        Logger.Error(full);
        return new Win32Exception(error, full);
    }

    private static void CreateInheritablePipe(out SafeFileHandle read, out SafeFileHandle write, bool parentWrites)
    {
        var sa = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            bInheritHandle = true,
            lpSecurityDescriptor = IntPtr.Zero,
        };
        if (!CreatePipe(out read, out write, ref sa, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe failed.");
        }

        const uint HANDLE_FLAG_INHERIT = 0x00000001;
        var nonInherited = parentWrites ? write : read;
        SetHandleInformation(nonInherited, HANDLE_FLAG_INHERIT, 0);
    }

    private static SafeFileHandle CreateRestrictedJob(long memoryLimitBytes)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW failed.");
        }

        var ext = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE |
                             JOB_OBJECT_LIMIT_PROCESS_MEMORY |
                             JOB_OBJECT_LIMIT_ACTIVE_PROCESS,
                ActiveProcessLimit = 1,
            },
            ProcessMemoryLimit = (UIntPtr)memoryLimitBytes,
        };
        var extPtr = Marshal.AllocHGlobal(Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        try
        {
            Marshal.StructureToPtr(ext, extPtr, false);
            if (!SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, extPtr, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject (ExtendedLimitInformation) failed.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(extPtr);
        }

        var ui = new JOBOBJECT_BASIC_UI_RESTRICTIONS { UIRestrictionsClass = 0x000000FF };
        var uiPtr = Marshal.AllocHGlobal(Marshal.SizeOf<JOBOBJECT_BASIC_UI_RESTRICTIONS>());
        try
        {
            Marshal.StructureToPtr(ui, uiPtr, false);
            SetInformationJobObject(job, 4 /* BasicUIRestrictions */, uiPtr, (uint)Marshal.SizeOf<JOBOBJECT_BASIC_UI_RESTRICTIONS>());
        }
        finally
        {
            Marshal.FreeHGlobal(uiPtr);
        }

        return job;
    }

    private sealed class WindowsJobSandboxedProcess : ISandboxedProcess
    {
        private const uint StillActiveExitCode = 259;

        private readonly IntPtr _processHandle;
        private readonly SafeFileHandle _job;
        private readonly FileStream _stdin;
        private readonly FileStream _stdout;
        private readonly FileStream _stderrStream;
        private readonly Thread _exitWatcher;
        private int _disposed;
        private int _exitSignaled;

        public WindowsJobSandboxedProcess(
            IntPtr processHandle,
            int processId,
            SafeFileHandle job,
            SafeFileHandle stdinWrite,
            SafeFileHandle stdoutRead,
            SafeFileHandle stderrRead)
        {
            _processHandle = processHandle;
            ProcessId = processId;
            _job = job;
            _stdin = new FileStream(stdinWrite, FileAccess.Write, 4096, isAsync: false);
            _stdout = new FileStream(stdoutRead, FileAccess.Read, 4096, isAsync: false);
            _stderrStream = new FileStream(stderrRead, FileAccess.Read, 4096, isAsync: false);
            StandardError = new StreamReader(_stderrStream);

            _exitWatcher = new Thread(() =>
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    if (WaitForSingleObject(_processHandle, 100) == 0)
                    {
                        SignalExited();
                        break;
                    }
                }
            })
            {
                Name = $"AppContainerExitWatch-{processId}",
                IsBackground = true,
            };
            _exitWatcher.Start();
        }

        public int ProcessId { get; }
        public Stream StandardInput => _stdin;
        public Stream StandardOutput => _stdout;
        public StreamReader StandardError { get; }
        public bool HasExited => WaitForSingleObject(_processHandle, 0) == 0;
        public int? ExitCode
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return null;
                }

                return GetExitCodeProcess(_processHandle, out var code) && code != StillActiveExitCode
                    ? unchecked((int)code)
                    : null;
            }
        }
        public event EventHandler? Exited;

        private void SignalExited()
        {
            if (Interlocked.Exchange(ref _exitSignaled, 1) == 0)
            {
                Exited?.Invoke(this, EventArgs.Empty);
            }
        }

        public void Kill(bool entireProcessTree = true)
        {
            try { _job.Dispose(); } catch { }
            try { TerminateProcess(_processHandle, 1); } catch { }
            SignalExited();
        }

        public async Task WaitForExitAsync(CancellationToken cancellationToken = default)
        {
            await Task.Run(() =>
            {
                while (Volatile.Read(ref _disposed) == 0 && !HasExited && !cancellationToken.IsCancellationRequested)
                {
                    WaitForSingleObject(_processHandle, 50);
                }
            }, cancellationToken).ConfigureAwait(false);
            if (HasExited)
            {
                SignalExited();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Kill();
            try { _exitWatcher.Join(250); } catch { }
            _stdin.Dispose();
            _stdout.Dispose();
            StandardError.Dispose();
            CloseHandle(_processHandle);
        }
    }

    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const int PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;
    private const int PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY = 0x00020007;
    private const int PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES = 0x00020009;
    private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
    private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_CAPABILITIES
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public uint CapabilityCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public int dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_UI_RESTRICTIONS
    {
        public uint UIRestrictionsClass;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(
        string pszAppContainerName,
        string pszDisplayName,
        string pszDescription,
        IntPtr pCapabilities,
        uint dwCapabilityCount,
        out IntPtr ppSidAppContainerSid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string pszAppContainerName, out IntPtr ppsidAppContainerSid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr pSid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafeFileHandle hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle hJob, int infoClass, IntPtr lpInfo, uint cbInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
