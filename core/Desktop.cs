using WindowsTaskbarFramework.Rendering;

namespace WindowsTaskbarFramework;

// State belongs to the screen. Handles carry the caller's scope through every lookup,
// including paths like item.Region.Bar.GetRegion(...).
internal sealed class Desktop(Action<string, Exception> report)
{
    private readonly List<Bar> bars = [];

    public IDesktop Open(Plugin owner)
    {
        owner.Cleanup = () =>
        {
            foreach (var bar in bars.ToArray())
                bar.RemoveOwned(owner);
        };
        return new Scope(this, owner);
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

    private sealed class Scope(Desktop desktop, Plugin caller) : IDesktop
    {
        public IReadOnlyList<IBar> Bars => desktop.bars.Select(b => new BarHandle(b, caller)).ToArray();
        public IBar? FindBar(string id) =>
            desktop.bars.Find(b => b.Id == id) is { } bar ? new BarHandle(bar, caller) : null;
        public IBar GetBar(string id) => FindBar(id) ?? throw new InvalidOperationException($"Bar '{id}' not found.");
        public IBar Bar(string id, Edge edge, float thickness, string? monitorId = null)
        {
            Check(caller);
            Unique(desktop.bars, id);
            var bar = new Bar(desktop, caller, id, edge, thickness);
            desktop.bars.Add(bar);
            var handle = new BarHandle(bar, caller);
            handle.MonitorId = monitorId ?? caller.Monitor.Id;
            bar.Schedule();
            return handle;
        }
    }

    private abstract class Node(Plugin owner, string id)
    {
        internal readonly Plugin Owner = owner;
        internal readonly string Id = id;
        internal readonly Signal<int> Order = new(0);
        internal readonly Signal<bool> Visible = new(true);
        internal Func<MonitorContext, bool>? Filter;
        internal DrawChain? Allocation;
        internal bool Removed;
        internal abstract Bar Root { get; }
        internal abstract void Remove();
        internal virtual IEnumerable<Node> Children => [];

        internal void RemoveOwned(Plugin owner)
        {
            if (Owner == owner) Remove();
            else foreach (var child in Children.ToArray()) child.RemoveOwned(owner);
        }

        internal bool Included()
        {
            try { return Visible.Value && (Filter?.Invoke(Owner.Monitor) ?? true); }
            catch (Exception e) { Root.Fail(this, e); return false; }
        }
    }

    private abstract class Handle(Node node, Plugin caller) : IRegistration
    {
        protected Plugin Caller => caller;
        public string Id => node.Id;
        public PluginMetadata Owner => node.Owner.Metadata;
        public DrawChain Chain => !node.Removed && node.Allocation is { } chain
            ? chain : throw new InvalidOperationException("No current allocation.");
        protected void Verify()
        {
            Check(caller);
            ObjectDisposedException.ThrowIf(node.Removed, this);
        }
        public int Order
        {
            get => node.Order.Value;
            set { Verify(); if (node.Order.Value != value) { node.Order.Value = value; node.Root.Schedule(); } }
        }
        public bool Visible
        {
            get => node.Visible.Value;
            set { Verify(); if (node.Visible.Value != value) { node.Visible.Value = value; node.Root.Schedule(); } }
        }
        public Func<MonitorContext, bool>? VisibleWhen
        {
            get => node.Filter;
            set { Verify(); node.Filter = value; node.Root.Schedule(); }
        }
        public void Remove()
        {
            if (node.Removed) return;
            Verify();
            node.Remove();
        }
    }

    private sealed class Bar : Node
    {
        private readonly Desktop desktop;
        internal BarWindow? Native;
        internal BarWindow Window => Native ?? throw new InvalidOperationException("Bar is not displayed.");
        internal bool? AutoHide;
        internal Color Background;
        internal Size Measure(string text, float size, Typeface font) => Window.MeasureText(text, size, font);
        internal readonly List<Region> Regions = [];
        internal override IEnumerable<Node> Children => Regions;
        internal override Bar Root => this;
        internal string MonitorId;
        internal Edge Edge;
        internal float Thickness;
        private bool scheduled, dirty = true;
        private Binding? visibility;

        internal Bar(Desktop desktop, Plugin owner, string id, Edge edge, float thickness) : base(owner, id)
        {
            this.desktop = desktop;
            MonitorId = owner.Monitor.Id;
            Edge = edge;
            Thickness = thickness;
            Validate(edge, thickness);
            owner.Screen.MonitorRolesChanged += Schedule;
        }

        internal static void Validate(Edge edge, float thickness)
        {
            if (!Enum.IsDefined(edge)) throw new ArgumentOutOfRangeException(nameof(edge));
            if (!float.IsFinite(thickness) || thickness <= 0) throw new ArgumentOutOfRangeException(nameof(thickness));
        }

        private void CreateWindow()
        {
            Native = new(Owner.Screen, Edge, Thickness, Order.Value, AutoHide)
                { ArrangeItems = Arrange, Background = Background };
            Window.Failed += e => Fail(this, e);
            Window.ItemFailed = (widget, e) =>
            {
                var item = Regions.SelectMany(r => r.Items).First(i => i.Widget == widget);
                Fail(item, e);
                item.Visible.Value = false;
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
            Removed = true;
            desktop.bars.Remove(this);
            Owner.Screen.MonitorRolesChanged -= Schedule;
            visibility?.Dispose();
            foreach (var region in Regions.ToArray()) region.Remove();
            Native?.Dispose();
        }
    }

    private void Report(string id, Exception e) => report(id, e);

    private sealed class BarHandle(Bar bar, Plugin caller) : Handle(bar, caller), IBar
    {
        public Task<ExplorerTaskbar> ReplaceExplorerAsync(CancellationToken token = default)
        {
            Verify();
            return ExplorerTaskbar.HideAsync(bar.Window, token);
        }

        public string MonitorId
        {
            get => bar.MonitorId;
            set { Verify(); bar.MonitorId = value; bar.Schedule(); }
        }
        public Edge Edge
        {
            get => bar.Edge;
            set { Verify(); Bar.Validate(value, Thickness); bar.Native?.Resize(value, Thickness); bar.Edge = value; bar.Schedule(); }
        }
        public float Thickness
        {
            get => bar.Thickness;
            set { Verify(); Bar.Validate(Edge, value); bar.Native?.Resize(Edge, value); bar.Thickness = value; bar.Schedule(); }
        }
        public bool? AutoHide
        {
            get => bar.AutoHide;
            set { Verify(); bar.AutoHide = value; if (bar.Native != null) bar.Native.AutoHide = value; }
        }
        public Color Background
        {
            get => bar.Background;
            set
            {
                Verify();
                bar.Background = value;
                if (bar.Native == null) return;
                bar.Native.Background = value;
                bar.Native.Invalidate();
            }
        }
        public Orientation Orientation => Edge is Edge.Left or Edge.Right ? Orientation.Vertical : Orientation.Horizontal;
        public IReadOnlyList<IRegion> Regions => bar.Regions.Select(r => new RegionHandle(r, Caller)).ToArray();
        public IRegion? FindRegion(string id) =>
            bar.Regions.Find(r => r.Id == id) is { } region ? new RegionHandle(region, Caller) : null;
        public IRegion GetRegion(string id) => FindRegion(id) ??
            throw new InvalidOperationException($"Region '{id}' not found in bar '{Id}'.");
        public IRegion Region(string id, Length size)
        {
            Verify();
            Unique(bar.Regions, id);
            var region = new Region(bar, Caller, id, size);
            bar.Regions.Add(region);
            bar.Schedule();
            return new RegionHandle(region, Caller);
        }
    }

    private sealed class Region(Bar bar, Plugin owner, string id, Length size) : Node(owner, id)
    {
        internal override Bar Root => bar;
        internal readonly List<Item> Items = [];
        internal override IEnumerable<Node> Children => Items;
        internal Length Size = size;
        internal bool Active;
        internal override void Remove()
        {
            Removed = true;
            bar.Regions.Remove(this);
            foreach (var item in Items.ToArray()) item.Remove();
            bar.Schedule();
        }
    }

    private sealed class RegionHandle(Region region, Plugin caller) : Handle(region, caller), IRegion
    {
        public IBar Bar => new BarHandle(region.Root, Caller);
        public Length Size
        {
            get => region.Size;
            set { Verify(); region.Size = value; region.Root.Schedule(); }
        }
        private IItem View(Item item) => item.Icon ? new IconHandle(item, Caller) : new WidgetHandle(item, Caller);
        public IReadOnlyList<IItem> Items => region.Items.Select(View).ToArray();
        public IItem? FindItem(string id) =>
            region.Items.Find(i => i.Id == id) is { } item ? View(item) : null;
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
            var item = new Item(region, Caller, id, new Widget(layout, build, region.Root.Measure), layout);
            region.Root.Native?.Add(item.Widget, _ => item.Allocation);
            item.Widget.SizeRequested += _ => region.Root.Schedule();
            region.Items.Add(item);
            region.Root.Schedule();
            return View(item);
        }
    }

    private sealed class Item(Region parent, Plugin owner, string id, Widget widget, Layout layout) : Node(owner, id)
    {
        internal Region Parent => parent;
        internal override Bar Root => parent.Root;
        internal Widget Widget => widget;
        internal bool Icon => layout is not WidgetLayout;
        internal WidgetLayout Layout => (WidgetLayout)layout;
        internal readonly CancellationTokenSource Lifetime = new();
        internal bool Active;
        internal override void Remove()
        {
            Removed = true;
            parent.Items.Remove(this);
            try { Lifetime.Cancel(); }
            catch (Exception e) { Root.Fail(this, e); }
            Lifetime.Dispose();
            try { if (Root.Native is { Handle: not 0 } window) window.Remove(widget); }
            catch (Exception e) { Root.Fail(this, e); }
            finally { widget.Dispose(); }
            Root.Schedule();
        }
    }

    private abstract class ItemHandle(Item item, Plugin caller) : Handle(item, caller), IItem
    {
        protected Widget Widget => item.Widget;
        protected Item Placement => item;
        public IRegion Region => new RegionHandle(item.Parent, Caller);
        public void ShowPalette(Func<string, IReadOnlyList<PaletteEntry>> search, PaletteTheme? theme = null,
            PalettePreview? preview = null, QuerySession? queries = null)
        {
            Verify();
            item.Root.Window.ShowPalette(item.Widget, search, theme, preview, queries);
        }
        public void ShowMenu(string id)
        {
            Verify();
            item.Root.Window.ShowMenu(item.Widget, id);
        }
        public void ShowMenu(IReadOnlyList<LauncherEntry> entries)
        {
            Verify();
            item.Root.Window.ShowMenu(item.Widget, entries);
        }
        public void ShowStartMenu(string id = IStartMenu.DefaultId)
        {
            Verify();
            item.Root.Window.ShowStartMenu(item.Widget, id, nativeFallback: id == IStartMenu.DefaultId);
        }
    }

    private sealed class IconHandle(Item item, Plugin caller) : ItemHandle(item, caller), IIcon;
    private sealed class WidgetHandle(Item item, Plugin caller) : ItemHandle(item, caller), IWidget
    {
        public WidgetLayout Layout { get { Verify(); return Placement.Layout; } }
        public CancellationToken Stopping { get; } = item.Lifetime.Token;
        public async Task RunAsync<T>(Func<CancellationToken, Task<T>> compute, Action<T> apply)
        {
            Verify();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(Stopping, Caller.Stopping);
            await Caller.RunAsync(compute, apply, linked.Token).ConfigureAwait(false);
        }
        public WidgetSizeRequest RequestedSize => Widget.RequestedSize;
        private Action<WidgetSizeRequest>? listeners;
        private void Notify(WidgetSizeRequest size)
        {
            try { listeners?.Invoke(size); }
            catch (Exception e) when (Caller.Screen.ReportFailure != null) { Caller.Screen.ReportFailure(Caller.Id, e); }
        }
        private void Detach()
        {
            Widget.SizeRequested -= Notify;
            Caller.Cleanup -= Detach;
            listeners = null;
        }
        public event Action<WidgetSizeRequest> SizeRequested
        {
            add
            {
                Verify();
                if (listeners == null)
                {
                    Caller.Cleanup += Detach;
                    Widget.SizeRequested += Notify;
                }
                listeners += value;
            }
            remove
            {
                listeners -= value;
                if (listeners == null) Detach();
            }
        }
    }
}
