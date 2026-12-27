namespace WindowsTweakingFramework.Rendering;

// Explorer owns registration and accepted positions; both are invalid after restart.
internal sealed class AppBarRegistration<T> where T : struct
{
    private bool registered;
    private T? accepted;

    internal void Ensure(Func<bool> register)
    {
        if (registered) return;
        if (!register()) throw new InvalidOperationException("Explorer rejected the appbar registration.");
        registered = true;
    }

    internal void Place(T requested, Func<T> place)
    {
        if (EqualityComparer<T?>.Default.Equals(accepted, requested)) return;
        accepted = place();
    }

    internal void ExplorerRestarted()
    {
        registered = false;
        accepted = null;
    }

    internal void Remove(Action remove)
    {
        if (!registered) return;
        registered = false;
        accepted = null;
        remove();
    }
}
