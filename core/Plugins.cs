namespace WindowsTaskbarFramework.Core;

public interface IPlugin : IDisposable
{
    string Id { get; }

    event Action OnEnabled;
    event Action OnDisabled;

    void Initialize();
    void Initialize(PluginContext context) => Initialize();
}

public abstract class PluginBase : IPlugin
{
    public abstract string Id { get; }

    public event Action OnEnabled = delegate { };
    public event Action OnDisabled = delegate { };

    public virtual void Initialize() {}

    public virtual void Initialize(PluginContext context) => Initialize();

    protected void Enable()
    {
        OnEnabled?.Invoke();
    }

    protected void Disable()
    {
        OnDisabled?.Invoke();
    }

    public virtual void OnTick()
    {
    }

    public virtual void Dispose()
    {
        Disable();
    }
}
