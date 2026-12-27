using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Queries;
using PixelCanvas = BindingApi.PixelCanvas;
using static BindingApi;

internal sealed partial class BindingSession(ExternalPlugin plugin, bool node)
{
    private readonly Dictionary<int, object> references = [];
    private int next;
    private readonly Dictionary<int, PendingQuery> queries = [];
    private sealed record PendingQuery(TaskCompletionSource<QueryResult> Result, CancellationToken Token,
        CancellationTokenRegistration Registration, Desktop.CallbackScope Scope);

    private async ValueTask<QueryResult> ProcessAsync(int callback, object?[] args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var reply = await plugin.CallbackAsync(callback, args);
        if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("pending", out var pending))
            return (QueryResult)Import(reply, typeof(QueryResult))!;
        int id = pending.GetInt32();
        var result = new TaskCompletionSource<QueryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = plugin.CaptureScope();
        var registration = token.Register(() => _ = plugin.Screen.InvokeAsync(() => FinishQuery(id)));
        queries.Add(id, new(result, token, registration, scope));
        return await result.Task;
    }

    internal async Task QueryReady(int id)
    {
        // A fast worker may publish readiness before its pending reply is imported.
        await plugin.ConfidenceReady;
        FinishQuery(id);
    }

    // Both readiness and cancellation arrive on the screen queue. Only the first
    // one consumes the one-shot callback, and cancellation wins a race with readiness.
    private async void FinishQuery(int id)
    {
        if (!queries.Remove(id, out var query)) return;
        query.Registration.Dispose();
        bool cancelled = query.Token.IsCancellationRequested || query.Scope.Closed;
        try
        {
            using var restore = query.Scope.Enter();
            var reply = await plugin.CallbackAsync(id, [cancelled]);
            if (cancelled) query.Result.TrySetCanceled();
            else if (reply.TryGetProperty("error", out var error))
                query.Result.TrySetException(new InvalidOperationException(error.GetString()));
            else query.Result.TrySetResult((QueryResult)Import(reply, typeof(QueryResult))!);
        }
        catch (Exception e) { query.Result.TrySetException(e); }
    }

    internal void StopQueries()
    {
        foreach (var query in queries.Values)
        {
            query.Registration.Dispose();
            query.Result.TrySetCanceled();
        }
        queries.Clear();
    }
    private readonly System.Collections.Concurrent.ConcurrentQueue<int> expired = new();
    private sealed class CallbackLease(int id, System.Collections.Concurrent.ConcurrentQueue<int> expired)
    {
        internal int Id => id;
        ~CallbackLease() => expired.Enqueue(id);
    }

    internal List<int>? ExpiredCallbacks()
    {
        List<int>? ids = null;
        while (expired.TryDequeue(out int id)) (ids ??= []).Add(id);
        return ids;
    }

    internal object? Export(object? value, Type type)
    {
        if (value == null || type == typeof(void)) return null;
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(JsonElement)) return node ? new { json = value } : value;
        if (type == typeof(nint)) return (long)(nint)value;
        if (type == typeof(CancellationToken)) return ((CancellationToken)value).IsCancellationRequested;
        if (type.IsPrimitive || type.IsEnum || type == typeof(string)) return value;
        if (value is ReadOnlyMemory<Color> pixels) value = pixels.ToArray();
        if (Element(type) is { } item) return ((IEnumerable)value).Cast<object?>().Select(v => Export(v, item)).ToArray();
        references.Add(++next, value);
        return new { @ref = next, type = type.IsAssignableTo(typeof(Delegate)) ? "callback" : type.Name.Split('`')[0] };
    }

    private object? Import(JsonElement data, Type type)
    {
        if (type == typeof(JsonElement)) return data;
        if (data.ValueKind == JsonValueKind.Null && (!type.IsValueType || Nullable.GetUnderlyingType(type) != null)) return null;
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(nint)) return (nint)data.GetInt64();
        if (type.IsPrimitive || type.IsEnum || type == typeof(string)) return data.Deserialize(type);
        if (type.IsAssignableTo(typeof(Delegate))) return Bind(data.GetInt32(), type);
        if (Element(type) is { } item)
        {
            var array = Array.CreateInstance(item, data.GetArrayLength());
            for (int i = 0; i < array.Length; i++) array.SetValue(Import(data[i], item), i);
            if (type == typeof(ReadOnlyMemory<Color>)) return new ReadOnlyMemory<Color>((Color[])array);
            return array;
        }
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTuple<,>))
            return Activator.CreateInstance(type, Import(data[0], type.GenericTypeArguments[0]), Import(data[1], type.GenericTypeArguments[1]));
        var target = references[data.GetProperty("ref").GetInt32()];
        return type.IsInstanceOfType(target) ? target : throw new InvalidDataException($"Expected {type.Name}.");
    }

    private Delegate Bind(int id, Type type)
    {
        var lease = new CallbackLease(id, expired);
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
        object? Dispatch(object?[] values)
        {
            object?[] Encode() => values.Select((v, i) => Export(v, args[i].Type)).ToArray();
            if (type == typeof(Func<string, double>) || type == typeof(Func<string, QueryMatch>))
                return Import(plugin.Confidence(lease.Id, Encode()), invoke.ReturnType);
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
                _ = plugin.CallbackAsync(lease.Id, Encode());
                return null;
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
        if (op.Member.Name is "QueryProcessor" or "Match" && op.Parameters[^1].ParameterType is var process &&
            (process == typeof(Func<string, QueryResult>) || process == typeof(Func<QueryResult>)))
        {
            var lease = new CallbackLease(input[op.Parameters.Length - 1].GetInt32(), expired);
            if (process == typeof(Func<QueryResult>))
                return Export(new QueryMatch(input[0].GetDouble(), token => ProcessAsync(lease.Id, [], token)), typeof(QueryMatch));
            var score = (Func<string, double>)Import(input[1], typeof(Func<string, double>))!;
            var processor = plugin.RegisterProcessor(input[0].GetString()!, score,
                (text, token) => ProcessAsync(lease.Id, [text], token));
            return Export(processor, typeof(QueryProcessor));
        }
        int n = 0;
        var values = new object?[op.Parameters.Length];
        foreach (var p in op.Parameters)
        {
            if (op.Member.Name == "RunAsync" && p.Position == 0)
                values[p.Position] = plugin.Computation(input[n++].GetInt32());
            else if (p.ParameterType == typeof(CancellationToken)) values[p.Position] = plugin.Stopping;
            else if (n < input.GetArrayLength()) values[p.Position] = Import(input[n++], p.ParameterType);
            else if (p.IsOptional) values[p.Position] = p.DefaultValue;
            else throw new InvalidDataException($"Missing {p.Name}.");
        }
        if (n != input.GetArrayLength()) throw new InvalidDataException("Too many arguments.");
        object? value = op.Member switch
        {
            MethodInfo getter when op.DelegateProperty =>
                ((Delegate?)getter.Invoke(instance, null) ?? throw new InvalidOperationException("No callback assigned.")).DynamicInvoke(values),
            MethodInfo { Name: "Row" } when instance is DrawChain chain => chain.Row((Size[])values[0]!, (float)values[1]!),
            MethodInfo { Name: "Column" } when instance is DrawChain chain => chain.Column((Size[])values[0]!, (float)values[1]!),
            MethodInfo { Name: "Grid" } when instance is DrawChain chain =>
                chain.Grid((SizeValue[])values[0]!, (SizeValue[])values[1]!, (float)values[2]!),
            MethodInfo { Name: "Polyline" } when instance is DrawContext area => Polyline(area, values),
            ConstructorInfo ctor => ctor.Invoke(values),
            FieldInfo field => field.GetValue(null),
            MethodInfo method => method.Invoke(instance, values),
            _ => throw new InvalidOperationException()
        };
        if (op.Member.Name.StartsWith("add_"))
            value = new Subscription(() => op.Member.DeclaringType!.GetEvent(op.Member.Name[4..],
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetRemoveMethod(true)!.Invoke(instance, values));
        if (IsTask(op.Return))
        {
            var task = value as Task ?? (Task)op.Return.GetMethod("AsTask")!.Invoke(value, null)!;
            _ = plugin.CompleteAsync(message.GetProperty("complete").GetInt32(), task, Result(op.Return));
            return null;
        }
        return Export(value, op.Return);
    }

    private static object? Polyline(DrawContext area, object?[] values)
    {
        area.Polyline((Point[])values[0]!, (Paint)values[1]!, (float)values[2]!);
        return null;
    }

    private sealed class Subscription(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }
}
