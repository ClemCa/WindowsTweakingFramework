using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WindowsTweakingFramework;

internal static class LowIntegrityStorage
{
    internal static bool IsLowIntegrity()
    {
        if (!OperatingSystem.IsWindows()) return false;
        // GetCurrentProcessToken is a Windows SDK macro for this pseudo-handle.
        nint token = new(-4);
        GetTokenInformation(token, 25, nint.Zero, 0, out int size); // TokenIntegrityLevel
        if (size <= 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, 25, buffer, size, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            nint sid = Marshal.ReadIntPtr(buffer);
            int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
            if (count == 0) throw new InvalidOperationException("The process integrity SID has no subauthorities.");
            uint integrity = unchecked((uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1))));
            return integrity < 0x2000; // SECURITY_MANDATORY_MEDIUM_RID
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static string LocalAppDataLow()
    {
        Guid id = new("A520A1A4-1780-4FF6-BD18-167343C5AF16"); // FOLDERID_LocalAppDataLow
        int result = SHGetKnownFolderPath(ref id, 0, nint.Zero, out nint path);
        if (result < 0) Marshal.ThrowExceptionForHR(result);
        try { return Marshal.PtrToStringUni(path) ?? throw new InvalidOperationException("LocalAppDataLow has no path."); }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(nint token, int informationClass, nint information, int length, out int returnLength);
    [DllImport("advapi32.dll")]
    private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32.dll")]
    private static extern nint GetSidSubAuthority(nint sid, uint index);
    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, nint token, out nint path);
}
