using System.Runtime.InteropServices;

// The medium-integrity supervisor owns both the approval and download UI.
internal static class UpdateDialog
{
    private const string Title = "Windows Tweaking Framework";
    private const int Cancel = 2, Install = 100;
    private const uint Timer = 4, ClickButton = 0x400 + 102, SetProgress = 0x400 + 106;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string title, uint flags);
    internal static void Notify(string message) => MessageBoxW(0, message, Title, 0x10040);

    private delegate int Callback(nint window, uint message, nuint w, nint l, nint data);

    // TASKDIALOGCONFIG and TASKDIALOG_BUTTON are byte-packed in commctrl.h.
    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct Config
    {
        internal uint Size;
        internal nint Parent, Instance;
        internal uint Flags, CommonButtons;
        internal string Title;
        internal nint Icon;
        internal string Instruction, Content;
        internal uint Count;
        internal nint Buttons;
        internal int Default;
        internal uint RadioCount;
        internal nint Radios;
        internal int DefaultRadio;
        internal nint Verification, Expanded, Expand, Collapse, FooterIcon, Footer;
        internal Callback Callback;
        internal nint Data;
        internal uint Width;
    }

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern int TaskDialogIndirect(ref Config config, out int button, nint radio, nint verification);

    [DllImport("user32.dll")]
    private static extern nint PostMessageW(nint window, uint message, nuint w, nint l);

    private static int Show(string instruction, string content, Callback callback, bool progress)
    {
        var config = new Config
        {
            Size = (uint)Marshal.SizeOf<Config>(), Title = Title, Instruction = instruction, Content = content,
            Flags = 0x800u | 0x8u | (progress ? 0x200u : 0), // timer, close button, progress bar
            CommonButtons = progress ? 8u : 0, Default = Cancel, Callback = callback
        };
        int stride = 4 + IntPtr.Size;
        string[] labels = progress ? [] : ["Update and restart", "Remind me later"];
        var strings = labels.Select(Marshal.StringToCoTaskMemUni).ToArray();
        try
        {
            if (!progress)
            {
                config.Count = 2;
                config.Buttons = Marshal.AllocHGlobal(2 * stride);
                for (int i = 0; i < 2; i++)
                {
                    Marshal.WriteInt32(config.Buttons, i * stride, i == 0 ? Install : Cancel);
                    Marshal.WriteIntPtr(config.Buttons, i * stride + 4, strings[i]);
                }
            }
            Marshal.ThrowExceptionForHR(TaskDialogIndirect(ref config, out int button, 0, 0));
            return button;
        }
        finally
        {
            Marshal.FreeHGlobal(config.Buttons);
            foreach (var text in strings) Marshal.FreeCoTaskMem(text);
        }
    }

    internal static bool Confirm(CoreRelease release, CancellationToken token)
    {
        string notes = release.Notes.Length > 1200 ? release.Notes[..1200] + "…" : release.Notes;
        return Show($"Version {release.Version} is available",
            $"Installed: {CoreRelease.Current.ToString(3)}  •  Download: {release.Size / 1048576d:N1} MB\n\n{notes}",
            (window, message, _, _, _) =>
            {
                if (message == Timer && token.IsCancellationRequested) PostMessageW(window, ClickButton, Cancel, 0);
                return 0;
            }, false) == Install;
    }

    internal static async Task<string?> DownloadAsync(CoreRelease release, CancellationTokenSource timeout)
    {
        int percent = 0;
        var download = release.InstallAsync(p => Volatile.Write(ref percent, p), timeout.Token);
        bool finished = false;
        try
        {
            Show($"Installing version {release.Version}", "The framework will restart after verification.",
                (window, message, _, _, _) =>
                {
                    if (message == Timer)
                    {
                        PostMessageW(window, SetProgress, (nuint)Volatile.Read(ref percent), 0);
                        if (download.IsCompleted)
                        {
                            finished = true;
                            PostMessageW(window, ClickButton, Cancel, 0);
                        }
                    }
                    return 0;
                }, true);
        }
        finally { if (!finished) timeout.Cancel(); }
        try
        {
            string folder = await download;
            if (finished) return folder;
            Directory.Delete(folder, true);
        }
        catch (OperationCanceledException) when (!finished) { }
        return null;
    }
}
