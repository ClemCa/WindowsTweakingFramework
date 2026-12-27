using System.Linq.Expressions;
using System.Text.Json;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using PixelCanvas = BindingApi.PixelCanvas;

internal sealed partial class BindingSession
{
    private ExternalPlugin Owner => plugin;

    // A child waiting for the result of a host call can service a nested request.
    // Calls to a different child must join that child's ordered queue.
    private sealed class JsonHandler(BindingSession session, CallbackLease lease) : IAsyncJsonHandler
    {
        internal JsonElement Invoke(JsonElement value) =>
            throw new InvalidOperationException("External handlers require asynchronous dispatch.");

        public Task<JsonElement> Request(object? caller, JsonElement value)
        {
            object?[] args = [session.Export(value, typeof(JsonElement))];
            return caller == session ? session.Owner.NestedAsync(lease.Id, args)
                : session.Owner.CallbackAsync(lease.Id, args);
        }
    }

    private ValueTask<JsonElement> InvokeJsonAsync(Func<JsonElement, JsonElement> handler, JsonElement value) =>
        handler.Target is JsonHandler remote ? new(remote.Request(this, value)) : new(handler(value));

    private async Task PaintAsync(DrawContext area, Type type, int id)
    {
        var lease = new CallbackLease(id, expired);
        if (type == typeof(Action<DrawContext>))
        {
            await plugin.NestedAsync(lease.Id, [Export(area, typeof(DrawContext))]);
            return;
        }
        var proxy = new PixelCanvas(checked((int)MathF.Ceiling(area.Width * area.Scale)),
            checked((int)MathF.Ceiling(area.Height * area.Scale)));
        var handle = Export(proxy, typeof(PixelCanvas));
        int key = next;
        try
        {
            await plugin.NestedAsync(lease.Id, [handle]);
            area.Pixels(canvas => proxy.Buffer.CopyTo(canvas.Pixels));
        }
        finally { references.Remove(key); }
    }

    // Layout and paint consume the last completed recording. Track signal reads
    // across the remote calls and replay them into the next local binding pass.
    private sealed class Snapshot(BindingSession session, CallbackLease lease, Type type)
    {
        private readonly Dependency changed = new();
        private (Dependency Source, long Version)[] dependencies = [];
        private object?[]? key;
        private object? value;
        private IReadOnlyList<DrawCommand> commands = [];
        private bool pending;

        private static object? Initial(Type type)
        {
            if (type == typeof(void)) return null;
            if (type == typeof(string)) return "";
            if (type == typeof(UiNode)) return UI.Text("");
            if (type == typeof(Typeface)) return Typeface.Default;
            if (type == typeof(Gradient)) return Gradient.Linear(Colors.Transparent, Colors.Transparent);
            if (BindingApi.Element(type) is { } element) return Array.CreateInstance(element, 0);
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }

        internal object? Read(object?[] values, ParameterExpression[] args)
        {
            Dependency.Read(changed);
            foreach (var (source, _) in dependencies) Dependency.Read(source);
            var area = values.OfType<DrawContext>().FirstOrDefault();
            var requested = values.Select(v => v is DrawContext c ? (object)(c.Size, c.Scale) : v).ToArray();
            bool same = key != null && key.SequenceEqual(requested);
            if (!pending && (!same || dependencies.Any(d => d.Source.Version != d.Version)))
            {
                pending = true;
                _ = RefreshAsync();
            }
            if (same) area?.Replay(commands);
            return same ? value : Initial(type);

            async Task RefreshAsync()
            {
                var recording = area == null ? null : new DrawContext(area.Chain);
                var reads = new Dictionary<Dependency, long>();
                try
                {
                    var input = values.Select((v, i) =>
                        session.Export(v is DrawContext ? recording : v, args[i].Type)).ToArray();
                    var result = await session.Owner.CallbackAsync(lease.Id, input, reads);
                    if (type != typeof(void)) value = session.Import(result, type);
                    commands = recording?.Finish().Commands ?? [];
                    dependencies = reads.Select(d => (d.Key, d.Value)).ToArray();
                    key = requested;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception e) { session.Owner.Screen.ReportFailure?.Invoke(session.Owner.Id, e); return; }
                finally { pending = false; }
                changed.Notify();
            }
        }
    }
}
