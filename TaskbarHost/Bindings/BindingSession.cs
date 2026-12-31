using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Queries;
using static BindingApi;

internal sealed partial class BindingSession(ExternalPlugin plugin, bool node) : WireSession(node)
{
    private readonly Dictionary<int, PendingCallback> pendingCallbacks = [];
    private sealed record PendingCallback(TaskCompletionSource<object?> Result, Type Type, CancellationToken Token,
        CancellationTokenRegistration Registration, Desktop.CallbackScope Scope);

    private async ValueTask<QueryResult> ProcessAsync(int callback, object?[] args, CancellationToken token) =>
        (QueryResult)(await DeferredAsync(callback, args, typeof(QueryResult), token))!;

    private async Task<object?> DeferredAsync(int callback, object?[] args, Type type, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scope = plugin.CaptureScope();
        var reply = await plugin.CallbackAsync(callback, args);
        if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("pending", out var pending))
            return Import(reply, type);
        int id = pending.GetInt32();
        var result = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = token.Register(() => _ = plugin.Screen.InvokeAsync(() => FinishCallback(id)));
        pendingCallbacks.Add(id, new(result, type, token, registration, scope));
        if (token.IsCancellationRequested) FinishCallback(id);
        return await result.Task;
    }

    internal async Task CallbackReady(int id)
    {
        // A fast worker may publish readiness before its pending reply is imported.
        await plugin.ConfidenceReady;
        FinishCallback(id);
    }

    // Both readiness and cancellation arrive on the screen queue. Only the first
    // one consumes the one-shot callback, and cancellation wins a race with readiness.
    private async void FinishCallback(int id)
    {
        if (!pendingCallbacks.Remove(id, out var pending)) return;
        pending.Registration.Dispose();
        bool cancelled = pending.Token.IsCancellationRequested || pending.Scope.Closed;
        try
        {
            using var restore = pending.Scope.Enter();
            var reply = await plugin.CallbackAsync(id, [cancelled]);
            if (cancelled) pending.Result.TrySetCanceled();
            else if (reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("error", out var error))
                pending.Result.TrySetException(new InvalidOperationException(error.GetString()));
            else pending.Result.TrySetResult(Import(reply, pending.Type));
        }
        catch (Exception e) { pending.Result.TrySetException(e); }
    }

    internal void StopCallbacks()
    {
        foreach (var pending in pendingCallbacks.Values)
        {
            pending.Registration.Dispose();
            pending.Result.TrySetCanceled();
        }
        pendingCallbacks.Clear();
    }

    protected override Delegate Bind(int id, Type type)
    {
        var lease = new CallbackLease(id, expired);
        if (type == typeof(Func<CancellationToken, Task<UiNode>>))
            return (Func<CancellationToken, Task<UiNode>>)(async token =>
                (UiNode)(await DeferredAsync(lease.Id, [false], typeof(UiNode), token))!);
        if (type == typeof(Func<CancellationToken, Task>))
            return (Func<CancellationToken, Task>)(token => DeferredAsync(lease.Id, [false], typeof(void), token));
        if (type == typeof(Func<JsonElement, JsonElement>))
            return (Func<JsonElement, JsonElement>)new JsonHandler(this, lease).Invoke;
        if (type == typeof(Func<IWidget, UiNode>))
            return (Func<IWidget, UiNode>)(widget =>
            {
                var content = new Signal<UiNode>(UI.Text(""));
                _ = InitializeAsync();
                return UI.Component(() => content.Value);

                async Task InitializeAsync()
                {
                    var result = await plugin.CallbackAsync(lease.Id, [Export(widget, typeof(IWidget))]);
                    content.Value = (UiNode)Import(result, typeof(UiNode))!;
                }
            });
        var invoke = type.GetMethod("Invoke")!;
        var args = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
        var snapshot = new Snapshot(this, lease, invoke.ReturnType);
        IReadOnlyList<MenuEntry> lastEntries = [];
        string? lastSearch = null;
        object? Dispatch(object?[] values)
        {
            object?[] Encode() => values.Select((v, i) => Export(v, args[i].Type)).ToArray();
            if (type == typeof(Func<string, QueryPlan>))
                return Import(plugin.Immediate(lease.Id, Encode()), invoke.ReturnType);
            if (type == typeof(PalettePreview))
                return plugin.CanReplyNow ? Import(plugin.Immediate(lease.Id, Encode()), invoke.ReturnType) : null;
            // Menus are read once when opened. A reactive placeholder would leave
            // the first opening empty and palette searches one keystroke behind.
            if (invoke.ReturnType == typeof(IReadOnlyList<MenuEntry>))
            {
                var search = values.FirstOrDefault() as string;
                if (!plugin.CanReplyNow) return search == lastSearch ? lastEntries : Array.Empty<MenuEntry>();
                lastEntries = (IReadOnlyList<MenuEntry>)Import(plugin.Immediate(lease.Id, Encode()), invoke.ReturnType)!;
                lastSearch = search;
                return lastEntries;
            }
            if (invoke.ReturnType == typeof(ValueTask<QueryResult>))
                return ProcessAsync(lease.Id, Encode(), (CancellationToken)values[^1]!);
            if (values is [IDeferredPaletteAction action])
            {
                action.Completion = RunAsync();
                return false;
                async Task<bool> RunAsync() => (await plugin.CallbackAsync(lease.Id, Encode())).GetBoolean();
            }
            if (values is [DrawContext { Publish: { } publish } area, ..])
            {
                _ = RedrawAsync();
                return null;
                async Task RedrawAsync()
                {
                    await plugin.CallbackAsync(lease.Id, Encode());
                    publish(area.Finish());
                }
            }
            if (invoke.ReturnType == typeof(void) && !values.Any(v => v is DrawContext))
            {
                // A one-shot delegate may become unreachable before the queued call is sent.
                _ = InvokeVoidAsync(plugin.CallbackAsync(lease.Id, Encode()), lease);
                return null;
                static async Task InvokeVoidAsync(Task<JsonElement> call, CallbackLease callback)
                {
                    try { await call; }
                    finally { GC.KeepAlive(callback); }
                }
            }
            return snapshot.Read(values, args);
        }
        var call = Expression.Invoke(Expression.Constant((Func<object?[], object?>)Dispatch),
            Expression.NewArrayInit(typeof(object), args.Select(p => Expression.Convert(p, typeof(object)))));
        return Expression.Lambda(type, invoke.ReturnType == typeof(void) ? call : Expression.Convert(call, invoke.ReturnType),
            args).Compile(preferInterpretation: true);
    }

    internal async ValueTask<object?> InvokeAsync(string key, JsonElement message)
    {
        if (message.TryGetProperty("release", out var release) && release.ValueKind == JsonValueKind.Array)
            foreach (var id in release.EnumerateArray()) references.Remove(id.GetInt32());
        int target = message.GetProperty("target").GetInt32();
        var input = message.GetProperty("args");
        if (key == "invoke")
        {
            var function = (Func<JsonElement, JsonElement>)references[target];
            return Export(await InvokeJsonAsync(function, input[0]), typeof(JsonElement));
        }
        var op = Operations[key];
        var instance = op.Static ? null : references[target];
        if (!op.Static && !op.Owner.IsInstanceOfType(instance)) throw new InvalidDataException("Wrong receiver.");
        if (op.Member.DeclaringType == typeof(ClockExtensions))
            return Export(plugin.Schedule(ClockExtensions.Period(TimeSpan.FromMilliseconds(input[0].GetDouble()), null, null, null),
                (Func<CancellationToken, Task>)Bind(input[1].GetInt32(), typeof(Func<CancellationToken, Task>)), null), typeof(IDisposable));
        if (instance is DrawContext context && op.Member.Name is "Pixels" or "Custom")
        {
            await PaintAsync(context, op.Parameters[0].ParameterType, input[0].GetInt32());
            return null;
        }
        if (instance is IDeferredPaletteAction action && op.Member.Name == "CopyImage" &&
            input.GetArrayLength() > 0 && input[0].ValueKind == JsonValueKind.Number)
        {
            var area = action.CreateImage();
            await PaintAsync(area, typeof(Action<DrawContext>), input[0].GetInt32());
            return ((IPaletteAction)instance).CopyImage(targetArea => targetArea.Replay(area.Finish().Commands));
        }
        if (instance is PluginBus bus && op.Member.Name == "Send")
        {
            var answer = await bus.SendAsync((BusContract)Import(input[0], typeof(BusContract))!,
                (BusContract)Import(input[1], typeof(BusContract))!, input[2], InvokeJsonAsync);
            return Export(answer, typeof(JsonElement));
        }
        if (instance is PluginData data && op.Member.Name == "Update")
        {
            int callback = input[1].GetInt32();
            var updated = await data.UpdateJsonAsync(input[0], async current =>
                await plugin.NestedAsync(callback, [Export(current, typeof(JsonElement))]));
            return Export(updated, typeof(JsonElement));
        }
        if (instance is IThemeContribution theme && op.Member.Name == "Update")
        {
            var lease = new CallbackLease(input[0].GetInt32(), expired);
            var updated = await plugin.NestedAsync(lease.Id, [Export(theme.Theme with { }, typeof(Theme))]);
            theme.Update(_ => (Theme)Import(updated, typeof(Theme))!);
            return null;
        }
        if (op.Owner == typeof(QueryPlan) && op.Member is ConstructorInfo &&
            op.Parameters[^1].ParameterType == typeof(Func<QueryResult>))
        {
            var lease = new CallbackLease(input[op.Parameters.Length - 1].GetInt32(), expired);
            return Export(new QueryPlan(input[0].GetDouble(), token => ProcessAsync(lease.Id, [], token)), typeof(QueryPlan));
        }
        var value = InvokeRequest(op, instance, message, plugin.Stopping, plugin.Computation);
        if (IsTask(op.Return))
        {
            var task = value as Task ?? (Task)op.Return.GetMethod("AsTask")!.Invoke(value, null)!;
            _ = plugin.CompleteAsync(message.GetProperty("complete").GetInt32(), task, Result(op.Return));
            return null;
        }
        return Export(value, op.Return);
    }
}
