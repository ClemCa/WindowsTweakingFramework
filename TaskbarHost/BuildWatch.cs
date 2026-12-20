internal sealed partial class Catalog
{
    private void Reload(string path, Module previous) => Background(previous.Registration.Id, async () =>
    {
        if (modules.GetValueOrDefault(path) != previous || previous.Expiry != null) return;
        var id = previous.Registration.Id;
        try
        {
            await EnableAsync(path, debug: true, id);
            Program.Log(id, $"Reloaded {path}");
        }
        catch (Exception e) { Program.Log(id, $"Reload failed for {path}: {e}"); }
    });

    private sealed class BuildWatch : IDisposable
    {
        private readonly FileSystemWatcher watcher;
        private readonly Timer timer;

        internal BuildWatch(string path, Action reload)
        {
            watcher = new(Path.GetDirectoryName(path)!, Path.GetFileName(path));
            timer = new(_ => reload());
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Renamed += Changed;
            try { watcher.EnableRaisingEvents = true; }
            catch { Dispose(); throw; }
        }

        private void Changed(object sender, FileSystemEventArgs args)
        {
            try { timer.Change(400, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            watcher.Dispose();
            timer.Dispose();
        }
    }
}
