using System.Text.Json;
using System.Diagnostics;
using Xunit.Abstractions;

namespace WindowsTweakingFramework.Tests;

// Other suites deliberately force full collections during assembly unload tests.
[CollectionDefinition("Screen measurements", DisableParallelization = true)]
public sealed class ScreenMeasurements { }

[Collection("Screen measurements")]
public class InteropTests(ITestOutputHelper output)
{
    [Plugin("base")]
    public sealed class Base : Plugin
    {
        internal static IBar Bar = null!;
        internal static IWidget Widget = null!;
        internal static PluginBus Messages = null!;
        public override void Initialize()
        {
            Messages = Bus;
            Bar = Desktop.Bar("bar", Edge.Bottom, 40);
            Bar.Visible = false;
            Widget = Bar.Region("tray", UI.Auto).Widget("text", _ => UI.Text("test"));
            Widget.Layout.RequestWidth(20);
            Contribute("feature", "value");
        }
    }

    [Plugin("first")]
    public sealed class First : Plugin
    {
        internal static First Instance = null!;
        internal PluginBus Messages => Bus;
        internal IBar Bar => Desktop.GetBar("bar");
        internal Contribution<string> Feature => ContributionType<string>("feature").Get().Single();
        internal int Calls;
        internal IDisposable Watch = null!;
        internal Task Pending = Task.CompletedTask;
        internal readonly TaskCompletionSource<int> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Initialize()
        {
            Instance = this;
            Watch = Desktop.WhenAvailable("bar", bar =>
            {
                bar.Thickness = 50;
                Bus.Handle(new("attached"), new("attached"), message => message);
                Bus.Subscribe(new("change"), _ => Desktop.GetBar("bar").Order = 17);
                Bus.Subscribe(new("work"), _ => Pending = RunAsync(_ => Result.Task, n => Bar.Order = n));
                Desktop.WhenAvailable("bar", "tray", region =>
                {
                    Calls++;
                    region.Order = 4;
                });
            });
        }

        internal async Task CheckAsync()
        {
            int thread = Environment.CurrentManagedThreadId;
            await Task.Yield();
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
            await RunAsync(_ => Task.FromResult(Environment.CurrentManagedThreadId), worker =>
            {
                Assert.NotEqual(thread, worker);
                Assert.Equal(thread, Environment.CurrentManagedThreadId);
                Bar.Order = 8;
            });
        }
    }

    [Plugin("second")]
    public sealed class Second : Plugin
    {
        public override void Initialize()
        {
            var bar = Desktop.GetBar("bar");
            bar.Thickness = 60;
            ((IWidget)bar.GetRegion("tray").GetItem("text")).Layout.RequestWidth(80);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LayersRestoreLatestUnderlyingValues(bool firstOut)
    {
        await using var host = new ScreenFixture(typeof(Base), typeof(First), typeof(Second));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("base");
            host.Manager.Load("first");
            Assert.False(Base.Bar.Visible);
            Assert.Equal(4, Base.Bar.GetRegion("tray").Order);
            Assert.Throws<InvalidOperationException>(First.Instance.Bar.Remove);
            host.Manager.Load("second");
            Base.Bar.Thickness = 42;
            Base.Widget.Layout.RequestWidth(22);
            Assert.Equal(60, Base.Bar.Thickness);
            Assert.Equal((Length)80, Base.Widget.Layout.RequestedWidth);
            host.Manager.Unload(firstOut ? "first" : "second");
            Assert.Equal(firstOut ? 60 : 50, Base.Bar.Thickness);
            host.Manager.Unload(firstOut ? "second" : "first");
            Assert.Equal(42, Base.Bar.Thickness);
            Assert.Equal((Length)22, Base.Widget.Layout.RequestedWidth);
            Assert.Equal(0, Base.Bar.GetRegion("tray").Order);
        });
    }

    [Fact]
    public async Task StackedWatchesReattachOnceAndDisposeTogether()
    {
        await using var host = new ScreenFixture(typeof(First), typeof(Base));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("first");
            for (int i = 1; i <= 3; i++)
            {
                host.Manager.Load("base");
                Assert.Equal(i, First.Instance.Calls);
                Assert.Equal(50, Base.Bar.Thickness);
                if (i < 3) host.Manager.Unload("base");
            }
            First.Instance.Watch.Dispose();
            Assert.Empty(host.Screen.BusEntries);
            Assert.Equal(40, Base.Bar.Thickness);
            Assert.Equal(0, Base.Bar.GetRegion("tray").Order);
        });
    }

    [Fact]
    public async Task DetachedWorkerResultCannotEscapeIntoPluginLifetime()
    {
        await using var host = new ScreenFixture(typeof(First), typeof(Base));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("base");
            host.Manager.Load("first");
            BusContract work = new("work");
            Base.Messages.Publish(work, work.Message());
            First.Instance.Watch.Dispose();
            First.Instance.Result.SetResult(29);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            First.Instance.Pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await host.Screen.InvokeAsync(() => Assert.Equal(0, Base.Bar.Order));
    }

    [Fact]
    public async Task LaterBusWritesEndWithTheirAttachment()
    {
        await using var host = new ScreenFixture(typeof(First), typeof(Base));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("base");
            host.Manager.Load("first");
            BusContract change = new("change");
            Base.Messages.Publish(change, change.Message());
            Assert.Equal(17, Base.Bar.Order);
            First.Instance.Watch.Dispose();
            Assert.Equal(0, Base.Bar.Order);
        });
    }

    [Fact]
    public async Task DeliveryUsesOriginalSubscribersAndSkipsWithdrawnCallbacks()
    {
        await using var host = new ScreenFixture(typeof(Base));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("base");
            var bus = Base.Messages;
            BusContract topic = new("updates");
            var message = topic.Message();
            List<string> calls = [];
            IDisposable first = null!, second = null!;
            first = bus.Subscribe(topic, _ =>
            {
                calls.Add("first");
                first.Dispose();
                second.Dispose();
                bus.Subscribe(topic, _ => calls.Add("new"));
            });
            second = bus.Subscribe(topic, _ => calls.Add("second"));
            bus.Subscribe(topic, _ => calls.Add("third"));
            bus.Publish(topic, message);
            Assert.Equal(["first", "third"], calls);
            bus.Publish(topic, message);
            Assert.Equal(["first", "third", "third", "new"], calls);
        });
    }

    [Theory]
    [InlineData(2)]
    [InlineData(9)]
    [InlineData(129)]
    public void ContractValidationMatchesNamesAcrossDeclarationOrders(int count)
    {
        var fields = Enumerable.Range(0, count).Select(i => ($"field{i}", BusField.Integer)).ToArray();
        BusContract writer = new("values", fields);
        BusContract reader = new("values", fields.Reverse().ToArray());
        var values = Enumerable.Range(0, count).Select(i => ($"field{i}", (object?)i)).ToArray();
        Assert.True(reader.Accepts(writer));
        Assert.Equal(0, reader.Validate(writer.Message(values)).GetProperty("field0").GetInt32());
        values[^1] = values[0];
        Assert.Throws<ArgumentException>(() => writer.Message(values));
    }

    [Fact]
    public async Task BusChecksBothEndsAndReleasesOwners()
    {
        await using var host = new ScreenFixture(typeof(First), typeof(Base));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("base");
            host.Manager.Load("first");
            var a = Base.Messages;
            var b = First.Instance.Messages;
            BusContract schema = new("count", ("n", BusField.Integer));
            BusContract equivalent = new("count", ("n", BusField.Integer));
            var one = schema.Message(("n", 1));
            var two = equivalent.Message(("n", 2));
            int calls = 0;
            b.Subscribe(equivalent, _ => calls++);
            b.Handle(equivalent, schema, data => data);
            Assert.Throws<InvalidOperationException>(() => a.Get(new("count", ("n", BusField.String))));
            foreach (var json in new[] { "{}", """{"n":1,"n":2}""", """{"n":"1"}""", """{"n":1,"x":2}""" })
                Assert.Throws<ArgumentException>(() => a.Publish(schema, JsonSerializer.Deserialize<JsonElement>(json)));
            a.Publish(schema, one);
            Assert.Equal(1, a.Send(schema, equivalent, one)!.Value.GetProperty("n").GetInt32());
            a.Set(schema, one);
            b.Set(schema, two);
            Assert.Equal(2, a.Get(schema)!.Value.GetProperty("n").GetInt32());
            host.Manager.Unload("first");
            a.Publish(schema, one);
            Assert.Equal(1, calls);
            Assert.Null(a.Send(schema, equivalent, one));
            Assert.Equal(1, a.Get(schema)!.Value.GetProperty("n").GetInt32());
        });
    }

    [Fact]
    public async Task CallbackErrorsBelongToTheirRegistrants()
    {
        await using var host = new ScreenFixture(typeof(First), typeof(Base));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("base");
            host.Manager.Load("first");
            Assert.False(First.Instance.Feature.TryInvoke(_ => throw new Exception("consumer")));
            First.Instance.Messages.Subscribe(new("event"), _ => throw new Exception("subscriber"));
            Base.Messages.Publish(new("event"), JsonSerializer.SerializeToElement(new { }));
            First.Instance.Bar.VisibleWhen = _ => throw new Exception("predicate");
            Assert.False(Base.Bar.VisibleWhen!(host.Screen.Monitor));
            Assert.Equal(["first", "first", "first"], host.Errors.Select(e => e.Id));
            host.Errors.Clear();
            host.Manager.Unload("first");
            Assert.Null(Base.Bar.VisibleWhen);
        });
    }

    [Fact]
    public async Task WrappedPredicateSurvivesCollectionUntilItsScopeEnds()
    {
        await using var host = new ScreenFixture(typeof(Base), typeof(First));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("base");
            host.Manager.Load("first");
            var bar = First.Instance.Bar;
            bar.VisibleWhen = _ => false;
            var previous = bar.VisibleWhen!;
            bar.VisibleWhen = monitor => previous(monitor);
            GC.Collect();
            Assert.False(Base.Bar.VisibleWhen!(host.Screen.Monitor));
            var snapshot = Base.Bar.VisibleWhen!;
            host.Manager.Unload("first");
            Assert.True(snapshot(host.Screen.Monitor));
        });
    }

    [Fact]
    public async Task AwaitReturnsToScreenAndOtherThreadsCannotUseHandles()
    {
        await using var host = new ScreenFixture(typeof(First), typeof(Base));
        Task work = null!;
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("first");
            host.Manager.Load("base");
            work = First.Instance.CheckAsync();
        });
        await work.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<InvalidOperationException>(() => Base.Bar.Order);
        Assert.Throws<InvalidOperationException>(() => Base.Messages.Get(new("event")));
        await host.Screen.InvokeAsync(() => Assert.Equal(8, Base.Bar.Order));
    }

    [Fact]
    public async Task MeasureScreenOperations()
    {
        await using var host = new ScreenFixture(typeof(First), typeof(Base), typeof(Second));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("base");
            host.Manager.Load("first");
            var bar = Base.Bar;
            Measure("Layered writes", i => bar.Thickness = 40 + i % 2, 0);
            Assert.Equal(50, bar.Thickness);
            BusContract count = new("count", ("n", BusField.Integer));
            BusContract other = new("count", ("n", BusField.Integer));
            var message = count.Message(("n", 1));
            var bus = Base.Messages;
            int calls = 0;
            First.Instance.Messages.Subscribe(other, _ => calls++);
            First.Instance.Messages.Handle(other, other, value => value);
            bus.Set(count, message);
            Measure("State read", _ => bus.Get(count), 0);
            Measure("State write", _ => bus.Set(count, message), 0);
            Measure("Publish", _ => bus.Publish(count, message), 0);
            Assert.Equal(11000, calls);
            Measure("Request", _ => bus.Send(count, count, message), 0);
            Measure("Desktop lookup", _ => First.Instance.Bar.GetRegion("tray"), 80);
            host.Manager.Load("second");
            Measure("Reload extension", _ =>
            {
                host.Manager.Unload("second");
                host.Manager.Load("second");
            }, 4096, iterations: 200);
        });
    }

    private void Measure(string name, Action<int> operation, int budget, int iterations = 10000)
    {
        for (int i = 0; i < iterations / 10; i++) operation(i);
        long start = GC.GetAllocatedBytesForCurrentThread();
        long time = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++) operation(i);
        double ns = Stopwatch.GetElapsedTime(time).TotalNanoseconds / iterations;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        double bytes = allocated / (double)iterations;
        output.WriteLine($"{name}: {bytes:0.####} B/op, {ns:F0} ns/op");
        if (bytes > budget)
            output.WriteLine($"WARNING: {name} exceeded {budget} B/op ({allocated} bytes across {iterations} operations).");
    }
}
