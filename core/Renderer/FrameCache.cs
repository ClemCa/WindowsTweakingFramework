namespace WindowsTaskbarFramework.Core.Renderer;

/// <summary>Keep only resources used in the latest frame. Reuse both dictionaries.</summary>
internal sealed class FrameCache<TKey, TValue> : IDisposable
    where TKey : notnull where TValue : class, IDisposable
{
    private Dictionary<TKey, TValue> previous = [];
    private Dictionary<TKey, TValue> current = [];

    public TValue? Find(TKey key)
    {
        if (current.TryGetValue(key, out var value)) return value;
        return previous.Remove(key, out value) ? Add(key, value) : null;
    }

    public TValue Add(TKey key, TValue value) => current[key] = value;

    public void EndFrame()
    {
        foreach (var value in previous.Values) value.Dispose();
        previous.Clear();
        (previous, current) = (current, previous);
    }

    public void Dispose()
    {
        EndFrame();
        EndFrame();
    }
}
