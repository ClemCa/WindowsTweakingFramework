using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit.Abstractions;

namespace WindowsTweakingFramework.Tests;

public class PluginBusTests(ITestOutputHelper output)
{
    [Plugin("bus-reader")]
    public sealed class Reader : Plugin
    {
        internal static PluginBus Messages = null!;
        public override void Initialize() => Messages = Bus;
    }

    [Plugin("bus-writer")]
    public sealed class Writer : Plugin
    {
        public sealed record Payload(string Name);

        public override void Initialize()
        {
            BusContract contract = new("values", BusShape.Object(("payload", BusShape.Any)));
            Bus.Subscribe(contract, _ => { });
            Bus.Set(contract, contract.MessageFrom(new WriterMessage(new Payload("writer")), WriterJson.Default.WriterMessage));
        }
    }

    [Fact]
    public void ComparesNestedShapesAndMatchesFlatContracts()
    {
        var left = new BusContract("rows", BusShape.Array(BusShape.Object(
            ("id", BusShape.Integer), ("label", BusShape.String.Nullable().Optional()))));
        var right = new BusContract("rows", BusShape.Array(BusShape.Object(
            ("label", BusShape.String.Optional().Nullable()), ("id", BusShape.Integer))));
        Assert.True(left.Accepts(right));
        Assert.False(left.Accepts(new("other", BusShape.Any)));
        Assert.False(left.Accepts(new("rows", BusShape.Array(BusShape.Object(
            ("id", BusShape.Integer), ("label", BusShape.String.Nullable()))))));
        Assert.False(left.Accepts(new("rows", BusShape.Array(BusShape.Object(
            ("id", BusShape.Integer), ("label", BusShape.String.Optional()))))));
        Assert.False(left.Accepts(new("rows", BusShape.Array(BusShape.Object(
            ("id", BusShape.Number), ("label", BusShape.String.Nullable().Optional()))))));
        Assert.False(left.Accepts(new("rows", BusShape.Array(BusShape.Any))));

        var flat = new BusContract("flat", ("count", BusField.Integer));
        Assert.True(flat.Accepts(new("flat", BusShape.Object(("count", BusShape.Integer)))));
        Assert.Throws<ArgumentException>(() => BusShape.Array(BusShape.String.Optional()));
        Assert.Throws<ArgumentException>(() => new BusContract("optional-root", BusShape.String.Optional()));
    }

    [Fact]
    public void ValidatesEachNestedFieldAndArrayItem()
    {
        var contract = new BusContract("nested", BusShape.Array(BusShape.Object(
            ("id", BusShape.Integer), ("label", BusShape.String.Nullable().Optional()))));
        var message = contract.MessageFrom(new object[] { new { id = 1 }, new { id = 2, label = (string?)null } });
        Assert.False(message[0].TryGetProperty("label", out _));
        Assert.Equal(JsonValueKind.Null, message[1].GetProperty("label").ValueKind);
        Assert.Equal(0, contract.MessageFrom(Array.Empty<int>()).GetArrayLength());

        foreach (var json in new[]
        {
            """{"id":1}""",
            """[{}, {"id":2}]""",
            """[{"id":1},{"id":"2"}]""",
            """[{"id":1,"id":2}]""",
            """[{"id":1,"\u0069d":2}]""",
            """[{"id":1,"label":"ok","label":null}]""",
            """[{"id":1,"label":2}]""",
            """[{"id":1,"extra":2}]""",
            """[{"id":1},null]"""
        })
            Assert.Throws<ArgumentException>(() => contract.MessageFrom(JsonSerializer.Deserialize<JsonElement>(json)));
    }

    [Fact]
    public void HandlesUnrestrictedValuesAndOwnsJson()
    {
        var any = new BusContract("any", BusShape.Any);
        Assert.Equal(JsonValueKind.Null, any.MessageFrom<object?>(null).ValueKind);
        Assert.Equal("text", any.MessageFrom("text").GetString());
        Assert.Equal(ulong.MaxValue, any.MessageFrom(ulong.MaxValue).GetUInt64());
        Assert.Throws<ArgumentException>(() => any.MessageFrom(default(JsonElement)));
        Assert.Throws<NotSupportedException>(() => any.MessageFrom<Action>(() => { }));

        var objectContract = new BusContract("object", BusShape.Object(("", BusShape.Any)));
        var message = objectContract.Message(("", new object?[] { null, false, new { nested = new[] { 1, 2 } } }));
        var array = message.GetProperty("");
        Assert.Equal(JsonValueKind.Null, array[0].ValueKind);
        Assert.False(array[1].GetBoolean());
        Assert.Equal(2, array[2].GetProperty("nested")[1].GetInt32());

        using (var document = JsonDocument.Parse("""[1e400,{},null]"""))
            message = any.MessageFrom(document.RootElement);
        Assert.Equal("1e400", message[0].GetRawText());
    }

    [Fact]
    public async Task ValidatesStructuredStateEventsRequestsAndReplies()
    {
        await using var host = new ScreenFixture(typeof(Reader));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("bus-reader");
            var bus = Reader.Messages;
            var request = new BusContract("lookup", BusShape.Array(BusShape.String));
            var equivalent = new BusContract("lookup", BusShape.Array(BusShape.String));
            var reply = new BusContract("result", BusShape.String.Nullable());
            var data = request.MessageFrom(new[] { "one" });
            var wrong = JsonSerializer.SerializeToElement(new[] { 1 });
            JsonElement? delivered = null;
            bus.Subscribe(equivalent, message => delivered = message);
            bus.Handle(equivalent, reply, _ => reply.MessageFrom<string?>(null));

            Assert.Throws<ArgumentException>(() => bus.Publish(request, wrong));
            Assert.Throws<ArgumentException>(() => bus.Set(request, wrong));
            Assert.Throws<ArgumentException>(() => bus.Send(request, reply, wrong));
            Assert.Throws<InvalidOperationException>(() => bus.Get(new("lookup", BusShape.Array(BusShape.Any))));
            Assert.Throws<InvalidOperationException>(() => bus.Send(request, new("result", BusShape.String), data));
            Assert.Null(delivered);
            Assert.Null(bus.Get(equivalent));

            bus.Publish(request, data);
            Assert.Equal("one", delivered!.Value[0].GetString());
            bus.Set(request, data);
            Assert.Equal("one", bus.Get(equivalent)!.Value[0].GetString());
            Assert.Equal(JsonValueKind.Null, bus.Send(request, reply, data)!.Value.ValueKind);

            var broken = new BusContract("broken", BusShape.Null);
            bus.Handle(broken, reply, _ => wrong);
            Assert.Null(bus.Send(broken, reply, broken.MessageFrom<object?>(null)));
            var failure = Assert.Single(host.Errors);
            Assert.Equal("bus-reader", failure.Id);
            Assert.IsType<ArgumentException>(failure.Error);
            host.Errors.Clear();
        });
    }

    [Fact]
    public async Task DispatchingPreparedRequestsStaysWithinAllocationBudget()
    {
        await using var host = new ScreenFixture(typeof(Reader));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("bus-reader");
            var bus = Reader.Messages;
            BusContract request = new("request", BusShape.Integer);
            BusContract reply = new("reply", BusShape.Integer);
            var message = request.MessageFrom(42);
            int calls = 0;
            bus.Handle(request, reply, data =>
            {
                calls++;
                return data;
            });
            for (int i = 0; i < 100; i++) bus.Send(request, reply, message);

            const int requests = 1000;
            calls = 0;
            JsonElement? answer = null;
            long time = Stopwatch.GetTimestamp();
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < requests; i++) answer = bus.Send(request, reply, message);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            double ms = Stopwatch.GetElapsedTime(time).TotalMilliseconds / requests;
            double bytesPerRequest = bytes / (double)requests;
            output.WriteLine($"Bus dispatch: {bytesPerRequest:F1} B/request, {ms:F3} ms/request");
            Assert.Equal(requests, calls);
            Assert.Equal(42, answer!.Value.GetInt32());
            Assert.Equal(0, bytes);
        });
    }

    [Fact]
    public async Task RetainedMessageDoesNotKeepWriterAssemblyAlive()
    {
        await using var host = new ScreenFixture(typeof(Reader));
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "Writer.dll");
            File.Copy(typeof(Writer).Assembly.Location, path);
            var (context, data) = await host.Screen.InvokeAsync(() => LoadAndReleaseWriter(host, path));
            await host.Screen.InvokeAsync(() => Assert.Empty(host.Screen.BusEntries));
            for (int i = 0; i < 10 && context.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.False(context.IsAlive);
            Assert.Equal("writer", data.GetProperty("payload").GetProperty("Name").GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Context, JsonElement Data) LoadAndReleaseWriter(ScreenFixture host, string path)
    {
        var context = new Catalog.PluginAssembly(path, false);
        var assembly = context.ReadAssembly(path);
        host.Manager.Register(new(assembly.GetType(typeof(Writer).FullName!, true)!));
        host.Manager.Load("bus-reader");
        host.Manager.Load("bus-writer");
        var contract = new BusContract("values", BusShape.Object(("payload", BusShape.Any)));
        var data = Reader.Messages.Get(contract)!.Value;
        host.Manager.Unregister("bus-writer");
        context.Unload();
        Assert.Null(Reader.Messages.Get(contract));
        return (new(context), data);
    }
}

internal sealed record WriterMessage(PluginBusTests.Writer.Payload payload);

[JsonSerializable(typeof(WriterMessage))]
internal partial class WriterJson : JsonSerializerContext;
