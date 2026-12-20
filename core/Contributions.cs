namespace WindowsTaskbarFramework.Core;

internal sealed partial class PluginContext
{
    /// <summary>Declare a screen-local extension point. Only its owner gets the reader.</summary>
    public Contributions<T> ContributionType<T>(string id) where T : class =>
        screen.Contributions.Register<T>(this, id);

    /// <summary>Publish an implementation, even if its consumer has not loaded yet.</summary>
    public IDisposable Contribute<T>(string id, T implementation) where T : class =>
        screen.Contributions.Add(this, id, implementation);
}

public sealed partial class ScreenThread
{
    internal ContributionRegistry Contributions { get; } = new();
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
    private readonly PluginContext owner;
    private T? value;
    internal Contribution(PluginContext owner, T implementation) => (this.owner, value) = (owner, implementation);
    public string OwnerId => owner.Id;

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

    private readonly Dictionary<string, (PluginContext Owner, Type Contract)> types = [];
    private readonly List<(PluginContext Owner, string Id, Type Contract, object Entry, IDisposable Handle)> entries = [];
    internal event Action? Changed;

    internal static void VerifyThread(PluginContext owner)
    {
        if (!owner.Screen.CheckAccess()) throw new InvalidOperationException("Use the owning screen thread.");
    }

    private void Check<T>(PluginContext owner, string id)
    {
        VerifyThread(owner);
        owner.Stopping.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if ((types.TryGetValue(id, out var type) && type.Contract != typeof(T)) ||
            entries.Any(e => e.Id == id && e.Contract != typeof(T)))
            throw new InvalidOperationException($"Incompatible contribution contract for '{id}'.");
    }

    internal Contributions<T> Register<T>(PluginContext owner, string id) where T : class
    {
        Check<T>(owner, id);
        types.Add(id, (owner, typeof(T)));
        return new(() =>
        {
            VerifyThread(owner);
            owner.Stopping.ThrowIfCancellationRequested();
            return entries.Where(e => e.Id == id).Select(e => (Contribution<T>)e.Entry).ToArray();
        });
    }

    internal IDisposable Add<T>(PluginContext owner, string id, T value) where T : class
    {
        Check<T>(owner, id);
        ArgumentNullException.ThrowIfNull(value);
        var entry = new Contribution<T>(owner, value);
        var handle = new Registration(entry.Withdraw);
        entries.Add((owner, id, typeof(T), entry, handle));
        Changed?.Invoke();
        return handle;
    }

    internal void Remove(object entry)
    {
        entries.RemoveAll(e => e.Entry == entry);
        Changed?.Invoke();
    }

    internal void Remove(PluginContext owner)
    {
        foreach (var e in entries.Where(e => e.Owner == owner).ToArray()) e.Handle.Dispose();
        foreach (var key in types.Where(t => t.Value.Owner == owner).Select(t => t.Key).ToArray())
            types.Remove(key);
    }
}
