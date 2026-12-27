using System.Collections;
using System.Reflection;
using System.Text.Json;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using static BindingApi;
using Color = WindowsTweakingFramework.Drawing.Color;
using Point = WindowsTweakingFramework.Drawing.Point;
using Size = WindowsTweakingFramework.Drawing.Size;

// Each plugin process owns a separate handle table. Desktop and screen plugins
// share value conversion and dispatch, but have different callback schedulers.
internal abstract class WireSession(bool node)
{
    protected readonly Dictionary<int, object> references = [];
    protected int next;
    protected readonly System.Collections.Concurrent.ConcurrentQueue<int> expired = new();
    protected sealed class CallbackLease(int id, System.Collections.Concurrent.ConcurrentQueue<int> expired)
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

    protected abstract Delegate Bind(int id, Type type);

    private readonly Dictionary<int, CancellationTokenSource> requests = [];

    internal void Cancel(int id)
    {
        lock (requests)
            if (requests.TryGetValue(id, out var source)) source.Cancel();
    }

    protected object? InvokeRequest(Operation op, object? instance, JsonElement message, CancellationToken stopping,
        Func<int, Func<CancellationToken, Task<JsonElement>>>? computation = null)
    {
        var args = message.GetProperty("args");
        if (!IsTask(op.Return) || !op.Parameters.Any(p => p.ParameterType == typeof(CancellationToken)))
            return Invoke(op, instance, args, stopping, computation);
        int id = message.GetProperty("complete").GetInt32();
        var source = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        lock (requests) requests.Add(id, source);
        void Release()
        {
            lock (requests) requests.Remove(id);
            source.Dispose();
        }
        try
        {
            var value = Invoke(op, instance, args, source.Token, computation);
            var task = value as Task ?? (Task)op.Return.GetMethod("AsTask")!.Invoke(value, null)!;
            _ = task.ContinueWith(_ => Release(), TaskScheduler.Default);
            return task;
        }
        catch { Release(); throw; }
    }

    internal object? Export(object? value, Type type)
    {
        if (value == null || type == typeof(void)) return null;
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(JsonElement)) return node ? new { json = value } : value;
        if (value is Exception error) return error.Message;
        if (value is DateTime or DateOnly) return value;
        if (value is TimeSpan span) return span.TotalMilliseconds;
        if (type == typeof(nint)) return (long)(nint)value;
        if (type == typeof(CancellationToken)) return ((CancellationToken)value).IsCancellationRequested;
        if (type.IsPrimitive || type.IsEnum || type == typeof(string)) return value;
        if (value is ReadOnlyMemory<Color> pixels) value = pixels.ToArray();
        if (Element(type) is { } item) return ((IEnumerable)value).Cast<object?>().Select(v => Export(v, item)).ToArray();
        references.Add(++next, value);
        return new { @ref = next, type = type.IsAssignableTo(typeof(Delegate)) ? "callback" : Name(type).Split('<')[0] };
    }

    protected object? Import(JsonElement data, Type type)
    {
        if (type == typeof(void)) return null;
        if (type == typeof(JsonElement) || type == typeof(object)) return data;
        if (data.ValueKind == JsonValueKind.Null && (!type.IsValueType || Nullable.GetUnderlyingType(type) != null)) return null;
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(TimeSpan)) return TimeSpan.FromMilliseconds(data.GetDouble());
        if (type == typeof(DateOnly)) return data.Deserialize<DateOnly>();
        if (type == typeof(Stream)) return new MemoryStream(data.GetBytesFromBase64(), false);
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
        if (type.IsAssignableTo(typeof(System.Runtime.CompilerServices.ITuple)))
            return Activator.CreateInstance(type, type.GenericTypeArguments.Select((t, i) => Import(data[i], t)).ToArray());
        var target = references[data.GetProperty("ref").GetInt32()];
        return type.IsInstanceOfType(target) ? target : throw new InvalidDataException($"Expected {type.Name}.");
    }

    private object? Invoke(Operation op, object? instance, JsonElement input, CancellationToken stopping,
        Func<int, Func<CancellationToken, Task<JsonElement>>>? computation = null)
    {
        int n = 0;
        var values = new object?[op.Parameters.Length];
        foreach (var p in op.Parameters)
        {
            if (op.Member.Name == "RunAsync" && p.Position == 0 && computation != null)
                values[p.Position] = computation(input[n++].GetInt32());
            else if (p.ParameterType == typeof(CancellationToken)) values[p.Position] = stopping;
            else if (n < input.GetArrayLength()) values[p.Position] = Import(input[n++], p.ParameterType);
            else if (p.IsOptional) values[p.Position] = p.DefaultValue;
            else throw new InvalidDataException($"Missing {p.Name}.");
        }
        if (n != input.GetArrayLength()) throw new InvalidDataException("Too many arguments.");
        object? value = op.Member switch
        {
            MethodInfo setter when op.Copy => CopyWith(instance!, setter, values),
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
        return value;
    }

    private static object CopyWith(object instance, MethodInfo setter, object?[] values)
    {
        var copy = instance.GetType().IsValueType ? System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue(instance)
            : instance.GetType().GetMethod("<Clone>$")!.Invoke(instance, null)!;
        setter.Invoke(copy, values);
        return copy;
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
