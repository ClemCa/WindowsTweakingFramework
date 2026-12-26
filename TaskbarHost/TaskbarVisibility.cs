// All operations, including lease disposal, run on the supervisor's shell thread.
internal sealed class TaskbarVisibility(Func<ExplorerIntegration.Session, nint, IDisposable?> acquire, Action<string> report)
{
    private readonly Dictionary<nint, Hold> active = [];

    private sealed class Hold(IDisposable resource)
    {
        internal readonly IDisposable Resource = resource;
        internal int Count;
    }

    private sealed class Lease(TaskbarVisibility owner, nint monitor, Hold hold) : IDisposable
    {
        private bool released;

        public void Dispose()
        {
            if (released) return;
            released = true;
            if (--hold.Count != 0 || owner.active.GetValueOrDefault(monitor) != hold) return;
            owner.active.Remove(monitor);
            owner.Release(hold);
        }
    }

    internal IDisposable? TryKeepVisible(ExplorerIntegration.Session session, nint monitor)
    {
        if (monitor == 0) return null;
        if (!active.TryGetValue(monitor, out var hold))
        {
            IDisposable? resource;
            try { resource = acquire(session, monitor); }
            catch (Exception e) { report(e.Message); return null; }
            if (resource == null) return null;
            active.Add(monitor, hold = new(resource));
        }
        hold.Count++;
        return new Lease(this, monitor, hold);
    }

    internal void Reset()
    {
        if (active.Count == 0) return;
        var holds = active.Values.ToArray();
        active.Clear();
        foreach (var hold in holds) Release(hold);
    }

    private void Release(Hold hold)
    {
        try { hold.Resource.Dispose(); }
        catch (Exception e) { report(e.Message); }
    }
}
