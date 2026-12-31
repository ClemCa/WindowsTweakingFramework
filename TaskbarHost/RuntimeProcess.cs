using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WindowsTweakingFramework.Hosting;

[System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
internal sealed class RuntimeProcess : IDisposable
{
    private const uint TokenAssignPrimary = 0x0001, TokenDuplicate = 0x0002, TokenQuery = 0x0008;
    private const uint TokenAdjustDefault = 0x0080;
    private const uint RuntimeTokenAccess = TokenAssignPrimary | TokenDuplicate | TokenQuery | TokenAdjustDefault;
    private const uint DisableMaxPrivilege = 0x0001;
    private const uint CreateSuspendedFlag = 0x00000004, ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const uint JobSilentBreakawayOk = 0x1000, JobKillOnClose = 0x2000;
    private const uint JobListAttribute = 0x0002000D;
    private const uint HandleListAttribute = 0x00020002, StartUseStdHandles = 0x100;
    private const int JobExtendedLimitInformation = 9;
    private const int ErrorInsufficientBuffer = 122;
    private const string LowIntegritySid = "S-1-16-4096";
    private const string MediumIntegritySid = "S-1-16-8192";

    private readonly SafeFileHandle job;
    private readonly Task<int> exit;
    internal int Id { get; }

    private RuntimeProcess(int id, SafeFileHandle job, SafeProcessHandle process)
    {
        Id = id;
        this.job = job;
        exit = ObserveExitAsync(process);
    }

    internal static RuntimeProcess Start(string executable, string arguments) =>
        StartRestricted(executable, arguments);

    internal static RuntimeProcess StartProbe(string executable, string arguments,
        AnonymousPipeServerStream input, AnonymousPipeServerStream output)
    {
        try
        {
            SecurityAttributes attributes = new() { Size = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = 1 };
            const uint genericWrite = 0x40000000, shareReadWrite = 3, openExisting = 3;
            using var error = CreateFile("NUL", genericWrite, shareReadWrite, ref attributes, openExisting, 0, 0);
            Check(!error.IsInvalid);
            return StartRestricted(executable, arguments,
                new StandardHandles(input.ClientSafePipeHandle.DangerousGetHandle(),
                    output.ClientSafePipeHandle.DangerousGetHandle(), error.DangerousGetHandle()),
                Path.GetDirectoryName(executable), allowBreakaway: false);
        }
        finally
        {
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
        }
    }

    private static RuntimeProcess StartRestricted(string executable, string arguments,
        StandardHandles handles = default, string? directory = null, bool allowBreakaway = true)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
            throw new PlatformNotSupportedException("The taskbar runtime requires Windows 10 version 1607 or later.");
        ArgumentException.ThrowIfNullOrEmpty(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!Path.IsPathFullyQualified(executable) || executable.Contains('"') ||
            executable.Contains('\0') || arguments.Contains('\0'))
            throw new ArgumentException("Expected a fully qualified executable path and a valid command line.");
        executable = Path.GetFullPath(executable);

        Check(OpenProcessToken(GetCurrentProcess(), RuntimeTokenAccess, out var parent));
        using (parent)
        {
            VerifySupervisor(parent);
            Check(CreateRestrictedToken(parent, DisableMaxPrivilege, 0, 0, 0, 0, 0, 0, out var token));
            using (token)
            {
                SetLowIntegrity(token);
                VerifyToken(token);
                return Launch(executable, arguments, token, directory, handles, allowBreakaway);
            }
        }
    }

    internal static void VerifySupervisor()
    {
        Check(OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token));
        using (token) VerifySupervisor(token);
    }

    private static void VerifySupervisor(SafeAccessTokenHandle token)
    {
        if (ReadTokenSid(token, TokenInformation.IntegrityLevel).Value != MediumIntegritySid ||
            IsElevatedOrAdmin(token) || ReadTokenValue(token, TokenInformation.UIAccess) != 0)
            throw new InvalidOperationException("Run TaskbarHost as a standard user without elevation or UIAccess.");
    }

    internal static void VerifyRuntime()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
            throw new PlatformNotSupportedException("The taskbar runtime requires Windows 10 version 1607 or later.");
        Check(OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token));
        using (token)
            VerifyToken(token);
    }

    internal Task<int> WaitForExitAsync() => exit;

    public void Dispose() => job.Dispose();

    // Only the explicit Bun shebang opts into Bun. Never execute arbitrary shebang commands.
    internal static string ScriptRuntime(string entry)
    {
        ReadOnlySpan<byte> bun = "#!/usr/bin/env bun"u8;
        Span<byte> header = stackalloc byte[bun.Length + 2];
        using var stream = File.OpenRead(entry);
        var prefix = header[..stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false)];
        return prefix.StartsWith(bun) && (prefix.Length == bun.Length ||
            prefix[bun.Length] == '\n' || prefix[bun.Length..].SequenceEqual("\r\n"u8)) ? "bun.exe" : "node.exe";
    }

    // Each plugin gets a job owned only by the runtime. Attach it at creation so even
    // a runtime crash during launch cannot leave an unowned plugin running.
    internal static RuntimeProcess StartPlugin(string entry, string directory,
        AnonymousPipeServerStream input, AnonymousPipeServerStream output, bool describe = false)
    {
        try
        {
            bool script = !entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            string arguments = script ? $"\"{entry}\"" : "";
            if (describe) arguments = (arguments + " " + PluginExecutable.DescribeArgument).TrimStart();
            return Launch(script ? ScriptRuntime(entry) : entry, arguments, null, directory,
                new StandardHandles(input.ClientSafePipeHandle.DangerousGetHandle(),
                    output.ClientSafePipeHandle.DangerousGetHandle()), allowBreakaway: !describe);
        }
        finally
        {
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
        }
    }

    private readonly record struct StandardHandles(nint Input, nint Output, nint Error = 0);

    private static RuntimeProcess Launch(string executable, string arguments, SafeAccessTokenHandle? token,
        string? directory, StandardHandles handles, bool allowBreakaway = true)
    {
        var job = CreateJobObject(0, null);
        try
        {
            Check(!job.IsInvalid);
            // Normal plugins can launch desktop applications that survive teardown. Probes cannot.
            uint jobFlags = JobKillOnClose | (allowBreakaway ? JobSilentBreakawayOk : 0);
            ExtendedLimits limits = new() { Basic = new() { Flags = jobFlags } };
            Check(SetInformationJobObject(job, JobExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()));
            var info = CreateSuspended(executable, arguments, token, job, directory, handles);
            var process = new SafeProcessHandle(info.Process, ownsHandle: true);
            using var thread = new SafeFileHandle(info.Thread, ownsHandle: true);
            try
            {
                if (token != null)
                {
                    Check(OpenProcessToken(info.Process, TokenQuery, out var child));
                    using (child) VerifyToken(child);
                }
                Check(IsProcessInJob(process, job, out bool inJob));
                if (!inJob)
                    throw new InvalidOperationException("The child process is outside its job.");
                int id = checked((int)info.ProcessId);
                uint previousSuspendCount = ResumeThread(thread);
                Check(previousSuspendCount != uint.MaxValue);
                if (previousSuspendCount != 1)
                    throw new InvalidOperationException("The child process had an unexpected suspension count.");
                return new RuntimeProcess(id, job, process);
            }
            catch
            {
                TerminateProcess(process, 1);
                process.Dispose();
                throw;
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    private static ProcessInformation CreateSuspended(string executable, string arguments, SafeAccessTokenHandle? token,
        SafeFileHandle job, string? directory, StandardHandles stdio)
    {
        bool inheritHandles = stdio.Input != 0;
        int count = inheritHandles ? 2 : 1;
        nuint size = 0;
        if (InitializeProcThreadAttributeList(0, count, 0, ref size) ||
            Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not size the runtime process attribute list.");
        int listSize = checked((int)size);
        nint list = Marshal.AllocHGlobal(checked(listSize + 4 * IntPtr.Size));
        try
        {
            Check(InitializeProcThreadAttributeList(list, count, 0, ref size));
            try
            {
                nint jobValue = list + listSize;
                Marshal.WriteIntPtr(jobValue, job.DangerousGetHandle());
                Check(UpdateProcThreadAttribute(list, 0, JobListAttribute, jobValue, (nuint)IntPtr.Size, 0, 0));
                StartupInfoEx startup = new() { Size = Marshal.SizeOf<StartupInfoEx>(), Attributes = list };
                var command = new StringBuilder($"\"{executable}\" {arguments}");
                const uint flags = CreateSuspendedFlag | ExtendedStartupInfoPresent | CreateNoWindow;
                ProcessInformation info;
                if (inheritHandles)
                {
                    // Launches can overlap. Inherit only this instance's standard handles.
                    nint handles = jobValue + IntPtr.Size;
                    Marshal.WriteIntPtr(handles, stdio.Input);
                    Marshal.WriteIntPtr(handles, IntPtr.Size, stdio.Output);
                    Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, stdio.Error);
                    int handleCount = stdio.Error == 0 ? 2 : 3;
                    Check(UpdateProcThreadAttribute(list, 0, HandleListAttribute, handles,
                        (nuint)(handleCount * IntPtr.Size), 0, 0));
                    startup.Flags = (int)StartUseStdHandles;
                    startup.StdInput = stdio.Input;
                    startup.StdOutput = stdio.Output;
                    startup.StdError = stdio.Error;
                }
                if (token != null)
                    Check(CreateProcessAsUser(token, executable, command, 0, 0, inheritHandles,
                        flags, 0, directory, ref startup, out info));
                else
                    Check(CreateProcess(null, command, 0, 0, inheritHandles, flags, 0, directory, ref startup, out info));
                return info;
            }
            finally { DeleteProcThreadAttributeList(list); }
        }
        finally
        {
            GC.KeepAlive(job);
            Marshal.FreeHGlobal(list);
        }
    }

    private static async Task<int> ObserveExitAsync(SafeProcessHandle process)
    {
        // The asynchronous waiter owns the process handle until it has read the exit code.
        // Dispose can therefore close the job even while callers are awaiting process exit.
        using (process)
        using (var wait = new ProcessWaitHandle(process))
        {
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = ThreadPool.RegisterWaitForSingleObject(wait,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
                exited, Timeout.Infinite, executeOnlyOnce: true);
            try
            {
                await exited.Task.ConfigureAwait(false);
                Check(GetExitCodeProcess(process, out int exitCode));
                return exitCode;
            }
            finally { registration.Unregister(null); }
        }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        internal ProcessWaitHandle(SafeProcessHandle process)
            => SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
    }

    private static void VerifyToken(SafeAccessTokenHandle token)
    {
        const uint noWriteUp = 0x1;
        if (ReadTokenSid(token, TokenInformation.IntegrityLevel).Value != LowIntegritySid || IsElevatedOrAdmin(token) ||
            ReadTokenValue(token, TokenInformation.UIAccess) != 0 ||
            (ReadTokenValue(token, TokenInformation.MandatoryPolicy) & noWriteUp) == 0)
            throw new InvalidOperationException("The taskbar runtime requires a low-integrity, non-admin token without UIAccess.");
    }

    private static bool IsElevatedOrAdmin(SafeAccessTokenHandle token)
    {
        if (ReadTokenValue(token, TokenInformation.Elevation) != 0)
            return true;

        const uint groupEnabled = 0x4;
        nint buffer = ReadTokenData(token, TokenInformation.Groups);
        try
        {
            int count = Marshal.ReadInt32(buffer);
            // The first SID_AND_ATTRIBUTES entry follows the count, aligned to pointer size.
            nint entry = buffer + IntPtr.Size;
            int entrySize = Marshal.SizeOf<SidAndAttributes>();
            for (int i = 0; i < count; i++, entry += entrySize)
            {
                var group = Marshal.PtrToStructure<SidAndAttributes>(entry);
                if ((group.Attributes & groupEnabled) != 0 &&
                    new SecurityIdentifier(group.Sid).IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
                    return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static SecurityIdentifier ReadTokenSid(SafeAccessTokenHandle token, TokenInformation kind)
    {
        nint buffer = ReadTokenData(token, kind);
        try { return new SecurityIdentifier(Marshal.ReadIntPtr(buffer)); }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static nint ReadTokenData(SafeAccessTokenHandle token, TokenInformation kind)
    {
        if (GetTokenInformation(token, kind, 0, 0, out int size) ||
            Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not size token information ({kind}).");
        nint buffer = Marshal.AllocHGlobal(size);
        if (GetTokenInformation(token, kind, buffer, size, out _)) return buffer;
        int error = Marshal.GetLastWin32Error();
        Marshal.FreeHGlobal(buffer);
        throw new Win32Exception(error, $"Could not read token information ({kind}).");
    }

    private static uint ReadTokenValue(SafeAccessTokenHandle token, TokenInformation kind)
    {
        Check(GetTokenInformation(token, kind, out uint value, sizeof(uint), out _));
        return value;
    }

    private static void SetLowIntegrity(SafeAccessTokenHandle token)
    {
        const uint integrityGroup = 0x20;
        var sid = new SecurityIdentifier(LowIntegritySid);
        var sidBytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(sidBytes, 0);
        int labelSize = Marshal.SizeOf<SidAndAttributes>();
        int size = labelSize + sidBytes.Length;
        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            nint sidPointer = buffer + labelSize;
            Marshal.Copy(sidBytes, 0, sidPointer, sidBytes.Length);
            Marshal.StructureToPtr(new SidAndAttributes { Sid = sidPointer, Attributes = integrityGroup }, buffer, false);
            Check(SetTokenInformation(token, TokenInformation.IntegrityLevel, buffer, size));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void Check(bool success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private enum TokenInformation
    {
        Groups = 2, Elevation = 20,
        IntegrityLevel = 25, UIAccess = 26, MandatoryPolicy = 27
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        internal nint Sid;
        internal uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        internal long PerProcessUserTime, PerJobUserTime;
        internal uint Flags;
        internal nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        internal uint ActiveProcessLimit;
        internal nuint Affinity;
        internal uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        internal BasicLimits Basic;
        internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        internal nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        internal int Size;
        internal nint Reserved, Desktop, Title;
        internal int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        internal short ShowWindow, ReservedSize;
        internal nint ReservedData, StdInput, StdOutput, StdError, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal nint Process, Thread;
        internal uint ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Size;
        internal nint SecurityDescriptor;
        internal int InheritHandle;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags, uint disableSidCount,
        nint sidsToDisable, uint deletePrivilegeCount, nint privilegesToDelete, uint restrictSidCount,
        nint sidsToRestrict, out SafeAccessTokenHandle restrictedToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, TokenInformation kind,
        out uint value, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, TokenInformation kind,
        nint value, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, TokenInformation kind, nint value, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        ref SecurityAttributes attributes, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits value, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nuint attribute,
        nint value, nuint size, nint previous, nint returned);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle token, string application,
        StringBuilder command, nint processAttributes, nint threadAttributes, bool inheritHandles, uint flags,
        nint environment, string? directory, ref StartupInfoEx startup, out ProcessInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string? application, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint flags, nint environment, string? directory,
        ref StartupInfoEx startup, out ProcessInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);
}
