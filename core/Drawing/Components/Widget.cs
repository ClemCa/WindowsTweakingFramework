namespace WindowsTweakingFramework.Rendering;

/// <summary>
/// Host-side state for one taskbar item. Schedule Render on Invalidated, and on resize.
/// All operations, including signal writes, belong on the owning screen's thread.
/// </summary>
internal sealed partial class Widget : IDisposable
{
    private readonly UiNode root;
    private readonly Func<string, float, Typeface, Size> measureText;
    private Orientation currentOrientation;
    private readonly Dictionary<UiNode, State> nodes = [];
    private DrawChain? itemChain;
    private bool rendering, notifying, disposed;
    private int frame;
    private List<DrawBatch>? retained;
    private bool layoutDirty = true;
    private readonly List<(State Button, DrawChain Chain, List<DrawBatch> Output, int Index)> buttons = [];

    public Widget(Func<WidgetLayout, UiNode> build, Func<string, float, Size> measureText)
        : this(build, (text, size, _) => measureText(text, size)) { }

    public Widget(Func<WidgetLayout, UiNode> build, Func<string, float, Typeface, Size> measureText)
        : this(new WidgetLayout(), layout =>
        {
            var widget = (WidgetLayout)layout;
            widget.ClearRequests();
            return build(widget);
        }, measureText) { }

    public static Widget ForIcon(Func<Layout, UiNode> build, Func<string, float, Size> measureText) =>
        ForIcon(build, (text, size, _) => measureText(text, size));

    public static Widget ForIcon(Func<Layout, UiNode> build, Func<string, float, Typeface, Size> measureText) =>
        new(new Layout(), build, measureText);

    internal Widget(Layout layout, Func<Layout, UiNode> build, Func<string, float, Typeface, Size> measureText)
    {
        root = UI.Box(build);
        nodes.Add(root, new State(root, Invalidate, layout));
        this.measureText = measureText;
    }

    public WidgetSizeRequest RequestedSize { get; private set; }

    // Measure without drawing a provisional frame or invoking canvas callbacks.
    internal PixelSize MeasureNatural(DrawChain available)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (rendering || notifying) throw new InvalidOperationException("Recursive measurement is unsupported.");
        rendering = true;
        try
        {
            itemChain = available;
            currentOrientation = Orientation.Horizontal;
            layoutDirty = true;
            frame++;
            if (root.W() != UI.Auto) root.Size(UI.Auto);
            return Measure(root, available.GetSize())!.Desired;
        }
        finally { rendering = false; }
    }
    /// <summary>Queue a container layout pass after this render. Do not render recursively.</summary>
    public event Action<WidgetSizeRequest>? SizeRequested;

    public bool NeedsRender { get; private set; } = true;
    public event Action? Invalidated;

    private void Invalidate()
    {
        layoutDirty = true;
        InvalidatePaint();
    }

    private void InvalidatePaint()
    {
        if (rendering || NeedsRender || disposed) return;
        NeedsRender = true;
        Invalidated?.Invoke();
    }

    public IReadOnlyList<DrawBatch> Render(IItem item) =>
        Render(item.Chain, item.Region.Bar.Orientation);

    public IReadOnlyList<DrawBatch> Render(DrawChain allocation,
        Orientation orientation = Orientation.Horizontal)
        => RenderCore(allocation, orientation, false);

    // Only the window may reuse a mutable recording. Public Render results remain snapshots.
    private SettingsContrast? contrast;
    internal List<DrawBatch> Record(DrawChain allocation, Orientation orientation, SettingsContrast? colors = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (contrast != colors) { contrast = colors; layoutDirty = true; }
        if (retained == null || layoutDirty || orientation != currentOrientation || allocation != itemChain)
            return RenderCore(allocation, orientation, true);
        if (!NeedsRender) return retained;
        foreach (var (button, chain, output, index) in buttons)
            if (button.InkDirty) output[index] = ButtonBackground(button, chain);
        NeedsRender = false;
        return retained;
    }

    private List<DrawBatch> RenderCore(DrawChain allocation, Orientation orientation, bool retain)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (rendering || notifying) throw new InvalidOperationException("Recursive rendering is unsupported.");
        ArgumentNullException.ThrowIfNull(allocation);
        if (allocation.Monitor.Worker is { } worker && !worker.CheckAccess())
            throw new InvalidOperationException("Render on the owning screen thread.");
        itemChain = allocation;
        currentOrientation = orientation;
        rendering = true;
        frame++;
        targets.Clear();
        listeners.Clear();
        buttons.Clear();
        var output = retained ?? [];
        output.Clear();
        retained = retain ? output : null;
        layoutDirty = true;
        WidgetSizeRequest request = default;
        try
        {
            var state = Measure(root, allocation.GetSize())!;
            Arrange(state, allocation, orientation, output);
            if (state.Layout is WidgetLayout layout)
            {
                var (width, height) = state.Read(layout.ReadRequests);
                request = new(width?.ToSize(width == UI.Auto ? state.Intrinsic(false) : 0),
                              height?.ToSize(height == UI.Auto ? state.Intrinsic(true) : 0));
            }
            foreach (var (node, stale) in nodes.Where(pair => pair.Value.Frame != frame).ToArray())
            {
                stale.Dispose();
                nodes.Remove(node);
            }
            NeedsRender = false;
            layoutDirty = false;
        }
        finally { rendering = false; }

        RefreshPointer();

        if (request != RequestedSize)
        {
            RequestedSize = request;
            notifying = true;
            try { SizeRequested?.Invoke(request); }
            finally { notifying = false; }
        }
        return output;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { ResetPointer(); }
        finally
        {
            foreach (var state in nodes.Values) state.Dispose();
            nodes.Clear();
            retained = null;
            buttons.Clear();
            targets.Clear();
            listeners.Clear();
            active.Clear();
            Invalidated = null;
            SizeRequested = null;
        }
    }

    private sealed partial class State(UiNode node, Action invalidate, Layout? layout = null) : IDisposable
    {
        private readonly Dictionary<Delegate, Binding> bindings = [];
        internal readonly UiNode Node = node;
        internal readonly Layout Layout = layout ?? new();
        internal readonly List<State> Children = [];
        internal GridLayout? Grid;
        internal int Frame;
        internal Length Width, Height;
        internal PixelSize Desired;
        internal PixelSize Natural;
        internal readonly Signal<DrawChain?> Chain = new(null);
        internal string Content = "";
        internal float Font;
        internal Typeface Face = Typeface.Default;
        internal Alignment ContentAlignment => Node.ContentPlacement is { } get ? Read(get) : default;
        internal Alignment AlignWithin(State parent) => Node.Placement is { } get ? Read(get) : parent.ContentAlignment;
        internal Paint Ink => Node.Ramp is { } get ? (Paint)Read(get) : Read(Node.Tint);

        // Auto measures content independently of the current allocation. Counting a Fill
        // child as the full allocation plus its siblings would grow the request every pass.
        internal float Intrinsic(bool vertical)
        {
            var size = (vertical ? Height : Width).ToSize(0);
            if (size.Unit == SizeUnit.Pixels && (vertical ? Height : Width) != UI.Auto)
                return size.Value;

            float padding = 2 * Node.Inset;
            if (Grid != null)
                return padding + MeasureIntrinsicTracks(this, vertical);
            if (Node.Kind is Kind.Text or Kind.Icon or Kind.Progress || Node.MeasureContent != null)
                return padding + (vertical ? Natural.Height : Natural.Width);

            bool stack = vertical ? Node.Kind == Kind.Column : Node.Kind == Kind.Row;
            float extent = stack ? Math.Max(0, Children.Count - 1) * Node.Spacing : 0;
            foreach (var child in Children)
            {
                float span = child.Intrinsic(vertical);
                extent = stack ? extent + span : Math.Max(extent, span);
            }
            return padding + extent;
        }

        internal T Read<T>(Func<T> get)
        {
            if (!bindings.TryGetValue(get, out var binding))
                bindings.Add(get, binding = new Binding(invalidate));
            return binding.Read(get);
        }

        private CancellationTokenSource? lifetime;
        private Signal<UiNode?>? loaded;

        internal UiNode Build()
        {
            if (Node.Load is { } load && lifetime == null)
            {
                lifetime = new();
                loaded = new(null);
                _ = LoadAsync(load, lifetime.Token);
            }
            return loaded?.Value ?? Node.Build!(Layout);
        }

        private async Task LoadAsync(Func<CancellationToken, Task<UiNode>> load, CancellationToken token)
        {
            try
            {
                var result = await load(token);
                if (!token.IsCancellationRequested) loaded!.Value = result;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e) { System.Diagnostics.Trace.TraceError("OnDemand: {0}", e); }
        }

        public void Dispose()
        {
            lifetime?.Cancel();
            lifetime?.Dispose();
            ButtonInk?.Dispose();
            foreach (var binding in bindings.Values) binding.Dispose();
        }
    }

    private static float Resolve(Length length, float available, float natural) =>
        Math.Min(available, length.ToSize(natural).Resolve(available));

    // Measure content first, then resolve tracks, then arrange children
    private State? Measure(UiNode node, PixelSize available)
    {
        if (!nodes.TryGetValue(node, out var s))
            nodes.Add(node, s = new State(node, Invalidate));
        if (s.Frame == frame)
            throw new InvalidOperationException("Each position needs its own UiNode instance.");
        s.Frame = frame;
        s.Children.Clear();
        var children = node.Children;
        if (node.Branch is { } branch)
        {
            if (s.Read(branch) is not { } child) return null;
            // Show has no intrinsic size
            if (node.Events == null && node.Inset == 0 && node.Placement == null && node.ContentPlacement == null &&
                node.Effect == null && s.Read(node.W) == UI.Auto && s.Read(node.H) == UI.Auto)
                return Measure(child, available);
            children = [child];
        }

        s.Width = s.Read(node.W);
        s.Height = s.Read(node.H);
        float padding = node.Inset * 2;
        var inner = new PixelSize(
            Math.Max(0, Resolve(s.Width, available.Width, available.Width) - padding),
            Math.Max(0, Resolve(s.Height, available.Height, available.Height) - padding));

        var natural = node.Kind switch
        {
            Kind.Text => MeasureText(s),
            Kind.Icon => IconSize,
            Kind.Progress => ProgressBarSize,
            Kind.Grid => MeasureGrid(s, inner),
            Kind.Box when s.Width == UI.Auto || s.Height == UI.Auto => MeasureBox(s, inner),
            Kind.Canvas when node.MeasureContent != null => s.Read(node.MeasureContent),
            Kind.Box or Kind.Canvas => inner,
            _ => MeasureStack(s, children, inner)
        };
        s.Natural = natural;
        s.Desired = new(Resolve(s.Width, available.Width, natural.Width + padding),
                        Resolve(s.Height, available.Height, natural.Height + padding));
        return s;
    }

    private void Arrange(State s, DrawChain chain, Orientation orientation, List<DrawBatch> output)
    {
        var parent = arranging;
        s.Parent = parent;
        s.HitBounds = chain.Clip;
        s.First = targets.Count;
        targets.Add(s);
        if (s.Node.Events != null) listeners.Add(s);
        arranging = s;
        try { ArrangeWithEffect(s, chain, orientation, output); }
        finally
        {
            s.End = targets.Count;
            arranging = parent;
        }
    }

    private void ArrangeWithEffect(State s, DrawChain chain, Orientation orientation, List<DrawBatch> output)
    {
        var node = s.Node;
        if (contrast == null && node.Effect is { } effect && s.Read(effect) is { } shadow)
        {
            List<DrawBatch> group = [];
            ArrangeContent(s, chain, orientation, group);
            if (group.Count > 0)
                output.Add(new(chain.Bounds, []) { Shadow = shadow, Group = group,
                    Clip = (chain.Parent?.Clip ?? chain.Clip).Intersect(itemChain!.Clip) });
            return;
        }
        ArrangeContent(s, chain, orientation, output);
    }

    private void ArrangeContent(State s, DrawChain chain, Orientation orientation, List<DrawBatch> output)
    {
        var node = s.Node;
        if (node.Kind == Kind.Button) DrawButton(s, chain, output);
        float p = node.Inset;
        if (p > 0) chain = chain.Child(new(p, p, Math.Max(0, chain.Bounds.Width - 2 * p),
            Math.Max(0, chain.Bounds.Height - 2 * p)));
        if (node.Kind != Kind.Box && (chain.Bounds.Width == 0 || chain.Bounds.Height == 0)) return;
        switch (node.Kind)
        {
            case Kind.Box: ArrangeBox(s, chain, orientation, output); break;
            case Kind.Grid: ArrangeGrid(s, chain, orientation, output); break;
            case Kind.Canvas: output.Add(s.DrawCanvas(chain)); break;
            case Kind.Icon: output.Add(DrawIcon(s, chain)); break;
            case Kind.Text: output.Add(DrawText(s, chain)); break;
            case Kind.Progress: output.Add(DrawProgressBar(s, chain)); break;
            default: ArrangeStack(s, chain, orientation, output); break;
        }
    }
}
