using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework.Queries;

// One ordered conversation per child. Await pipe traffic on the screen context
// so host operations retain thread affinity without occupying the message pump.
internal sealed class ExternalPlugin(string entry, bool node, int confidenceBudgetMs) : Plugin
{
    private IDisposable? child;
    private Task<int>? exit;
    private BindingSession session = null!;
    private int depth;
    private long immediateDeadline;
    private Task tail = Task.CompletedTask;
    private int queued;
    internal override Task ConfidenceReady => tail;
    private Task initialization = Task.CompletedTask;
    internal override Task Initialization => initialization;
    private CancellationTokenSource? exchange;
    private volatile bool stopped;
    private readonly Channel<JsonElement> messages = Channel.CreateBounded<JsonElement>(8);
    private readonly Channel<string> outgoing = Channel.CreateBounded<string>(8);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> work = new();

    internal Func<CancellationToken, Task<JsonElement>> Computation(int id)
    {
        var source = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!work.TryAdd(id, source)) throw new InvalidDataException("Duplicate computation.");
        return async token =>
        {
            try { return await source.Task.WaitAsync(token).ConfigureAwait(false); }
            finally { work.TryRemove(id, out _); }
        };
    }

    internal static async Task<PluginRegistration> ReadAsync(string path, int confidenceBudgetMs = 50)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) throw new PlatformNotSupportedException();
        bool node = !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        var declaration = await ExecutableProbe.ReadBindingAsync(path, node);
        return new(declaration, () => new ExternalPlugin(path, node, confidenceBudgetMs));
    }

    public override void Initialize()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) throw new PlatformNotSupportedException();
        session = new(this, node);
        var stdin = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        AnonymousPipeServerStream? stdout = null;
        try
        {
            stdout = new(PipeDirection.In, HandleInheritability.Inheritable);
            var process = RuntimeProcess.StartPlugin(entry, node, PluginDirectory, stdin, stdout);
            child = process;
            exit = process.WaitForExitAsync();
        }
        catch
        {
            stdin.Dispose();
            stdout?.Dispose();
            throw;
        }
        _ = exit.ContinueWith(completed =>
        {
            if (!stopped) _ = Screen.InvokeAsync(() =>
            {
                if (!stopped) Fail(new IOException($"{entry} exited unexpectedly."));
            });
        }, TaskScheduler.Default);
        _ = Task.Run(() => WriteMessages(stdin));
        _ = Task.Run(() => ReadMessages(stdout));
        initialization = CallbackAsync(0, [session.Export(this, typeof(Plugin))]);
    }

    internal async Task CompleteAsync(int callback, Task task, Type type)
    {
        object? value = null;
        string? error = null;
        try
        {
            await task.ConfigureAwait(false);
            if (type != typeof(void)) value = task.GetType().GetProperty("Result")!.GetValue(task);
        }
        catch (Exception e) { error = e.Message; }
        try { await PostAsync(() => _ = CallbackAsync(callback, [session.Export(value, type), error])); }
        catch (Exception) when (Stopping.IsCancellationRequested) { }
    }

    internal Task<JsonElement> CallbackAsync(int id, object?[] args, Dictionary<Dependency, long>? reads = null)
    {
        if (!Screen.CheckAccess() || stopped) throw new InvalidOperationException("Invalid plugin callback context.");
        if (queued >= 256)
        {
            var error = new IOException($"{Id}: plugin callback queue full.");
            Fail(error);
            throw error;
        }
        queued++;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = tail;
        tail = done.Task;
        return RunAsync();

        async Task<JsonElement> RunAsync()
        {
            try
            {
                await Task.Yield();
                await previous;
                Stopping.ThrowIfCancellationRequested();
                if (stopped) throw new OperationCanceledException();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Stopping);
                exchange = timeout;
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                if (id == 0)
                {
                    var hello = await messages.Reader.ReadAsync(timeout.Token);
                    if (hello.GetProperty("apiVersion").GetInt32() != Metadata.ApiVersion)
                        throw new InvalidDataException($"{Id}: SDK API version differs from registration.");
                }
                return await NestedAsync(id, args, reads);
            }
            catch (Exception e) when (!stopped)
            {
                Fail(e is OperationCanceledException ? new TimeoutException($"{Id}: plugin callback timed out.", e) : e);
                throw new OperationCanceledException();
            }
            finally
            {
                exchange = null;
                queued--;
                done.TrySetResult();
            }
        }
    }

    private bool handlingCall;
    internal bool CanReplyNow => handlingCall || queued == 0 && depth == 0;

    internal JsonElement Immediate(int id, object?[] args)
    {
        if (stopped || !CanReplyNow || !Screen.CheckAccess())
            throw new InvalidOperationException("Plugin is busy handling another request.");
        long previous = immediateDeadline;
        if (previous == 0) immediateDeadline = Environment.TickCount64 + confidenceBudgetMs;
        try
        {
            var response = NestedAsync(id, args);
            if (!response.IsCompleted) throw new InvalidOperationException("Callback must return immediately.");
            return response.GetAwaiter().GetResult();
        }
        catch (Exception error) { Fail(error); throw; }
        finally { immediateDeadline = previous; }
    }

    private Dictionary<Dependency, long>? collecting;
    internal async Task<JsonElement> NestedAsync(int id, object?[] args, Dictionary<Dependency, long>? reads = null)
    {
        if (depth >= 64) throw new InvalidOperationException("Plugin recursion limit reached.");
        depth++;
        try
        {
            return await DispatchAsync(id, args, reads ?? collecting);
        }
        finally { depth--; }
    }

    private async Task<JsonElement> DispatchAsync(int id, object?[] args, Dictionary<Dependency, long>? reads)
    {
        Send(new { callback = id, args, release = session.ExpiredCallbacks() });
        while (true)
        {
            var message = immediateDeadline != 0 ? ReceiveImmediate() :
                await messages.Reader.ReadAsync(exchange!.Token);
            exchange?.Token.ThrowIfCancellationRequested();
            Stopping.ThrowIfCancellationRequested();
            if (!message.TryGetProperty("call", out var call))
            {
                if (message.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetString());
                return message.GetProperty("value");
            }
            object? result;
            try
            {
                var previous = Dependency.Collecting;
                var previousReads = collecting;
                var previousCall = handlingCall;
                HashSet<Dependency>? sources = reads == null ? null : [];
                ValueTask<object?> pending;
                try
                {
                    collecting = reads;
                    Dependency.Collecting = sources;
                    handlingCall = true;
                    pending = session.InvokeAsync(call.GetString()!, message);
                }
                finally
                {
                    handlingCall = previousCall;
                    collecting = previousReads;
                    Dependency.Collecting = previous;
                    if (sources != null)
                        foreach (var source in sources) reads!.TryAdd(source, source.Version);
                }
                result = pending.IsCompleted || exchange == null ? await pending :
                    await pending.AsTask().WaitAsync(exchange.Token);
            }
            catch (OperationCanceledException) when (exchange?.IsCancellationRequested == true) { throw; }
            catch (Exception e) { Send(new { error = e.GetBaseException().Message }); continue; }
            Send(new { value = result });
        }
    }

    private void Fail(Exception error)
    {
        if (stopped) return;
        StopTransport();
        _ = Screen.InvokeAsync(() =>
        {
            if (Stopping.IsCancellationRequested) return;
            Screen.ReportFailure?.Invoke(Id, error);
            Plugins.Unload(Id);
        });
    }

    private void Send(object message)
    {
        if (!outgoing.Writer.TryWrite(JsonSerializer.Serialize(message)))
            throw new IOException($"{Id}: plugin input pipe unavailable or backed up.");
    }

    private async Task WriteMessages(Stream stdin)
    {
        try
        {
            using var writer = new StreamWriter(stdin, new UTF8Encoding(false)) { AutoFlush = true };
            await foreach (var line in outgoing.Reader.ReadAllAsync())
                await writer.WriteLineAsync(line);
        }
        catch (Exception e) { messages.Writer.TryComplete(e); }
    }

    private async Task ReadMessages(Stream stdout)
    {
        try
        {
            using var reader = new StreamReader(stdout, Encoding.UTF8);
            while (await reader.ReadLineAsync() is { } line)
            {
                var message = JsonSerializer.Deserialize<JsonElement>(line);
                if (message.TryGetProperty("cancel", out var cancel))
                    _ = Screen.InvokeAsync(() => session.Cancel(cancel.GetInt32()));
                else if (message.TryGetProperty("ready", out var ready))
                {
                    int id = ready.GetInt32();
                    _ = Screen.InvokeAsync(() => session.CallbackReady(id));
                }
                else if (message.TryGetProperty("computed", out var computed))
                {
                    if (!work.TryGetValue(computed.GetInt32(), out var source)) continue;
                    if (message.TryGetProperty("error", out var error))
                        source.TrySetException(new InvalidOperationException(error.GetString()));
                    else source.TrySetResult(message.GetProperty("value"));
                }
                else if (message.TryGetProperty("post", out var post))
                {
                    int id = post.GetInt32();
                    _ = PostAsync(() => _ = CallbackAsync(id, []));
                }
                else await messages.Writer.WriteAsync(message);
            }
            messages.Writer.TryComplete(new EndOfStreamException($"{Id} closed the plugin pipe or timed out."));
        }
        catch (Exception e) { messages.Writer.TryComplete(e); }
    }

    private JsonElement ReceiveImmediate()
    {
        // The SDK needs synchronous results. Bound the wait locally even if the
        // thread pool is busy or the child stops reading its input completely.
        long remaining = immediateDeadline - Environment.TickCount64;
        if (remaining > 0)
        {
            if (messages.Reader.TryRead(out var message)) return message;
            var read = messages.Reader.ReadAsync().AsTask();
            if (Task.WaitAny([read], (int)remaining) != -1)
                return read.GetAwaiter().GetResult();
        }
        throw new TimeoutException($"{Id}: plugin exchange exceeded its display time budget.");
    }

    private void StopTransport()
    {
        if (stopped) return;
        stopped = true;
        outgoing.Writer.TryComplete();
        messages.Writer.TryComplete();
        child?.Dispose();
        // Give Windows a short grace period to release the working directory.
        exit?.Wait(20);
    }

    public override void Dispose()
    {
        StopTransport();
        session?.StopCallbacks();
    }
}
