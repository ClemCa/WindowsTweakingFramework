// All update UI runs in the supervisor, including the final restart decision.
internal static class UpdateDialog
{
    internal static void Notify(string message, CancellationToken token = default)
    {
        try { new HostDialog("Framework updates", message, "Close").Show(token); }
        catch (Exception e) { Program.Log("updates", e.ToString()); }
    }

    internal static bool Confirm(CoreRelease release, CancellationToken token) =>
        new HostDialog($"Version {release.Version} is available",
            $"Installed: {CoreRelease.Current.ToString(3)}  •  Download: {release.Size / 1048576d:N1} MB",
            "Remind me later", "Update and restart")
        {
            Details = release.Notes.Length > 1200 ? release.Notes[..1200] + "…" : release.Notes
        }.Show(token);

    internal static async Task<string?> DownloadAsync(CoreRelease release, CancellationTokenSource timeout)
    {
        var dialog = new HostDialog($"Installing version {release.Version}",
            "The framework will restart after verification.", "Cancel");
        var download = release.InstallAsync(dialog.Report, timeout.Token);
        bool finished = false;
        try
        {
            finished = dialog.Show(progress: download);
            return finished ? await download : null;
        }
        finally
        {
            if (!finished)
            {
                timeout.Cancel();
                try { Directory.Delete(await download, true); }
                catch (OperationCanceledException) { }
            }
        }
    }
}
