namespace WindowsTweakingFramework;

/// <summary>
/// A null axis is container-controlled. Auto is reported as measured pixels;
/// percentage and weight requests are resolved by the container alongside siblings.
/// </summary>
public readonly record struct WidgetSizeRequest(SizeValue? Width, SizeValue? Height);

/// <summary>Only the widget root can request space from its container.</summary>
public sealed class WidgetLayout : Layout
{
    private readonly Signal<Func<Length>?> width = new(null);
    private readonly Signal<Func<Length>?> height = new(null);

    internal WidgetLayout() { }
    private readonly Action<bool, Func<Length>?>? write;
    internal WidgetLayout(WidgetLayout source, Action<bool, Func<Length>?> write) : base(source) =>
        (width, height, this.write) = (source.width, source.height, write);

    internal void Set(bool horizontal, Func<Length>? request)
    {
        if (write != null) write(horizontal, request);
        else (horizontal ? width : height).Value = request;
    }

    public Length? RequestedWidth => width.Value?.Invoke();
    public Length? RequestedHeight => height.Value?.Invoke();

    public void RequestWidth(Length value) => RequestWidth(() => value);
    public void RequestHeight(Length value) => RequestHeight(() => value);
    public void RequestWidth(Func<Length> get) => Set(true, get);
    public void RequestHeight(Func<Length> get) => Set(false, get);

    public void RequestSize(Length width, Length height)
    {
        RequestWidth(width);
        RequestHeight(height);
    }

    public void ClearRequests()
    {
        Set(true, null);
        Set(false, null);
    }

    internal (Length? Width, Length? Height) ReadRequests() => (RequestedWidth, RequestedHeight);
}
