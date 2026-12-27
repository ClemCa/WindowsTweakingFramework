using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace WindowsTweakingFramework;

public enum BusField { String, Integer, Number, Boolean }

public sealed class BusShape
{
    private enum Kind { Any, Null, String, Integer, Number, Boolean, Array, Object }

    public static BusShape Any { get; } = new(Kind.Any);
    public static BusShape Null { get; } = new(Kind.Null);
    public static BusShape String { get; } = new(Kind.String);
    public static BusShape Integer { get; } = new(Kind.Integer);
    public static BusShape Number { get; } = new(Kind.Number);
    public static BusShape Boolean { get; } = new(Kind.Boolean);

    private readonly record struct Field(BusShape Shape, int Index);

    private readonly Kind kind;
    private readonly BusShape? item;
    private readonly Dictionary<string, Field>? fields;
    private readonly int requiredCount;
    private readonly bool optional;
    private readonly bool nullable;

    private BusShape(Kind kind, BusShape? item = null, Dictionary<string, Field>? fields = null,
        int requiredCount = 0, bool optional = false, bool nullable = false)
    {
        this.kind = kind;
        this.item = item;
        this.fields = fields;
        this.requiredCount = requiredCount;
        this.optional = optional;
        this.nullable = nullable;
    }

    public static BusShape Array(BusShape item)
    {
        ArgumentNullException.ThrowIfNull(item);
        item.RequireValue(nameof(item));
        return new(Kind.Array, item);
    }

    public static BusShape Object(params (string Name, BusShape Shape)[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var properties = new Dictionary<string, Field>(fields.Length, StringComparer.Ordinal);
        int requiredCount = 0;
        foreach (var (name, shape) in fields)
        {
            ArgumentNullException.ThrowIfNull(shape);
            properties.Add(name, new(shape, properties.Count));
            if (!shape.optional) requiredCount++;
        }
        return new(Kind.Object, fields: properties, requiredCount: requiredCount);
    }

    /// <summary>Allows a named object property to be omitted.</summary>
    public BusShape Optional() => optional ? this : new(kind, item, fields, requiredCount, true, nullable);

    /// <summary>Accepts JSON null in addition to this shape.</summary>
    public BusShape Nullable() => nullable || kind is Kind.Any or Kind.Null
        ? this : new(kind, item, fields, requiredCount, optional, true);

    internal void RequireValue(string parameter)
    {
        if (optional) throw new ArgumentException("Only a named object property can be optional.", parameter);
    }

    internal bool Accepts(BusShape other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (kind != other.kind || optional != other.optional || nullable != other.nullable) return false;
        if (kind == Kind.Array) return item!.Accepts(other.item!);
        if (kind != Kind.Object) return true;
        if (fields!.Count != other.fields!.Count) return false;
        foreach (var (name, field) in fields)
            if (!other.fields.TryGetValue(name, out var expected) || !field.Shape.Accepts(expected.Shape)) return false;
        return true;
    }

    internal bool Matches(JsonElement data)
    {
        var valueKind = data.ValueKind;
        if (nullable && valueKind == JsonValueKind.Null) return true;
        return kind switch
        {
            Kind.Any => valueKind != JsonValueKind.Undefined,
            Kind.Null => valueKind == JsonValueKind.Null,
            Kind.String => valueKind == JsonValueKind.String,
            Kind.Integer => valueKind == JsonValueKind.Number && data.TryGetInt64(out _),
            Kind.Number => valueKind == JsonValueKind.Number && double.IsFinite(data.GetDouble()),
            Kind.Boolean => valueKind is JsonValueKind.True or JsonValueKind.False,
            Kind.Array => valueKind == JsonValueKind.Array && MatchesItems(data),
            Kind.Object => valueKind == JsonValueKind.Object && MatchesFields(data, fields!),
            _ => false
        };
    }

    private bool MatchesItems(JsonElement data)
    {
        foreach (var value in data.EnumerateArray())
            if (!item!.Matches(value)) return false;
        return true;
    }

    private bool MatchesFields(JsonElement data, Dictionary<string, Field> fields)
    {
        Span<bool> seen = fields.Count <= 128 ? stackalloc bool[fields.Count] : new bool[fields.Count];
        seen.Clear();
        int present = 0;
        foreach (var property in data.EnumerateObject())
        {
            if (!Lookup(fields, property, out var field) || seen[field.Index] || !field.Shape.Matches(property.Value))
                return false;
            seen[field.Index] = true;
            if (!field.Shape.optional) present++;
        }
        return present == requiredCount;
    }

    private static bool Lookup(Dictionary<string, Field> fields, JsonProperty property, out Field field)
    {
        // Compare small schemas directly against UTF-8 property names.
        if (fields.Count > 8) return fields.TryGetValue(property.Name, out field);
        foreach (var pair in fields)
            if (property.NameEquals(pair.Key))
            {
                field = pair.Value;
                return true;
            }
        field = default;
        return false;
    }
}

public sealed class BusContract
{
    private readonly BusShape shape;
    public string Id { get; }

    public BusContract(string id, params (string Name, BusField Type)[] fields) : this(id, FlatShape(fields)) { }

    public BusContract(string id, BusShape shape)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(shape);
        shape.RequireValue(nameof(shape));
        Id = id;
        this.shape = shape;
    }

    private static BusShape FlatShape((string Name, BusField Type)[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var properties = new (string Name, BusShape Shape)[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            var (name, type) = fields[i];
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            properties[i] = (name, type switch
            {
                BusField.String => BusShape.String,
                BusField.Integer => BusShape.Integer,
                BusField.Number => BusShape.Number,
                BusField.Boolean => BusShape.Boolean,
                _ => throw new ArgumentOutOfRangeException(nameof(fields))
            });
        }
        return BusShape.Object(properties);
    }

    internal bool Accepts(BusContract other) => Id == other.Id && shape.Accepts(other.shape);

    /// <summary>Serializes and validates a complete JSON value against this contract.</summary>
    public JsonElement MessageFrom<T>(T value) => Validate(value is JsonElement json
        ? json : JsonSerializer.SerializeToElement(value, SerializationOptions()));

    /// <summary>Serializes and validates a complete JSON value using caller-provided metadata.</summary>
    public JsonElement MessageFrom<T>(T value, JsonTypeInfo<T> typeInfo) =>
        Validate(JsonSerializer.SerializeToElement(value, typeInfo));

    /// <summary>Builds and validates a JSON object from named values.</summary>
    public JsonElement Message(params (string Name, object? Value)[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        JsonSerializerOptions? options = null;
        using MemoryStream data = new();
        using (Utf8JsonWriter writer = new(data))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in values)
                switch (value)
                {
                    case null: writer.WriteNull(name); break;
                    case string text: writer.WriteString(name, text); break;
                    case bool flag: writer.WriteBoolean(name, flag); break;
                    case int integer: writer.WriteNumber(name, integer); break;
                    case long integer: writer.WriteNumber(name, integer); break;
                    case float number: writer.WriteNumber(name, number); break;
                    case double number: writer.WriteNumber(name, number); break;
                    case decimal number: writer.WriteNumber(name, number); break;
                    case JsonElement element:
                        writer.WritePropertyName(name);
                        element.WriteTo(writer);
                        break;
                    default:
                        writer.WritePropertyName(name);
                        JsonSerializer.Serialize(writer, value, value.GetType(), options ??= SerializationOptions());
                        break;
                }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(data.GetBuffer().AsMemory(0, (int)data.Length));
        return Validate(document.RootElement);
    }

    internal JsonElement Validate(JsonElement data)
    {
        if (!shape.Matches(data)) throw new ArgumentException($"Message does not match the shape for '{Id}'.", nameof(data));
        return data.Clone();
    }

    // Keep per-options metadata for collectible plugin types out of the default options cache.
    private static JsonSerializerOptions SerializationOptions() => new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };
}

internal interface IAsyncJsonHandler
{
    Task<JsonElement> Request(object? caller, JsonElement value);
}

public sealed class PluginBus
{
    private readonly Plugin owner;
    internal PluginBus(Plugin owner) => this.owner = owner;

    internal sealed class Entry(Plugin owner, BusContract contract) : IDisposable
    {
        internal Plugin Owner => owner;
        internal readonly Desktop.CallbackScope Scope = owner.CaptureScope();
        internal BusContract Contract => contract;
        internal Action<JsonElement>? Receive;
        internal Func<JsonElement, JsonElement>? Handle;
        internal BusContract? Reply;
        internal JsonElement? State;
        internal bool Active => !disposed && !Scope.Closed && !owner.Stopping.IsCancellationRequested;
        private bool disposed;

        public void Dispose()
        {
            ContributionRegistry.VerifyThread(owner);
            if (disposed) return;
            disposed = true;
            owner.Screen.BusEntries.Remove(this);
            Scope.Cleanup.Remove(Dispose);
            Receive = null;
            Handle = null;
        }
    }

    private List<Entry> Find(BusContract contract)
    {
        ContributionRegistry.VerifyThread(owner);
        owner.Stopping.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(contract);
        var entries = owner.Screen.BusEntries;
        foreach (var entry in entries)
            if (entry.Contract.Id == contract.Id && entry.Active && !contract.Accepts(entry.Contract))
                throw new InvalidOperationException($"Incompatible bus contract '{contract.Id}'.");
        return entries;
    }

    private Entry Add(Entry entry)
    {
        owner.Screen.BusEntries.Add(entry);
        entry.Scope.Cleanup.Add(entry.Dispose);
        return entry;
    }

    public IDisposable Subscribe(BusContract contract, Action<JsonElement> receive)
    {
        ArgumentNullException.ThrowIfNull(receive);
        Find(contract);
        return Add(new(owner, contract) { Receive = receive });
    }

    public void Publish(BusContract contract, JsonElement data)
    {
        var entries = Find(contract);
        var message = contract.Validate(data);
        Entry? first = null;
        List<Entry>? rest = null;
        foreach (var entry in entries)
        {
            if (entry.Contract.Id != contract.Id || entry.Receive == null || !entry.Active) continue;
            if (first == null) first = entry;
            else (rest ??= []).Add(entry);
        }
        if (first != null) Deliver(first, message);
        if (rest != null)
            foreach (var entry in rest) Deliver(entry, message);

        static void Deliver(Entry entry, JsonElement message)
        {
            if (!entry.Active) return;
            using var restore = entry.Scope.Enter();
            try { entry.Receive!(message); }
            catch (Exception e) when (entry.Owner.Screen.ReportFailure != null)
            {
                entry.Owner.Screen.ReportFailure(entry.Owner.Id, e);
            }
        }
    }

    public void Set(BusContract contract, JsonElement data)
    {
        var entries = Find(contract);
        var cleanup = owner.CurrentCleanup;
        var message = contract.Validate(data);
        foreach (var entry in entries)
            if (entry.Contract.Id == contract.Id && entry.Scope.Cleanup == cleanup && entry.State.HasValue)
            {
                entry.State = message;
                return;
            }
        Add(new(owner, contract) { State = message });
    }

    public JsonElement? Get(BusContract contract)
    {
        var entries = Find(contract);
        for (int i = entries.Count - 1; i >= 0; i--)
            if (entries[i] is { State: { } state, Active: true } entry && entry.Contract.Id == contract.Id)
                return state;
        return null;
    }

    private Entry? Handler(BusContract request)
    {
        foreach (var entry in Find(request))
            if (entry.Contract.Id == request.Id && entry.Handle != null && entry.Active) return entry;
        return null;
    }

    public IDisposable Handle(BusContract request, BusContract reply, Func<JsonElement, JsonElement> handle)
    {
        ArgumentNullException.ThrowIfNull(reply);
        ArgumentNullException.ThrowIfNull(handle);
        if (Handler(request) != null)
            throw new InvalidOperationException($"Handler already registered for '{request.Id}'.");
        return Add(new(owner, request) { Reply = reply, Handle = handle });
    }

    public JsonElement? Send(BusContract request, BusContract reply, JsonElement data)
    {
        if (Handler(request)?.Handle?.Target is IAsyncJsonHandler)
            throw new InvalidOperationException("Use SendAsync for external handlers.");
        return SendAsync(request, reply, data).GetAwaiter().GetResult();
    }

    public ValueTask<JsonElement?> SendAsync(BusContract request, BusContract reply, JsonElement data) =>
        SendAsync(request, reply, data, InvokeAsync);

    /// <summary>Invoke a JSON contribution from either a managed or external provider.</summary>
    public static ValueTask<JsonElement> InvokeAsync(Func<JsonElement, JsonElement> handler, JsonElement data) =>
        handler.Target is IAsyncJsonHandler remote ? new(remote.Request(null, data)) : new(handler(data));

    internal async ValueTask<JsonElement?> SendAsync(BusContract request, BusContract reply, JsonElement data,
        Func<Func<JsonElement, JsonElement>, JsonElement, ValueTask<JsonElement>> invoke)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var entry = Handler(request);
        var message = request.Validate(data);
        if (entry == null) return null;
        if (!reply.Accepts(entry.Reply!)) throw new InvalidOperationException($"Incompatible reply for '{request.Id}'.");
        using var restore = entry.Scope.Enter();
        try { return reply.Validate(await invoke(entry.Handle!, message)); }
        catch (Exception e) when (owner.Screen.ReportFailure != null)
        {
            owner.Screen.ReportFailure(entry.Owner.Id, e);
            return null;
        }
    }
}
