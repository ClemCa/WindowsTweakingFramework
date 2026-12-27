using System.Runtime.InteropServices;

namespace WindowsTweakingFramework.Rendering;

// UIAutomationCore's provider ABI. Keep the plugin assembly independent of WPF.
[ComImport, Guid("d6dd68d1-86fd-4332-8666-9abedea2d24c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IRawProvider
{
    int ProviderOptions { get; }
    [return: MarshalAs(UnmanagedType.IUnknown)] object? GetPatternProvider(int pattern);
    [return: MarshalAs(UnmanagedType.Struct)] object? GetPropertyValue(int property);
    IRawProvider? HostRawElementProvider { get; }
}

[ComImport, Guid("f7063da8-8359-439c-9297-bbc5299a7d87"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFragment
{
    IFragment? Navigate(int direction);
    [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[]? GetRuntimeId();
    AutomationRect BoundingRectangle { get; }
    [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_UNKNOWN)] IRawProvider[]? GetEmbeddedFragmentRoots();
    void SetFocus();
    IFragmentRoot FragmentRoot { get; }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct AutomationRect(double X, double Y, double Width, double Height);

[ComImport, Guid("620ce2a5-ab8f-40a9-86cb-de3c75599b58"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFragmentRoot
{
    IFragment? ElementProviderFromPoint(double x, double y);
    IFragment? GetFocus();
}

[ComImport, Guid("54fcb24b-e18e-47a2-b4d3-eccbe77599a2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IInvokeProvider { void Invoke(); }

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal class AutomationElement : IRawProvider, IFragment, IInvokeProvider
{
    internal readonly record struct Info(int Id, string Name, AutomationRect Bounds, bool Actionable, bool Focused);
    private readonly SettingsAutomation? parent;
    internal readonly Info initial;
    internal Info Data => parent?.Current(initial.Id) ?? initial;
    internal int Id => initial.Id;
    internal AutomationElement(SettingsAutomation? parent, Info data) => (this.parent, initial) = (parent, data);
    public int ProviderOptions => 2; // ServerSideProvider
    public object? GetPatternProvider(int pattern) => pattern == 10000 && Data.Actionable ? this : null;
    public object? GetPropertyValue(int property) => property switch
    {
        30003 => parent == null ? 50032 : Data.Actionable ? 50000 : 50020, // Window, Button, Text
        30005 => Data.Name,
        30008 => parent?.Current(Id)?.Focused ?? false,
        30009 => Data.Actionable,
        30010 or 30016 or 30017 => true,
        _ => null
    };
    public virtual IRawProvider? HostRawElementProvider => null;
    public virtual IFragment? Navigate(int direction) => direction switch
    {
        0 => parent,
        1 or 2 => parent?.Sibling(Data.Id, direction == 1 ? 1 : -1),
        _ => null
    };
    public int[]? GetRuntimeId() => parent == null ? null : [3, Data.Id];
    public virtual AutomationRect BoundingRectangle => Data.Bounds;
    public IRawProvider[]? GetEmbeddedFragmentRoots() => null;
    public void SetFocus() => parent?.Dispatch(Data.Id, false);
    public IFragmentRoot FragmentRoot => parent ?? (SettingsAutomation)this;
    public void Invoke() => parent?.Dispatch(Data.Id, true);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class SettingsAutomation(nint hwnd, AutomationRect bounds, Action<int, bool> dispatch,
    string title = "Settings")
    : AutomationElement(null, new(0, title, bounds, false, false)), IFragmentRoot
{
    // A window can move between negative and positive desktop coordinates while a UIA client reads it.
    private sealed record Frame(AutomationRect Bounds);
    private volatile Frame frame = new(bounds);
    public override AutomationRect BoundingRectangle => frame.Bounds;
    internal void SetBounds(AutomationRect rect)
    {
        if (rect != frame.Bounds) frame = new(rect);
    }
    [DllImport("UIAutomationCore")] private static extern nint UiaReturnRawElementProvider(nint hwnd, nuint w, nint l, IRawProvider provider);
    [DllImport("UIAutomationCore")] private static extern int UiaHostProviderFromHwnd(nint hwnd, out IRawProvider host);
    [DllImport("UIAutomationCore")] private static extern int UiaRaiseAutomationEvent(IRawProvider provider, int eventId);
    [DllImport("UIAutomationCore")] private static extern int UiaRaiseStructureChangedEvent(IRawProvider provider, int change, int[] ids, int count);
    [DllImport("UIAutomationCore")] private static extern int UiaNodeFromHandle(nint hwnd, out nint node);
    [DllImport("UIAutomationCore")] private static extern int UiaGetRuntimeId(nint node,
        [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] out int[] id);
    [DllImport("UIAutomationCore")] private static extern bool UiaNodeRelease(nint node);
    private int[]? runtimeId;
    [DllImport("UIAutomationCore")] private static extern int UiaRaiseAutomationPropertyChangedEvent(
        IRawProvider provider, int property, [MarshalAs(UnmanagedType.Struct)] object before,
        [MarshalAs(UnmanagedType.Struct)] object after);
    [DllImport("UIAutomationCore")] private static extern int UiaDisconnectProvider(IRawProvider provider);
    private volatile AutomationElement[] children = [];
    private volatile Action<int, bool>? send = dispatch;
    private bool connected;

    internal nint Connect(nuint w, nint l)
    {
        connected = true;
        return UiaReturnRawElementProvider(hwnd, w, l, this);
    }

    internal void Update(List<Info> elements)
    {
        var old = children;
        var previous = Array.Find(old, c => c.initial.Focused);
        children = elements.Select(info => new AutomationElement(this, info)).ToArray();
        if (!connected) return;
        if (!old.Select(c => c.Id).SequenceEqual(children.Select(c => c.Id)))
        {
            // The HWND host supplies our root ID. Managed clients require it even for bulk invalidation.
            if (runtimeId == null && UiaNodeFromHandle(hwnd, out var node) >= 0 && node != 0)
            {
                try { if (UiaGetRuntimeId(node, out var id) >= 0) runtimeId = id; }
                finally { UiaNodeRelease(node); }
            }
            if (runtimeId is { Length: > 0 })
                UiaRaiseStructureChangedEvent(this, 2, runtimeId, runtimeId.Length); // ChildrenInvalidated
        }
        else
            for (int i = 0; i < old.Length; i++)
                if (old[i].initial.Name != children[i].initial.Name)
                    UiaRaiseAutomationPropertyChangedEvent(children[i], 30005, old[i].initial.Name, children[i].initial.Name);
        if (GetFocus() is AutomationElement next && next.Id != previous?.Id)
            UiaRaiseAutomationEvent(next, 20005);
    }

    internal void Disconnect()
    {
        send = null;
        children = [];
        if (connected) UiaDisconnectProvider(this);
    }

    internal void Dispatch(int id, bool invoke) => send?.Invoke(id, invoke);
    internal Info? Current(int id)
    {
        foreach (var child in children)
            if (child.Id == id) return child.initial;
        return null;
    }
    public override IRawProvider? HostRawElementProvider =>
        UiaHostProviderFromHwnd(hwnd, out var host) >= 0 ? host : null;
    public override IFragment? Navigate(int direction) => direction switch
    {
        3 => children.FirstOrDefault(),
        4 => children.LastOrDefault(),
        _ => null
    };
    internal IFragment? Sibling(int id, int step)
    {
        var snapshot = children;
        int index = Array.FindIndex(snapshot, c => c.Id == id);
        return index < 0 ? null : snapshot.ElementAtOrDefault(index + step);
    }
    public IFragment? GetFocus() => children.FirstOrDefault(c => c.initial.Focused);
    public IFragment? ElementProviderFromPoint(double x, double y) => children.FirstOrDefault(c =>
    {
        var b = c.initial.Bounds;
        return x >= b.X && x < b.X + b.Width && y >= b.Y && y < b.Y + b.Height;
    }) ?? this;
}
