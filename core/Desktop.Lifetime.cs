using System.Runtime.CompilerServices;

namespace WindowsTweakingFramework;

internal sealed partial class Desktop
{
    private readonly List<Watch> watches = [];
    private static readonly AsyncLocal<Scope?> applying = new();

    internal readonly struct CallbackScope
    {
        private readonly Scope scope;
        // Capture also runs on workers posting a result. Only the screen may enter the scope.
        internal CallbackScope(IDesktop desktop, bool posting = false)
        {
            scope = ((Scope)desktop).Current;
            if (!posting) scope.Verify();
        }

        internal HashSet<Action> Cleanup => scope.Cleanup;
        internal bool Closed => scope.Closed;
        internal Restore Enter()
        {
            ContributionRegistry.VerifyThread(scope.Owner);
            return new(scope);
        }

        internal readonly struct Restore : IDisposable
        {
            private readonly Scope? previous;
            internal Restore(IDesktop desktop)
            {
                previous = applying.Value;
                var target = (Scope)desktop;
                applying.Value = target.IsRoot ? null : target;
            }
            public void Dispose() => applying.Value = previous;
        }
    }
    internal static HashSet<Action> CurrentCleanup(IDesktop desktop)
    {
        var scope = ((Scope)desktop).Current;
        scope.Verify();
        return scope.Cleanup;
    }

    private void Created(Node node)
    {
        node.Track();
        foreach (var watch in watches.ToArray()) watch.Attach(node);
    }

    private sealed partial class Scope
    {
        internal Plugin Owner => caller;
        internal bool IsRoot => isRoot;
        internal Scope Current => applying.Value is { } active && active.Owner == caller ? active : this;
        internal readonly HashSet<Action> Cleanup = [];
        private ConditionalWeakTable<object, VisibilityRule>? snapshots;
        internal Func<MonitorContext, bool> Snapshot(VisibilityRule rule)
        {
            var key = new object();
            (snapshots ??= new()).Add(key, rule);
            return ReadSnapshot(new(this), key);
        }

        private static Func<MonitorContext, bool> ReadSnapshot(WeakReference<Scope> source, object key) =>
            monitor => !source.TryGetTarget(out var scope) || scope.Closed ||
                !scope.snapshots!.TryGetValue(key, out var rule) || rule.Evaluate(monitor);
        internal bool Closed { get; private set; }

        internal void Verify()
        {
            Check(caller);
            ObjectDisposedException.ThrowIf(Closed || Current.Closed, this);
        }

        public void Dispose()
        {
            if (Closed) return;
            Closed = true;
            snapshots = null;
            foreach (var release in Cleanup.ToArray())
            {
                try { release(); }
                catch (Exception e) { desktop.Report(caller.Id, e); }
            }
            Cleanup.Clear();
        }

        public IDisposable WhenAvailable(string barId, Action<IBar> apply)
        {
            ArgumentNullException.ThrowIfNull(apply);
            return Observe(barId, null, (node, scope) => apply(new BarHandle((Bar)node, scope)));
        }

        public IDisposable WhenAvailable(string barId, string regionId, Action<IRegion> apply)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(regionId);
            ArgumentNullException.ThrowIfNull(apply);
            return Observe(barId, regionId, (node, scope) => apply(new RegionHandle((Region)node, scope)));
        }

        private Watch Observe(string barId, string? regionId, Action<Node, Scope> apply)
        {
            Verify();
            ArgumentException.ThrowIfNullOrWhiteSpace(barId);
            var watch = new Watch(desktop, Current, barId, regionId, apply);
            desktop.watches.Add(watch);
            Current.Cleanup.Add(watch.Dispose);
            var bar = desktop.bars.Find(b => b.Id == barId);
            Node? target = regionId == null ? bar : bar?.Regions.Find(r => r.Id == regionId);
            if (target != null) watch.Attach(target);
            return watch;
        }
    }

    private sealed class Watch(Desktop desktop, Scope parent, string barId, string? regionId,
        Action<Node, Scope> apply) : IDisposable
    {
        private Node? target;
        private Scope? attachment;
        private bool disposed;

        internal void Attach(Node node)
        {
            if (disposed || parent.Closed || target != null || node.Removed || node.Root.Id != barId ||
                (regionId == null ? node is not Bar : node is not Region || node.Id != regionId)) return;
            target = node;
            node.Removing += Detach;
            attachment = new Scope(desktop, parent.Owner);
            using var restore = new CallbackScope.Restore(attachment);
            try { apply(node, attachment); }
            catch (Exception e)
            {
                Detach();
                desktop.Report(parent.Owner.Id, e);
            }
        }

        private void Detach()
        {
            if (target == null) return;
            target.Removing -= Detach;
            target = null;
            var old = attachment;
            attachment = null;
            old?.Dispose();
        }

        public void Dispose()
        {
            ContributionRegistry.VerifyThread(parent.Owner);
            if (disposed) return;
            disposed = true;
            desktop.watches.Remove(this);
            parent.Cleanup.Remove(Dispose);
            Detach();
        }
    }

    private abstract partial class Node
    {
        internal event Action? Removing;
        private Dictionary<string, object>? properties;
        internal void Track() => creator.Cleanup.Add(Remove);

        internal void Untrack()
        {
            Removed = true;
            creator.Cleanup.Remove(Remove);
            Removing?.Invoke();
            Removing = null;
            properties = null;
        }

        internal void Set<T>(Scope writer, T current, T value, Action<Node, T> apply,
            [CallerMemberName] string name = "")
        {
            writer.Verify();
            if (properties?.GetValueOrDefault(name) is Layers<T> layers)
                layers.Write(writer, value);
            else if (writer == creator)
                Update(current, value, apply);
            else
            {
                layers = new(this, creator, current, apply);
                (properties ??= []).Add(name, layers);
                layers.Write(writer, value);
            }
        }

        private void Update<T>(T before, T after, Action<Node, T> apply)
        {
            if (Removed || EqualityComparer<T>.Default.Equals(before, after)) return;
            apply(this, after);
            Root.Schedule();
        }

        private sealed class Layers<T>(Node node, Scope owner, T initial, Action<Node, T> apply)
        {
            private readonly List<(Scope Scope, T Value)> values = [(owner, initial)];

            internal void Write(Scope scope, T value)
            {
                for (int i = values.Count - 1; i >= 0; i--)
                {
                    if (values[i].Scope != scope) continue;
                    if (i == values.Count - 1) node.Update(values[i].Value, value, apply);
                    values[i] = (scope, value);
                    return;
                }
                node.Update(values[^1].Value, value, apply);
                Add(scope, value);
            }

            private void Add(Scope scope, T value)
            {
                values.Add((scope, value));
                scope.Cleanup.Add(Release);
                node.Removing += Release;

                void Release()
                {
                    scope.Cleanup.Remove(Release);
                    node.Removing -= Release;
                    int i = values.FindIndex(entry => entry.Scope == scope);
                    if (i < 0) return;
                    var old = values[i].Value;
                    values.RemoveAt(i);
                    if (i == values.Count) node.Update(old, values[^1].Value, apply);
                }
            }
        }
    }
}
