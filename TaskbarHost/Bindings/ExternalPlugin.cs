using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using WindowsTaskbarFramework;
using WindowsTaskbarFramework.Hosting;

// Each display gets a separate child of the low-integrity runtime. The screen thread
// owns the conversation, including nested calls made from a synchronous callback.
internal sealed class ExternalPlugin(string entry, bool node) : Plugin
{
    private Process? child;
    private BindingSession session = null!;
    private int depth;
    private volatile bool stopped;
    private readonly Channel<JsonElement> messages = Channel.CreateBounded<JsonElement>(8);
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

    internal static PluginRegistration Read(string path)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = manifest.RootElement;
        string? Get(string name) => root.TryGetProperty(name, out var value) ? value.GetString() : null;
        string id = Get("id") ?? throw new InvalidDataException("Missing plugin id.");
        var metadata = new PluginMetadata(id, Get("name") ?? id, Get("author"), Get("description"), Get("version"), Get("website"))
            { ApiVersion = root.GetProperty("apiVersion").GetInt32() };
        Framework.Require(id, metadata.ApiVersion);
        var relative = Get("entry") ?? throw new InvalidDataException("Missing plugin entry.");
        if (Path.IsPathRooted(relative)) throw new InvalidDataException("Expected a relative plugin entry.");
        var file = Path.GetFullPath(relative, Path.GetDirectoryName(path)!);
        bool node = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".js" or ".mjs" or ".cjs" => true,
            ".exe" => false,
            _ => throw new InvalidDataException("Expected an executable or compiled JavaScript entry.")
        };
        if (!File.Exists(file)) throw new FileNotFoundException("Missing plugin entry.", file);
        return new(metadata, () => new ExternalPlugin(file, node));
    }

    public override void Initialize()
    {
        var info = new ProcessStartInfo(node ? "node.exe" : entry)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = PluginDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        if (node) info.ArgumentList.Add(entry);
        child = Process.Start(info) ?? throw new InvalidOperationException($"Failed to start {entry}.");
        session = new(this, Callback, node);
        child.Exited += (_, _) =>
        {
            if (!stopped) _ = Screen.InvokeAsync(() =>
            {
                if (!stopped) Screen.ReportFailure?.Invoke(Id, new IOException($"{entry} exited unexpectedly."));
            });
        };
        child.EnableRaisingEvents = true;
        _ = Task.Run(ReadMessages);
        Exchange(() =>
        {
            var hello = Receive();
            if (hello.GetProperty("apiVersion").GetInt32() != Metadata.ApiVersion)
                throw new InvalidDataException($"{Id}: SDK API version differs from the manifest.");
            Callback(0, [session.Export(this, typeof(Plugin))]);
            return default;
        });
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
        try { await PostAsync(() => Callback(callback, [session.Export(value, type), error])); }
        catch (Exception) when (Stopping.IsCancellationRequested) { }
    }

    private JsonElement Callback(int id, object?[] args) => Exchange(() =>
    {
        Send(new { callback = id, args, release = session.ExpiredCallbacks() });
        while (true)
        {
            var message = Receive();
            if (!message.TryGetProperty("call", out var call))
            {
                if (message.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetString());
                return message.GetProperty("value");
            }
            object? result;
            try { result = session.Invoke(call.GetString()!, message); }
            catch (Exception e) { Send(new { error = e.GetBaseException().Message }); continue; }
            Send(new { value = result });
        }
    });

    private JsonElement Exchange(Func<JsonElement> action)
    {
        if (!Screen.CheckAccess() || stopped || depth >= 64)
            throw new InvalidOperationException("Invalid plugin callback context or recursion depth.");
        using var timeout = depth == 0 ? new Timer(_ =>
        {
            messages.Writer.TryComplete(new TimeoutException($"{Id}: plugin callback exceeded five seconds."));
            Kill();
        }, null, 5000, Timeout.Infinite) : null;
        depth++;
        try { return action(); }
        catch
        {
            if (depth == 1) { stopped = true; Kill(); }
            throw;
        }
        finally { depth--; }
    }

    private void Send(object message) => child!.StandardInput.WriteLine(JsonSerializer.Serialize(message));

    private async Task ReadMessages()
    {
        try
        {
            while (await child!.StandardOutput.ReadLineAsync() is { } line)
            {
                var message = JsonSerializer.Deserialize<JsonElement>(line);
                if (message.TryGetProperty("queryReady", out var ready))
                {
                    int id = ready.GetInt32();
                    _ = Screen.InvokeAsync(() => session.FinishQuery(id));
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
                    _ = PostAsync(() => Callback(id, []));
                }
                else await messages.Writer.WriteAsync(message);
            }
            messages.Writer.TryComplete(new EndOfStreamException($"{Id} closed the plugin pipe or timed out."));
        }
        catch (Exception e) { messages.Writer.TryComplete(e); }
    }

    private JsonElement Receive() => messages.Reader.ReadAsync().AsTask().GetAwaiter().GetResult();

    private void Kill()
    {
        try { child?.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) when (child?.HasExited == true) { }
    }

    public override void Dispose()
    {
        stopped = true;
        session?.StopQueries();
        messages.Writer.TryComplete();
        Kill();
        child?.WaitForExit(1000);
        child?.Dispose();
    }
}
