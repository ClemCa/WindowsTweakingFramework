using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

[System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
internal sealed class StartAppFile(string path) : IDisposable
{
    private const uint ReadData = 1, ReadControl = 0x20000;
    private const uint ShareRead = 1, ShareWrite = 2, OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const int FileAttributeTagInfo = 9;
    private const uint FileObject = 1, LabelSecurityInformation = 0x10;
    private const int MandatoryLabelAce = 0x11, InheritOnlyAce = 0x08, NoWriteUp = 1;
    private const int MediumIntegrity = 0x2000;

    private readonly List<SafeFileHandle> handles = [];
    internal string Path { get; } = path;

    internal static StartAppFile? Open(string path)
    {
        // Use local drive paths only. Reject DOS device names, network paths and alternate streams.
        if (path.Length < 4 || path[1] != ':' || path[2] != '\\' || !char.IsAsciiLetter(path[0]) ||
            path.AsSpan(2).Contains(':') || path.Contains('/')) return null;
        path = System.IO.Path.GetFullPath(path);
        string root = path[..3];
        if (new DriveInfo(root).DriveType != DriveType.Fixed) return null;
        string[] components = path[3..].Split('\\');
        if (components.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' '))) return null;

        var opened = new StartAppFile(path);
        bool complete = false;
        try
        {
            // Open from root to leaf, without following reparse points or allowing replacement
            // of any component while it is being used. Also deny writes to the final file.
            if (!opened.Add(root, directory: true)) return null;
            string current = root;
            for (int i = 0; i < components.Length; i++)
            {
                current = System.IO.Path.Combine(current, components[i]);
                if (!opened.Add(current, directory: i < components.Length - 1)) return null;
            }
            complete = true;
            return opened;
        }
        finally { if (!complete) opened.Dispose(); }
    }

    private bool Add(string path, bool directory)
    {
        var handle = CreateFileW(path, ReadData | ReadControl, directory ? ShareRead | ShareWrite : ShareRead,
            0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        handles.Add(handle);
        return !handle.IsInvalid && GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var info, 8) &&
            (info.Attributes & FileAttributes.ReparsePoint) == 0 &&
            ((info.Attributes & FileAttributes.Directory) != 0) == directory &&
            RejectsLowWrites(handle);
    }

    private static bool RejectsLowWrites(SafeFileHandle handle)
    {
        if (GetSecurityInfo(handle, FileObject, LabelSecurityInformation, 0, 0, 0, out nint acl, out nint descriptor) != 0)
            return false;
        try
        {
            // Objects without an effective mandatory label default to medium integrity.
            if (acl == 0) return true;
            int count = (ushort)Marshal.ReadInt16(acl, 4);
            for (uint i = 0; i < count; i++)
            {
                if (!GetAce(acl, i, out nint ace)) return false;
                if (Marshal.ReadByte(ace) != MandatoryLabelAce || (Marshal.ReadByte(ace, 1) & InheritOnlyAce) != 0)
                    continue;
                string sid = new SecurityIdentifier(ace + 8).Value;
                if (!int.TryParse(sid.AsSpan(sid.LastIndexOf('-') + 1), out int integrity) ||
                    integrity < MediumIntegrity || (Marshal.ReadInt32(ace, 4) & NoWriteUp) == 0) return false;
            }
            return true;
        }
        finally { LocalFree(descriptor); }
    }

    public void Dispose()
    {
        foreach (var handle in handles) handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        internal FileAttributes Attributes;
        internal uint Tag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out AttributeTag info, uint size);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle file, uint type, uint information, nint owner,
        nint group, nint dacl, out nint sacl, out nint descriptor);

    [DllImport("advapi32.dll")]
    private static extern bool GetAce(nint acl, uint index, out nint ace);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
