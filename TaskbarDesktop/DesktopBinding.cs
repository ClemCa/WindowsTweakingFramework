using System.IO.Pipes;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using WindowsTweakingFramework.Hosting;
using static BindingApi;
using PixelCanvas = BindingApi.PixelCanvas;

namespace TaskbarDesktop;

// Runs only inside the dedicated, approved desktop process. Menu and drawing
// callbacks need a result before returning to the desktop message loop.
internal sealed class DesktopBinding(bool node) : WireSession(node), IDisposable
{
    private readonly SynchronizationContext ui = SynchronizationContext.Current!;
    private readonly Channel<JsonElement> messages = Channel.CreateBounded<JsonElement>(8);
    private readonly CancellationTokenSource stopping = new();
    private readonly AnonymousPipeServerStream input = new(PipeDirection.Out, HandleInheritability.Inheritable);
    private readonly AnonymousPipeServerStream output = new(PipeDirection.In, HandleInheritability.Inheritable);
    private StreamWriter writer = null!;
    private RuntimeProcess? process;
    private int depth;

    internal static DesktopBinding? Open(Assembly assembly, DesktopPlugin plugin)
    {
        var resources = assembly.GetManifestResourceNames();
        bool node = resources.Contains("wtf.desktop.mjs");
        if (!node && !resources.Contains("wtf.desktop.exe")) return null;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) throw new PlatformNotSupportedException();
        var session = new DesktopBinding(node);
        try
        {
            // The supervisor installs each approved hash in its own directory.
            // Always materialize the embedded bytes from the verified assembly.
            var folder = Path.GetDirectoryName(assembly.Location)!;
            string Extract(string resource, string name)
            {
                var path = Path.Combine(folder, name);
                using var source = assembly.GetManifestResourceStream(resource) ?? throw new InvalidDataException(resource);
                using var file = File.Create(path);
                source.CopyTo(file);
                return path;
            }
            if (node)
            {
                Directory.CreateDirectory(Path.Combine(folder, "dist"));
                File.WriteAllText(Path.Combine(folder, "dist", "package.json"), """{"type":"module"}""");
                foreach (string module in new[] { "index.js", "api.js", "runtime.js" })
                    Extract("wtf.sdk." + module, Path.Combine("dist", module));
            }
            string extension = node ? ".mjs" : ".exe";
            var entry = Extract("wtf.desktop" + extension, "entry" + extension);
            session.process = RuntimeProcess.StartPlugin(entry, node, folder, session.input, session.output);
            session.writer = new(session.input, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            _ = Task.Run(session.ReadAsync);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Framework.Require(plugin.Id, session.Receive(timeout.Token).GetProperty("apiVersion").GetInt32());
            session.Callback(0, [session.Export(plugin, typeof(DesktopPlugin))]);
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    private async Task ReadAsync()
    {
        try
        {
            using var reader = new StreamReader(output);
            while (await reader.ReadLineAsync(stopping.Token) is { } line)
            {
                var message = JsonSerializer.Deserialize<JsonElement>(line);
                if (message.TryGetProperty("cancel", out var cancel))
                    ui.Post(_ => Cancel(cancel.GetInt32()), null);
                else if (message.TryGetProperty("post", out var id))
                    ui.Post(_ => { if (!stopping.IsCancellationRequested) Callback(id.GetInt32(), []); }, null);
                else await messages.Writer.WriteAsync(message, stopping.Token);
            }
        }
        catch (Exception e) { messages.Writer.TryComplete(e); }
        finally
        {
            messages.Writer.TryComplete();
            if (!stopping.IsCancellationRequested) ui.Post(_ => Application.ExitThread(), null);
        }
    }

    private JsonElement Receive(CancellationToken token) =>
        messages.Reader.ReadAsync(token).AsTask().GetAwaiter().GetResult();

    private JsonElement Callback(int callback, object?[] args)
    {
        if (depth >= 32) throw new InvalidDataException("Too many nested desktop callbacks.");
        depth++;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            writer.WriteLine(JsonSerializer.Serialize(new { callback, args, release = ExpiredCallbacks() }));
            while (true)
            {
                var message = Receive(timeout.Token);
                if (!message.TryGetProperty("call", out var name))
                {
                    if (message.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetString());
                    return message.GetProperty("value");
                }
                try
                {
                    var value = Dispatch(Operations[name.GetString()!], message);
                    writer.WriteLine(JsonSerializer.Serialize(new { value }));
                }
                catch (Exception e) { writer.WriteLine(JsonSerializer.Serialize(new { error = e.GetBaseException().Message })); }
            }
        }
        finally { depth--; }
    }

    private object? Dispatch(Operation op, JsonElement message)
    {
        if (message.TryGetProperty("release", out var release) && release.ValueKind == JsonValueKind.Array)
            foreach (var id in release.EnumerateArray()) references.Remove(id.GetInt32());
        var instance = op.Static ? null : references[message.GetProperty("target").GetInt32()];
        if (!op.Static && !op.Owner.IsInstanceOfType(instance)) throw new InvalidDataException("Wrong receiver.");
        var args = message.GetProperty("args");
        if (instance is DrawContext area && op.Parameters.FirstOrDefault()?.ParameterType ==
            typeof(Action<WindowsTweakingFramework.Drawing.PixelCanvas>))
        {
            area.Pixels(canvas =>
            {
                var proxy = new PixelCanvas(canvas.Width, canvas.Height);
                var handle = Export(proxy, typeof(PixelCanvas));
                int key = next;
                try
                {
                    Callback(args[0].GetInt32(), [handle]);
                    proxy.Buffer.CopyTo(canvas.Pixels);
                }
                finally { references.Remove(key); }
            });
            return null;
        }
        var result = InvokeRequest(op, instance, message, stopping.Token);
        if (!IsTask(op.Return)) return Export(result, op.Return);
        var task = result as Task ?? (Task)op.Return.GetMethod("AsTask")!.Invoke(result, null)!;
        Complete(task, Result(op.Return), message.GetProperty("complete").GetInt32());
        return null;
    }

    private async void Complete(Task task, Type type, int id)
    {
        await Task.Yield();
        object? value = null;
        string? error = null;
        try
        {
            await task;
            if (type != typeof(void)) value = Export(task.GetType().GetProperty("Result")!.GetValue(task), type);
        }
        catch (Exception e) { error = e.Message; }
        if (!stopping.IsCancellationRequested) Callback(id, [value, error]);
    }

    protected override Delegate Bind(int id, Type type)
    {
        var lease = new CallbackLease(id, expired);
        var invoke = type.GetMethod("Invoke")!;
        var args = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
        object? DispatchCallback(object?[] values) => Import(Callback(lease.Id,
            values.Select((v, i) => Export(v, args[i].Type)).ToArray()), invoke.ReturnType);
        var call = Expression.Invoke(Expression.Constant((Func<object?[], object?>)DispatchCallback),
            Expression.NewArrayInit(typeof(object), args.Select(p => Expression.Convert(p, typeof(object)))));
        return Expression.Lambda(type, invoke.ReturnType == typeof(void) ? call : Expression.Convert(call, invoke.ReturnType),
            args).Compile();
    }

    public void Dispose()
    {
        stopping.Cancel();
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) process?.Dispose();
        input.Dispose();
        output.Dispose();
        stopping.Dispose();
    }
}
