namespace WindowsTaskbarFramework;

public abstract partial class Plugin
{
    /// <summary>Read a screen-local extension point by ID, including future contributions.</summary>
    protected Contributions<T> ContributionType<T>(string id) where T : class =>
        screen.Contributions.Register<T>(this, id);

    /// <summary>Publish an implementation, even if its consumer has not loaded yet.</summary>
    protected IDisposable Contribute<T>(string id, T implementation) where T : class =>
        screen.Contributions.Add(this, id, implementation);
}

public sealed class Contributions<T> where T : class
{
    private readonly Func<Contribution<T>[]> read;
    internal Contributions(Func<Contribution<T>[]> read) => this.read = read;
    public IReadOnlyList<Contribution<T>> Get() => read();
}

/// <summary>Guard calls against unload and attribute exceptions to the contributing plugin.</summary>
public sealed class Contribution<T> where T : class
{
    private readonly Plugin owner;
    private T? value;
    internal Contribution(Plugin owner, T implementation) => (this.owner, value) = (owner, implementation);
    public PluginMetadata Owner => owner.Metadata;

    public bool TryInvoke(Action<T> action)
    {
        ContributionRegistry.VerifyThread(owner);
        if (value == null || owner.Stopping.IsCancellationRequested) return false;
        try { action(value); return true; }
        catch (Exception e) when (owner.Screen.ReportFailure != null)
        {
            owner.Screen.ReportFailure(owner.Id, e);
            return false;
        }
    }

    internal void Withdraw()
    {
        ContributionRegistry.VerifyThread(owner);
        if (value == null) return;
        value = null;
        owner.Screen.Contributions.Remove(this);
    }
}

internal sealed class ContributionRegistry
{
    private sealed class Registration(Action withdraw) : IDisposable
    {
        public void Dispose() => withdraw();
    }

    private readonly List<(Plugin Owner, string Id, Type Contract)> types = [];
    private readonly List<(Plugin Owner, string Id, Type Contract, object Entry, IDisposable Handle)> entries = [];
    internal event Action<string>? Changed;

    internal static void VerifyThread(Plugin owner)
    {
        if (!owner.Screen.CheckAccess()) throw new InvalidOperationException("Use the owning screen thread.");
    }

    private void Check<T>(Plugin owner, string id)
    {
        VerifyThread(owner);
        owner.Stopping.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (types.Any(t => t.Id == id && t.Contract != typeof(T)) ||
            entries.Any(e => e.Id == id && e.Contract != typeof(T)))
            throw new InvalidOperationException($"Incompatible contribution contract for '{id}'.");
    }

    internal Contributions<T> Register<T>(Plugin owner, string id) where T : class
    {
        Check<T>(owner, id);
        if (!types.Contains((owner, id, typeof(T)))) types.Add((owner, id, typeof(T)));
        return new(() =>
        {
            VerifyThread(owner);
            owner.Stopping.ThrowIfCancellationRequested();
            return entries.Where(e => e.Id == id).Select(e => (Contribution<T>)e.Entry).ToArray();
        });
    }

    internal IDisposable Add<T>(Plugin owner, string id, T value) where T : class
    {
        Check<T>(owner, id);
        ArgumentNullException.ThrowIfNull(value);
        var entry = new Contribution<T>(owner, value);
        var handle = new Registration(entry.Withdraw);
        entries.Add((owner, id, typeof(T), entry, handle));
        Changed?.Invoke(id);
        return handle;
    }

    internal void Remove(object entry)
    {
        var index = entries.FindIndex(e => e.Entry == entry);
        if (index < 0) return;
        var id = entries[index].Id;
        entries.RemoveAt(index);
        Changed?.Invoke(id);
    }

    internal void Remove(Plugin owner)
    {
        foreach (var e in entries.Where(e => e.Owner == owner).ToArray()) e.Handle.Dispose();
        types.RemoveAll(t => t.Owner == owner);
    }
}
