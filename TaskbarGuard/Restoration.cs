internal sealed class Restoration
{
    private readonly HashSet<(nint Window, uint Process)> hidden = [];
    private bool changed;

    internal void Remember(nint window, uint process) => hidden.Add((window, process));

    internal uint? EnableAutoHide(uint state)
    {
        if ((state & 1) != 0) return null;
        changed = true;
        return state | 1;
    }

    internal void Restore(Func<uint> read, Action<uint> write, Func<nint, uint?> identify, Action<nint> show)
    {
        if (changed) write(read() & ~1u);
        foreach (var (window, process) in hidden)
            if (identify(window) == process) show(window);
    }
}
