namespace WindowsTweakingFramework;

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

public sealed class Contribution<T> where T : class
{
    private readonly Plugin caller;
    private readonly WeakReference<Contribution<T>>? source;
    private readonly Desktop.CallbackScope scope;
    private T? value;
    internal Contribution(Plugin owner, T implementation) =>
        (caller, Owner, value, scope) = (owner, owner.Metadata, implementation, owner.CaptureScope());
    internal Contribution(Contribution<T> source, Plugin consumer) =>
        (this.source, Owner, caller, scope) = (new(source), source.Owner, consumer, consumer.CaptureScope());
    public PluginMetadata Owner { get; }

    public bool TryInvoke(Action<T> action) => Invoke(action, provider: false);
    internal bool InvokeProvider(Action<T> action) => Invoke(action, provider: true);

    private bool Invoke(Action<T> action, bool provider)
    {
        ArgumentNullException.ThrowIfNull(action);
        ContributionRegistry.VerifyThread(caller);
        if (!source!.TryGetTarget(out var entry) || entry.value is not { } implementation ||
            entry.caller.Stopping.IsCancellationRequested || caller.Stopping.IsCancellationRequested ||
            entry.scope.Closed || scope.Closed) return false;
        var responsible = provider ? entry : this;
        using var restore = responsible.scope.Enter();
        try { action(implementation); return true; }
        catch (Exception e) when (caller.Screen.ReportFailure != null)
        {
            caller.Screen.ReportFailure(responsible.caller.Id, e);
            return false;
        }
    }

    internal void Withdraw()
    {
        ContributionRegistry.VerifyThread(caller);
        if (value == null) return;
        value = null;
        caller.Screen.Contributions.Remove(this);
    }
}

internal sealed class ContributionRegistry
{
    private sealed class Registration(Action withdraw, HashSet<Action> cleanup) : IDisposable
    {
        public void Dispose()
        {
            withdraw();
            cleanup.Remove(Dispose);
        }
    }

    private readonly List<(Desktop.CallbackScope Scope, string Id, Type Contract)> types = [];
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
        var scope = owner.CaptureScope();
        var type = (scope, id, typeof(T));
        if (!types.Contains(type))
        {
            types.Add(type);
            scope.Cleanup.Add(() => types.Remove(type));
        }
        return new(() =>
        {
            VerifyThread(owner);
            owner.Stopping.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(scope.Closed, typeof(Contributions<T>));
            return entries.Where(e => e.Id == id).Select(e => new Contribution<T>((Contribution<T>)e.Entry, owner)).ToArray();
        });
    }

    internal IDisposable Add<T>(Plugin owner, string id, T value) where T : class
    {
        Check<T>(owner, id);
        ArgumentNullException.ThrowIfNull(value);
        var entry = new Contribution<T>(owner, value);
        var cleanup = owner.CurrentCleanup;
        var handle = new Registration(entry.Withdraw, cleanup);
        cleanup.Add(handle.Dispose);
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
    }
}
