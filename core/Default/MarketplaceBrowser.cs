namespace WindowsTweakingFramework.BuiltIn;

// Owned by one palette on its screen's synchronization context. Searching can
// be cancelled when it closes; an install belongs to the supervisor once sent.
internal sealed class MarketplaceBrowser(
    Func<string, int, CancellationToken, Task<MarketplacePage>> search,
    Func<MarketplaceItem, CancellationToken, Task> install,
    Action<MarketplaceItem> manage, Action<string?> repaint, CancellationToken stopping) : IDisposable
{
    internal const string Title = "Marketplace";
    internal const string Glyph = "\uE719";
    private CancellationTokenSource? pending;
    private string? filter;
    private int page;
    private bool closed, installing;
    private IReadOnlyList<MenuEntry> entries = [];
    internal string EmptyMessage { get; private set; } = "";
    internal bool Installing => installing;
    internal string NavigationHint { get; private set; } = "Esc to close";

    internal IReadOnlyList<MenuEntry> Filter(string text)
    {
        string query = text.Trim();
        if (!closed && filter != query)
        {
            filter = query;
            page = 1;
            if (!installing) Load(1, typing: true);
        }
        return entries;
    }

    private void Load(int number, bool typing = false, string? feedback = null)
    {
        if (closed || installing) return;
        pending?.Cancel();
        page = number;
        entries = [];
        EmptyMessage = "Searching the marketplace…";
        NavigationHint = "Esc to close";
        pending = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _ = SearchAsync(filter!, page, pending, typing, feedback);
        if (!typing) repaint(feedback);
    }

    private async Task SearchAsync(string query, int number, CancellationTokenSource request, bool typing, string? feedback)
    {
        try
        {
            // Avoid re-entering the palette's filter on a synchronous result.
            if (typing) await Task.Delay(180, request.Token);
            else await Task.Yield();
            request.Token.ThrowIfCancellationRequested();
            var result = await search(query, number, request.Token);
            if (request.IsCancellationRequested || pending != request) return;
            List<MenuEntry> rows = [];
            foreach (var item in result.Items)
                rows.Add(Listing(item, () => _ = InstallAsync(item), () => manage(item)));
            if (result.HasNext) rows.Add(new("Next page", $"{number + 1}", () => Load(number + 1), "\uE72A"));
            if (number > 1) rows.Add(new("Previous page", $"{number - 1}", () => Load(number - 1), "\uE72B"));
            entries = rows;
            EmptyMessage = query == "" ? "No compatible plugins are available." : "No matches. Try another name or author.";
            NavigationHint = $"{result.Total} {(result.Total == 1 ? "plugin" : "plugins")}   ·   Page {number}   ·   Enter to select   ·   Esc to close";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (Exception e)
        {
            if (request.IsCancellationRequested || pending != request) return;
            entries = [new("Could not load the marketplace", "Retry", () => Load(number), "\uE72C")
            {
                Subtitle = e is InvalidOperationException ? e.Message : "Check your connection and try again."
            }];
        }
        finally
        {
            if (pending == request) pending = null;
            request.Dispose();
        }
        repaint(feedback);
    }

    internal static MenuEntry Listing(MarketplaceItem item, Action select, Action manage)
    {
        string action = item.SwitchProvider ? "Switch" : item.InstalledVersion == null ? "Install" : item.SameRelease ? "Manage" :
            item.HasUpdate ? "Update" : "Review";
        var version = (item.LocalBuild || item.SwitchProvider) && item.InstalledVersion == item.Version ? $"{item.Version} · Local copy" :
            item.SameRelease ? $"{item.Version} installed" : item.InstalledVersion == null ? item.Version :
            item.InstalledVersion == item.Version ? $"{item.Version} · Different build" :
            $"{item.InstalledVersion} → {item.Version}";
        string rating = item.RatingCount == 0 ? "" : $"   ·   ★ {item.Rating:0.0} ({item.RatingCount})";
        return new(item.Name, action, item.SameRelease && !item.SwitchProvider ? manage : select, item.Desktop ? "\uEA18" : "\uE7F4")
        {
            Id = item.Id,
            Subtitle = $"{(item.Desktop ? "Desktop" : "Display")}   ·   {version}   ·   {item.Id}{rating}",
            Description = item.Description
        };
    }

    private async Task InstallAsync(MarketplaceItem item)
    {
        if (closed || installing) return;
        installing = true;
        entries = [];
        EmptyMessage = item.SwitchProvider ? $"Switching {item.Name} to Marketplace…" : $"Installing {item.Name}…";
        NavigationHint = "Review the installation in the host window.";
        repaint(null);
        string message;
        try
        {
            await install(item, stopping);
            message = item.SwitchProvider ? $"{item.Name} now uses Marketplace" : $"Installed {item.Name} {item.Version}";
        }
        catch (OperationCanceledException) { message = "Installation cancelled."; }
        catch (Exception e) { message = e.Message; }
        finally { installing = false; }
        if (!closed && !stopping.IsCancellationRequested) Load(page, feedback: message);
    }

    public void Dispose()
    {
        closed = true;
        pending?.Cancel();
    }
}
