using WindowsTweakingFramework.Rendering;

namespace WindowsTweakingFramework;

// State belongs to the screen. Handles carry the caller's scope through every lookup,
// including paths like item.Region.Bar.GetRegion(...).
internal sealed partial class Desktop(Action<string, Exception> report)
{
    private readonly List<Bar> bars = [];

    public IDesktop Open(Plugin owner)
    {
        var scope = new Scope(this, owner, isRoot: true);
        owner.Cleanup = scope.Dispose;
        return scope;
    }

    private static void Check(Plugin owner)
    {
        if (!owner.Screen.CheckAccess()) throw new InvalidOperationException("Use the owning screen thread.");
        owner.Stopping.ThrowIfCancellationRequested();
    }

    private static void Unique(IEnumerable<Node> siblings, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (siblings.Any(n => n.Id == id)) throw new InvalidOperationException($"Duplicate registration: {id}");
    }

    private sealed partial class Scope(Desktop desktop, Plugin caller, bool isRoot = false) : IDesktop, IDisposable
    {
        private List<Bar> LiveBars { get { Verify(); return desktop.bars; } }
        public MonitorContext Monitor => caller.Monitor;
        public IReadOnlyList<Windows.ApplicationWindow> Applications
        {
            get { Verify(); return caller.Screen.Applications; }
        }
        public nint ForegroundWindow
        {
            get { Verify(); return caller.Screen.ForegroundWindow; }
        }
        public bool TaskbarReplaced => Rendering.ExplorerTaskbar.IsReplaced;
        public event Action? Changed
        {
            add { Verify(); caller.DesktopChanged += value; }
            remove { Verify(); caller.DesktopChanged -= value; }
        }
        public IReadOnlyList<IBar> Bars => LiveBars.Select(b => new BarHandle(b, Current)).ToArray();
        public IBar? FindBar(string id)
        {
            foreach (var bar in LiveBars)
                if (bar.Id == id) return new BarHandle(bar, Current);
            return null;
        }
        public IBar GetBar(string id) => FindBar(id) ?? throw new InvalidOperationException($"Bar '{id}' not found.");
        public IBar Bar(string id, Edge edge, float thickness, string? monitorId = null)
        {
            Verify();
            Unique(desktop.bars, id);
            var bar = new Bar(desktop, Current, id, edge, thickness);
            desktop.bars.Add(bar);
            var handle = new BarHandle(bar, Current);
            handle.MonitorId = monitorId ?? caller.Monitor.Id;
            bar.Schedule();
            desktop.Created(bar);
            return handle;
        }
    }

    private abstract partial class Node(Scope creator, string id)
    {
        internal Plugin Owner => creator.Owner;
        internal readonly string Id = id;
        internal readonly Signal<int> Order = new(0);
        internal readonly Signal<bool> Visible = new(true);
        internal VisibilityRule? Filter;
        internal DrawChain? Allocation;
        internal bool Removed;
        internal abstract Bar Root { get; }
        internal abstract void Remove();
        internal virtual IEnumerable<Node> Children => [];

        internal bool Included()
        {
            if (!Visible.Value || Failed) return false;
            return Test(Owner.Monitor);
        }

        internal bool Failed;
        internal bool Test(MonitorContext monitor)
        {
            return Filter?.Evaluate(monitor) ?? true;
        }
    }

    private sealed class VisibilityRule(Scope scope, Func<MonitorContext, bool> test, Desktop desktop)
    {
        internal Func<MonitorContext, bool> Snapshot() => scope.Snapshot(this);
        internal bool Evaluate(MonitorContext monitor)
        {
            var owner = scope.Owner;
            if (scope.Closed || owner.Stopping.IsCancellationRequested) return true;
            try { return test(monitor); }
            catch (Exception e) { desktop.Report(owner.Id, e); return false; }
        }
    }

    private abstract class Handle(Node node, Scope scope) : IRegistration
    {
        protected Scope Context => scope.Current;
        protected Scope Lifetime => scope;
        protected Plugin Caller => scope.Owner;
        protected T Read<T>(Func<T> read) { Verify(); return read(); }
        public string Id => node.Id;
        public PluginMetadata Owner => node.Owner.Metadata;
        public DrawChain Chain => Read(() => node.Allocation ?? throw new InvalidOperationException("No current allocation."));
        protected void Verify()
        {
            scope.Verify();
            ObjectDisposedException.ThrowIf(node.Removed, this);
        }
        public int Order
        {
            get { Verify(); return node.Order.Value; }
            set { Verify(); node.Set(Context, node.Order.Value, value, static (n, v) => n.Order.Value = v); }
        }
        public bool Visible
        {
            get { Verify(); return node.Visible.Value; }
            set { Verify(); node.Set(Context, node.Visible.Value, value, static (n, v) => n.Visible.Value = v); }
        }
        public Func<MonitorContext, bool>? VisibleWhen
        {
            get
            {
                Verify();
                if (node.Filter == null) return null;
                var previous = node.Filter.Snapshot();
                return monitor =>
                {
                    Verify();
                    return previous(monitor);
                };
            }
            set
            {
                Verify();
                node.Set(Context, node.Filter, value == null ? null : new VisibilityRule(Context, value, node.Root.Desktop),
                    static (n, v) => n.Filter = v);
            }
        }
        public void Remove()
        {
            if (node.Removed) return;
            Verify();
            if (node.Owner != Caller) throw new InvalidOperationException("Only the creator can remove a registration.");
            node.Remove();
        }
    }

    private sealed class Bar : Node
    {
        private readonly Desktop desktop;
        internal BarWindow? Native;
        internal readonly TaskCompletionSource FirstShown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly KeyboardBindings Keyboard = new(bar: true);
        internal BarWindow Window => Native ?? throw new InvalidOperationException("Bar is not displayed.");
        internal bool? AutoHide;
        internal Color Background;
        internal string? ContextMenuId;
        internal Size Measure(string text, float size, Typeface font) => Window.MeasureText(text, size, font);
        internal readonly List<Region> Regions = [];
        internal override IEnumerable<Node> Children => Regions;
        internal override Bar Root => this;
        internal string MonitorId;
        internal Edge Edge;
        internal float Thickness;
        private bool scheduled, dirty = true;
        private Binding? visibility;

        internal Desktop Desktop => desktop;
        internal Bar(Desktop desktop, Scope scope, string id, Edge edge, float thickness) : base(scope, id)
        {
            this.desktop = desktop;
            MonitorId = Owner.Monitor.Id;
            Edge = edge;
            Thickness = thickness;
            Validate(edge, thickness);
            Owner.Screen.MonitorRolesChanged += Schedule;
        }

        internal static void Validate(Edge edge, float thickness)
        {
            if (!Enum.IsDefined(edge)) throw new ArgumentOutOfRangeException(nameof(edge));
            if (!float.IsFinite(thickness) || thickness <= 0) throw new ArgumentOutOfRangeException(nameof(thickness));
        }

        private void CreateWindow()
        {
            Native = new(Owner.Screen, Edge, Thickness, Order.Value, AutoHide)
                { ArrangeItems = Arrange, Background = Background, Input = Keyboard, ContextMenuId = ContextMenuId };
            Window.Failed += e => Fail(this, e);
            Window.FirstShown = () => FirstShown.TrySetResult();
            Window.ItemFailed = (widget, e) =>
            {
                var item = Regions.SelectMany(r => r.Items).First(i => i.Widget == widget);
                Fail(item, e);
                item.Failed = true;
                Schedule();
            };
            foreach (var item in Regions.SelectMany(r => r.Items))
                Native.Add(item.Widget, _ => item.Allocation);
        }

        internal void Fail(Node node, Exception e) => desktop.Report(node.Owner.Id, e);
        internal void Schedule()
        {
            if (scheduled || Removed) return;
            scheduled = true;
            Owner.Screen.PostWindowAction(Refresh);
        }

        private void Refresh()
        {
            scheduled = false;
            if (Removed || Native?.Handle == 0) return;
            dirty = true;
            visibility?.Dispose();
            visibility = new(Schedule);
            bool show = visibility.Read(() =>
            {
                bool active = MonitorId == Owner.Monitor.Id && Included();
                if (!active) Allocation = null;
                foreach (var region in Regions)
                {
                    region.Active = active && region.Included();
                    if (!region.Active) region.Allocation = null;
                    foreach (var item in region.Items)
                    {
                        item.Active = region.Active && item.Included();
                        if (!item.Active) item.Allocation = null;
                    }
                }
                return active;
            });
            if (Native == null)
            {
                if (!show || Owner.Screen.Display == null) return;
                try { CreateWindow(); }
                catch (Exception error) { Fail(this, error); return; }
            }
            Window.Order = Order.Value;
            if (show) Window.Show();
            else Window.Hide();
        }

        private void Arrange(DrawChain chain)
        {
            if (!dirty && ReferenceEquals(chain, Allocation)) return;
            dirty = false;
            Allocation = chain;
            bool vertical = Edge is Edge.Left or Edge.Right;
            DrawChain[] Split(DrawChain parent, IEnumerable<Size> sizes) =>
                vertical ? parent.Column(sizes.ToArray()) : parent.Row(sizes.ToArray());
            Size Track(SizeValue length) => vertical ? new((100, SizeUnit.Percent), length)
                : new(length, (100, SizeUnit.Percent));

            var regions = Regions.Where(r => r.Active).OrderBy(r => r.Order.Value).ToArray();
            SizeValue RegionLength(Region region)
            {
                if (region.Size != UI.Auto) return region.Size.ToSize(0);
                float length = 0;
                foreach (var item in region.Items)
                {
                    if (!item.Active) continue;
                    var request = item.Widget.RequestedSize;
                    var main = vertical ? request.Height : request.Width;
                    length += main is { Unit: SizeUnit.Pixels } pixels ? pixels.Value : Thickness;
                }
                return length;
            }
            var slots = Split(chain, regions.Select(r => Track(RegionLength(r))));
            foreach (var region in Regions)
            {
                region.Allocation = null;
                foreach (var item in region.Items) item.Allocation = null;
            }
            for (int i = 0; i < regions.Length; i++)
            {
                var region = regions[i];
                region.Allocation = slots[i];
                var items = region.Items.Where(n => n.Active).OrderBy(n => n.Order.Value).ToArray();
                var cells = Split(slots[i], items.Select(item =>
                {
                    if (item.Icon) return Track(Thickness);
                    var size = item.Widget.RequestedSize;
                    return new Size(size.Width ?? (1, SizeUnit.Weight), size.Height ?? (1, SizeUnit.Weight));
                }));
                for (int j = 0; j < items.Length; j++) items[j].Allocation = cells[j];
            }
        }

        internal override void Remove()
        {
            if (Removed) return;
            desktop.bars.Remove(this);
            Untrack();
            Owner.Screen.MonitorRolesChanged -= Schedule;
            visibility?.Dispose();
            foreach (var region in Regions.ToArray()) region.Remove();
            Native?.Dispose();
        }
    }

    private void Report(string id, Exception e) => report(id, e);

    internal static Task WhenShown(IBar handle) => ((BarHandle)handle).WhenShown();

    private sealed class BarHandle(Bar bar, Scope caller) : Handle(bar, caller), IBar
    {
        internal Task WhenShown() => bar.FirstShown.Task;

        public IDisposable Hotkey(Key key, Action press, Modifiers modifiers = Modifiers.None)
        {
            Verify();
            ArgumentNullException.ThrowIfNull(press);
            return Track(bar.Keyboard.Hotkey(key, () => Invoke(press), modifiers));
        }

        public IDisposable Listen(Action<KeyEvent> listener)
        {
            Verify();
            ArgumentNullException.ThrowIfNull(listener);
            return Track(bar.Keyboard.Listen(input => Invoke(() => listener(input))));
        }

        private void Invoke(Action action)
        {
            try { action(); }
            catch (Exception e) { bar.Desktop.Report(Caller.Id, e); }
        }

        private IDisposable Track(IDisposable registration)
        {
            var scope = Context;
            scope.Cleanup.Add(Remove);
            bar.Removing += Remove;
            return new KeyboardBindings.Subscription(Remove);

            void Remove()
            {
                scope.Cleanup.Remove(Remove);
                bar.Removing -= Remove;
                registration.Dispose();
            }
        }

        public async Task<ExplorerTaskbar> ReplaceExplorerAsync(CancellationToken token = default)
        {
            Verify();
            var lifetime = Context;
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token, Caller.Stopping);
            var session = await ExplorerTaskbar.HideAsync(bar.Window, startup.Token);
            if (!Caller.Screen.CheckAccess() || lifetime.Closed || bar.Removed || startup.IsCancellationRequested)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw new OperationCanceledException(startup.Token);
            }
            lifetime.Cleanup.Add(Release);
            bar.Removing += Release;
            _ = ObserveExit();
            return session;

            void Release()
            {
                lifetime.Cleanup.Remove(Release);
                bar.Removing -= Release;
                _ = session.DisposeAsync();
            }

            async Task ObserveExit()
            {
                try { await session.Exited; }
                finally { if (Caller.Screen.CheckAccess()) Release(); }
            }
        }

        public string MonitorId
        {
            get { Verify(); return bar.MonitorId; }
            set { Verify(); bar.Set(Context, bar.MonitorId, value, static (n, v) => n.Root.MonitorId = v); }
        }
        public Edge Edge
        {
            get { Verify(); return bar.Edge; }
            set
            {
                Bar.Validate(value, Thickness);
                bar.Set(Context, bar.Edge, value, static (n, v) =>
                {
                    n.Root.Native?.Resize(v, n.Root.Thickness);
                    n.Root.Edge = v;
                });
            }
        }
        public float Thickness
        {
            get { Verify(); return bar.Thickness; }
            set
            {
                Bar.Validate(Edge, value);
                bar.Set(Context, bar.Thickness, value, static (n, v) =>
                {
                    n.Root.Native?.Resize(n.Root.Edge, v);
                    n.Root.Thickness = v;
                });
            }
        }
        public bool? AutoHide
        {
            get { Verify(); return bar.AutoHide; }
            set
            {
                Verify();
                bar.Set(Context, bar.AutoHide, value, static (n, v) =>
                {
                    n.Root.AutoHide = v;
                    if (n.Root.Native != null) n.Root.Native.AutoHide = v;
                });
            }
        }
        public string? ContextMenuId
        {
            get { Verify(); return bar.ContextMenuId; }
            set
            {
                Verify();
                if (value != null) ArgumentException.ThrowIfNullOrWhiteSpace(value);
                bar.Set(Context, bar.ContextMenuId, value, static (n, v) =>
                {
                    n.Root.ContextMenuId = v;
                    if (n.Root.Native != null) n.Root.Native.ContextMenuId = v;
                });
            }
        }
        public Color Background
        {
            get { Verify(); return bar.Background; }
            set
            {
                Verify();
                bar.Set(Context, bar.Background, value, static (n, v) =>
                {
                    n.Root.Background = v;
                    if (n.Root.Native == null) return;
                    n.Root.Native.Background = v;
                    n.Root.Native.Invalidate();
                });
            }
        }
        public Orientation Orientation => Edge is Edge.Left or Edge.Right ? Orientation.Vertical : Orientation.Horizontal;
        public IReadOnlyList<IRegion> Regions => Read(() => bar.Regions.Select(r => new RegionHandle(r, Context)).ToArray());
        public IRegion? FindRegion(string id)
        {
            Verify();
            foreach (var region in bar.Regions)
                if (region.Id == id) return new RegionHandle(region, Context);
            return null;
        }
        public IRegion GetRegion(string id) => FindRegion(id) ??
            throw new InvalidOperationException($"Region '{id}' not found in bar '{Id}'.");
        public IRegion Region(string id, Length size)
        {
            Verify();
            Unique(bar.Regions, id);
            var region = new Region(bar, Context, id, size);
            bar.Regions.Add(region);
            bar.Schedule();
            bar.Desktop.Created(region);
            return new RegionHandle(region, Context);
        }
    }

    private sealed class Region(Bar bar, Scope owner, string id, Length size) : Node(owner, id)
    {
        internal override Bar Root => bar;
        internal readonly List<Item> Items = [];
        internal override IEnumerable<Node> Children => Items;
        internal Length Size = size;
        internal bool Active;
        internal override void Remove()
        {
            if (Removed) return;
            bar.Regions.Remove(this);
            Untrack();
            foreach (var item in Items.ToArray()) item.Remove();
            bar.Schedule();
        }
    }

    private sealed class RegionHandle(Region region, Scope caller) : Handle(region, caller), IRegion
    {
        public IBar Bar => Read(() => new BarHandle(region.Root, Context));
        public Length Size
        {
            get { Verify(); return region.Size; }
            set { Verify(); region.Set(Context, region.Size, value, static (n, v) => ((Region)n).Size = v); }
        }
        private IItem View(Item item) => item.Icon ? new IconHandle(item, Context) : new WidgetHandle(item, Context);
        public IReadOnlyList<IItem> Items => Read(() => region.Items.Select(View).ToArray());
        public IItem? FindItem(string id)
        {
            Verify();
            foreach (var item in region.Items)
                if (item.Id == id) return View(item);
            return null;
        }
        public IItem GetItem(string id) => FindItem(id) ??
            throw new InvalidOperationException($"Item '{id}' not found in region '{Id}'.");
        public IIcon Icon(string id, string source, Action onClick) =>
            Icon(id, _ => UI.Button(UI.Icon(source).Size(UI.Fill), onClick).Size(UI.Fill));
        public IIcon Icon(string id, Func<Layout, UiNode> build) =>
            (IIcon)Add(id, new Layout(), build);
        public IWidget Widget(string id, Func<IWidget, UiNode> initialize)
        {
            var layout = new WidgetLayout();
            layout.Screen.Value = Caller.Monitor;
            UiNode content = null!;
            var handle = (IWidget)Add(id, layout, _ => content);
            try
            {
                content = initialize(handle) ?? throw new InvalidOperationException("Missing widget content.");
                return handle;
            }
            catch { handle.Remove(); throw; }
        }
        private IItem Add(string id, Layout layout, Func<Layout, UiNode> build)
        {
            Verify();
            Unique(region.Items, id);
            var item = new Item(region, Context, id, new Widget(layout, build, region.Root.Measure), layout);
            region.Root.Native?.Add(item.Widget, _ => item.Allocation);
            item.Widget.SizeRequested += _ => region.Root.Schedule();
            region.Items.Add(item);
            item.Track();
            region.Root.Schedule();
            return View(item);
        }
    }

    private sealed class Item(Region parent, Scope owner, string id, Widget widget, Layout layout) : Node(owner, id)
    {
        internal Region Parent => parent;
        internal override Bar Root => parent.Root;
        internal Widget Widget => widget;
        internal bool Icon => layout is not WidgetLayout;
        internal WidgetLayout Layout => (WidgetLayout)layout;
        private Func<Length>? width, height;
        internal void Request(Scope scope, bool horizontal, Func<Length>? get)
        {
            Func<Length>? request = get == null ? null : () =>
            {
                try { return get(); }
                catch (Exception e) { Root.Desktop.Report(scope.Owner.Id, e); return UI.Auto; }
            };
            if (horizontal)
                Set(scope, width, request, static (n, v) =>
                {
                    var item = (Item)n;
                    item.Layout.Set(true, item.width = v);
                }, nameof(width));
            else
                Set(scope, height, request, static (n, v) =>
                {
                    var item = (Item)n;
                    item.Layout.Set(false, item.height = v);
                }, nameof(height));
        }
        internal readonly CancellationTokenSource Lifetime = new();
        internal bool Active;
        internal override void Remove()
        {
            if (Removed) return;
            parent.Items.Remove(this);
            Untrack();
            try { Lifetime.Cancel(); }
            catch (Exception e) { Root.Fail(this, e); }
            Lifetime.Dispose();
            try { if (Root.Native is { Handle: not 0 } window) window.Remove(widget); }
            catch (Exception e) { Root.Fail(this, e); }
            finally { widget.Dispose(); }
            Root.Schedule();
        }
    }

    private abstract class ItemHandle(Item item, Scope caller) : Handle(item, caller), IItem
    {
        protected Widget Widget => item.Widget;
        protected Item Placement => item;
        public IRegion Region => Read(() => new RegionHandle(item.Parent, Context));
        public void ShowPalette(Func<string, IReadOnlyList<MenuEntry>> search, PaletteTheme? theme = null,
            PalettePreview? preview = null, QuerySession? queries = null)
        {
            Verify();
            var lifetime = Context;
            item.Root.Window.ShowPalette(item.Widget, search, theme, preview, null, queries, Caller,
                close => lifetime.Cleanup.Add(close), close => lifetime.Cleanup.Remove(close));
        }
        public void ShowMenu(string id)
        {
            Verify();
            item.Root.Window.ShowMenu(item.Widget, id);
        }
        public void ShowMenu(IReadOnlyList<MenuEntry> entries)
        {
            Verify();
            item.Root.Window.ShowMenu(item.Widget, entries);
        }
        public void ShowMenu(AppMenu menu)
        {
            Verify();
            var lifetime = Context;
            item.Root.Window.ShowMenu(item.Widget, menu, Caller,
                close => lifetime.Cleanup.Add(close), close => lifetime.Cleanup.Remove(close));
        }
        public void ShowNativeStartMenu()
        {
            Verify();
            item.Root.Window.ShowNativeStartMenu();
        }
    }

    private sealed class IconHandle(Item item, Scope caller) : ItemHandle(item, caller), IIcon;
    private sealed class WidgetHandle(Item item, Scope caller) : ItemHandle(item, caller), IWidget
    {
        private WidgetLayout? view;
        public WidgetLayout Layout
        {
            get
            {
                Verify();
                return view ??= new(Placement.Layout, (horizontal, get) =>
                {
                    Verify();
                    Placement.Request(Context, horizontal, get);
                });
            }
        }
        public CancellationToken Stopping { get; } = item.Lifetime.Token;
        public async Task RunAsync<T>(Func<CancellationToken, Task<T>> compute, Action<T> apply)
        {
            Verify();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(Stopping, Caller.Stopping);
            await Caller.RunAsync(compute, apply, linked.Token).ConfigureAwait(false);
        }
        public WidgetSizeRequest RequestedSize { get { Verify(); return Widget.RequestedSize; } }
        private Action<WidgetSizeRequest>? listeners;
        private void Notify(WidgetSizeRequest size)
        {
            try { listeners?.Invoke(size); }
            catch (Exception e) when (Caller.Screen.ReportFailure != null) { Caller.Screen.ReportFailure(Caller.Id, e); }
        }
        private void Detach()
        {
            Widget.SizeRequested -= Notify;
            Lifetime.Cleanup.Remove(Detach);
            Placement.Removing -= Detach;
            listeners = null;
        }
        public event Action<WidgetSizeRequest> SizeRequested
        {
            add
            {
                Verify();
                if (listeners == null)
                {
                    Lifetime.Cleanup.Add(Detach);
                    Placement.Removing += Detach;
                    Widget.SizeRequested += Notify;
                }
                listeners += value;
            }
            remove
            {
                ContributionRegistry.VerifyThread(Caller);
                listeners -= value;
                if (listeners == null) Detach();
            }
        }
    }
}
