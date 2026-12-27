namespace WindowsTweakingFramework;

public interface IReadOnlySignal<out T>
{
    T Value { get; }
}

public sealed class Signal<T>(T initial) : IReadOnlySignal<T>
{
    private T value = initial;
    private readonly int thread = Environment.CurrentManagedThreadId;
    private void Verify()
    {
        if (Environment.CurrentManagedThreadId != thread)
            throw new InvalidOperationException("Use the thread that created the signal.");
    }
    private readonly Dependency dependency = new();
    internal Action<T>? Edited { get; set; }
    internal void Restore(T saved) => Set(saved, false);

    private void Set(T next, bool edit)
    {
        Verify();
        bool changed = !EqualityComparer<T>.Default.Equals(value, next);
        if (!changed && Edited == null) return;
        value = next;
        if (edit) Edited?.Invoke(next);
        if (changed) dependency.Notify();
    }

    public T Value
    {
        get
        {
            Verify();
            Dependency.Read(dependency);
            return value;
        }
        set => Set(value, true);
    }
}

internal sealed class Dependency
{
    [ThreadStatic] internal static HashSet<Dependency>? Collecting;
    internal static void Read(Dependency source) => Collecting?.Add(source);
    internal event Action? Changed;
    internal long Version { get; private set; }
    internal void Notify()
    {
        Version++;
        Changed?.Invoke();
    }
}

// Each getter tracks its own reads, including changes of branch on the next evaluation
internal sealed class Binding(Action invalidate) : IDisposable
{
    private readonly HashSet<Dependency> sources = [];
    private object? cached;
    private bool dirty = true;

    internal T Read<T>(Func<T> evaluate)
    {
        if (!dirty) return (T)cached!;
        Dispose();
        var previous = Dependency.Collecting;
        Dependency.Collecting = sources;
        try
        {
            var result = evaluate();
            cached = result;
            dirty = false;
            return result;
        }
        finally
        {
            Dependency.Collecting = previous;
            foreach (var source in sources) source.Changed += MarkDirty;
        }
    }

    private void MarkDirty()
    {
        if (dirty) return;
        dirty = true;
        invalidate();
    }

    public void Dispose()
    {
        foreach (var source in sources) source.Changed -= MarkDirty;
        sources.Clear();
    }
}
