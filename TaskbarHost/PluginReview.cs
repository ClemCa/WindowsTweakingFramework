// Build one confirmation even if both keys changed. Renewing a certificate
// with the same public key does not count as a key change.
internal sealed record PluginReview(string Heading, string Identity, string Details, string Accept)
{
    internal static PluginReview? For(InstalledPlugin? current, InstalledPlugin next, bool marketplace)
    {
        string identity = $"{next.Id}   •   {(next.Desktop ? "Desktop" : "Display")}   •   " +
            (current == null ? next.Version : $"{current.Version} → {next.Version}");
        List<string> changes = [];
        if (current is { LocalApproval: true })
            return new($"Replace local {current.Name}?", identity,
                $"Local: {current.Id} (unsigned)\nVerified release: {next.Id}\n" +
                "The local copy will be removed after the replacement starts.", "Replace");
        bool author = current != null && current.AuthorKey != next.AuthorKey;
        bool plugin = current != null && current.PluginKey != next.PluginKey;
        if (author) Change("Author", current!.AuthorKey, next.AuthorKey);
        if (plugin) Change("Plugin", current!.PluginKey, next.PluginKey);
        bool older = current != null && Version.Parse(next.Version) < Version.Parse(current.Version);
        bool replaced = current != null && next.Version == current.Version &&
            current.PayloadHash != next.PayloadHash;
        if (older) changes.Add("This version is older than the installed version.");
        if (replaced) changes.Add("The contents changed without a version change.");
        if (changes.Count > 0)
        {
            string heading = (author, plugin) switch
            {
                (true, true) => "Author and plugin signing keys changed",
                (true, false) => "Author signing key changed",
                (false, true) => "Plugin signing key changed",
                _ => older ? "Install an older version?" : "Release contents changed"
            };
            return new(heading, identity, string.Join('\n', changes), "Accept and continue");
        }
        if (!marketplace) return null;
        string verb = current == null ? "Install" : "Update";
        return new($"{verb} {next.Name}?", identity,
            $"Verified author: {next.Id.Split('.')[0]}\n" +
            (next.Desktop ? "Desktop access requires your separate approval." :
                "Runs once per display at low integrity."), verb);

        void Change(string label, string from, string to)
        {
            changes.Add($"{label} key  ·  SHA-512 fingerprint");
            changes.Add($"Previous   {from[..32]}…");
            changes.Add($"New          {to[..32]}…");
        }
    }

    internal bool Show(CancellationToken token) => new HostDialog(Heading, Identity, "Cancel", Accept)
    {
        Details = Details, DetailsHeading = "Review this installation"
    }.Show(token);
}
