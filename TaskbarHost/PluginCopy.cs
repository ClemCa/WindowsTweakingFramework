internal static class PluginCopy
{
    // Runs only in the restricted runtime. Each registration gets an independent
    // directory so replacing a plugin never mutates a live dependency graph.
    internal static string Create(string folder, string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
            !(path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
              path.EndsWith(".taskbar.json", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Expected an absolute local DLL or .taskbar.json path.");
        if (!File.Exists(path)) throw new FileNotFoundException("Plugin not found.", path);
        string source = Path.GetDirectoryName(path)!;
        if (Path.GetPathRoot(source) == source ||
            folder.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a dedicated plugin folder outside the settings directory.");
        string copy = Path.Combine(folder, Path.GetFileName(path));
        Directory.CreateDirectory(folder);
        try
        {
            int count = 0;
            long bytes = 0;
            foreach (var file in new DirectoryInfo(source).EnumerateFiles("*", new EnumerationOptions
                     { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
            {
                if (++count > 10000 || (bytes += file.Length) > 512L * 1024 * 1024)
                    throw new IOException("Use a plugin folder with at most 10,000 files and 512 MiB.");
                string destination = Path.Combine(folder, Path.GetRelativePath(source, file.FullName));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                file.CopyTo(destination);
            }
            if (!File.Exists(copy)) throw new IOException("Plugin entry cannot be a symbolic link.");
            return copy;
        }
        catch { Discard(copy); throw; }
    }

    internal static void Discard(string copy)
    {
        try { Directory.Delete(Path.GetDirectoryName(copy)!, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Program.Log("plugins", e.Message); }
    }
}
