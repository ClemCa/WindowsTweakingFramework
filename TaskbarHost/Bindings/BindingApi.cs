using System.Reflection;
using System.Text.Json;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using Color = WindowsTweakingFramework.Drawing.Color;

// Shared by the generator and dispatcher. Only these members can be called over the pipe.
internal static class BindingApi
{
    internal static readonly Type[] Types = [.. typeof(Plugin).Assembly.GetExportedTypes()
        .Where(t => !t.IsGenericType && !t.IsByRefLike && t != typeof(PluginAttribute) && t != typeof(WindowsTweakingFramework.Hosting.PluginLauncher)
            && t != typeof(PluginExecutable) && t != typeof(PluginPermissions)
            && t != typeof(ClockExtensions) && !t.IsAssignableTo(typeof(Delegate))),
        typeof(PixelCanvas), typeof(IDisposable), typeof(Signal<JsonElement>), typeof(IReadOnlySignal<DateTime>),
        typeof(IReadOnlySignal<IReadOnlyList<ThemeInfo>>), typeof(Contributions<Func<JsonElement, JsonElement>>),
        typeof(Contribution<Func<JsonElement, JsonElement>>)];

    // A ref struct can't be boxed or retained by a remote callback.
    internal sealed class PixelCanvas(int width, int height)
    {
        internal readonly Color[] Buffer = new Color[checked(width * height)];
        public int Width => width;
        public int Height => height;
        public Color this[int x, int y]
        {
            get => Buffer[Offset(x, y)];
            set => Buffer[Offset(x, y)] = value;
        }
        public void SetPixel(int x, int y, Color color) => this[x, y] = color;
        public void SetPixels(Color[] pixels) => pixels.AsSpan().CopyTo(Buffer);
        private int Offset(int x, int y) => (uint)x < width && (uint)y < height
            ? y * width + x : throw new ArgumentOutOfRangeException();
    }

    internal static Type WireType(Type t) => t == typeof(WindowsTweakingFramework.Drawing.PixelCanvas) ? typeof(PixelCanvas) : t;

    internal static string Name(Type t) => t == typeof(IReadOnlySignal<DateTime>) ? "ClockSignal" :
        t == typeof(IReadOnlySignal<IReadOnlyList<ThemeInfo>>) ? "ThemeListSignal" :
        t.IsArray ? Name(t.GetElementType()!) + "[]" :
        t.IsGenericType ? t.Name.Split('`')[0] + "<" + string.Join(",", t.GetGenericArguments().Select(Name)) + ">" : t.Name;

    internal static Type? Element(Type t) => t.IsArray ? t.GetElementType() :
        t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ||
        t.GetGenericTypeDefinition() == typeof(IEnumerable<>) || t.GetGenericTypeDefinition() == typeof(ReadOnlySpan<>) ||
        t.GetGenericTypeDefinition() == typeof(ReadOnlyMemory<>)) ? t.GenericTypeArguments[0] : null;

    internal static bool IsTask(Type t) => t.IsAssignableTo(typeof(Task)) || t == typeof(ValueTask) ||
        t.IsGenericType && t.GetGenericTypeDefinition() == typeof(ValueTask<>);

    internal static Type Result(Type t) => IsTask(t) ? t.GenericTypeArguments.FirstOrDefault() ?? typeof(void) : t;

    internal sealed record Operation(Type Owner, MemberInfo Member, ParameterInfo[] Parameters, Type Return)
    {
        internal bool Static => Member.DeclaringType != typeof(ClockExtensions) &&
            Member is ConstructorInfo or FieldInfo or MethodInfo { IsStatic: true };
        internal bool DelegateProperty => Member is MethodInfo m && m.ReturnType.IsAssignableTo(typeof(Delegate));
        internal bool Copy => Member is MethodInfo m && m.ReturnParameter.GetRequiredCustomModifiers()
            .Contains(typeof(System.Runtime.CompilerServices.IsExternalInit));
        internal string Key => Name(Owner) + "." + Member.Name + "(" +
            string.Join(",", Parameters.Select(p => Name(p.ParameterType))) + ")";
    }

    internal static readonly Dictionary<string, Operation> Operations = Types.Where(t => !t.IsEnum)
        .SelectMany(Members).ToDictionary(op => op.Key);

    private static bool Supported(Type t)
    {
        if (System.Nullable.GetUnderlyingType(t) is { } value) return Supported(value);
        t = WireType(t);
        if (t == typeof(TimeSpan) || t == typeof(DateTime) || t == typeof(DateOnly) || t == typeof(Stream) ||
            t == typeof(Exception) || t == typeof(object)) return true;
        if (Element(t) is { } element) return Supported(element);
        if (t.IsAssignableTo(typeof(Delegate)) || IsTask(t) ||
            t.IsGenericType && t.IsAssignableTo(typeof(System.Runtime.CompilerServices.ITuple)))
            return t.GenericTypeArguments.All(Supported);
        return t == typeof(void) || t.IsPrimitive || t == typeof(string) || t == typeof(JsonElement) ||
            t == typeof(CancellationToken) || Types.Contains(t);
    }

    private static IEnumerable<Operation> Members(Type t)
    {
        if (t == typeof(Plugin))
        {
            var every = typeof(ClockExtensions).GetMethod("Every", [typeof(ClockSource), typeof(TimeSpan), typeof(Func<CancellationToken, Task>)])!;
            yield return new(t, every, every.GetParameters()[1..], typeof(IDisposable));
        }
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (!Supported(f.FieldType)) throw new NotSupportedException($"{t.Name}.{f}");
            yield return new(t, f, [], f.FieldType);
        }

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var methods = t.GetMethods(flags).Concat(t.IsInterface
            ? t.GetInterfaces().SelectMany(i => i.GetMethods()) : []).Distinct();
        foreach (var member in methods.Cast<MethodBase>().Concat(t.IsAbstract || t == typeof(PixelCanvas) ? [] : t.GetConstructors()))
        {
            if (!member.IsPublic && !((t == typeof(Plugin) || t == typeof(DesktopPlugin)) && (member.IsFamily || member.IsFamilyOrAssembly))) continue;
            if (member.DeclaringType == typeof(object) || member.Name is "Equals" or "GetHashCode" or "ToString"
                or "Deconstruct" or "<Clone>$" or "Initialize" or "Finalize" ||
                member.Name.StartsWith("op_") && member.Name != "op_Implicit" ||
                t == typeof(Plugin) && member.Name is "Dispose" or "PostAsync" ||
                t == typeof(PluginBus) && member.Name == "InvokeAsync" ||
                t == typeof(DesktopPlugin) && member.Name == "Dispose" ||
                t == typeof(BusContract) && member.Name == "MessageFrom" && member.GetParameters().Length == 2 ||
                t == typeof(UI) && member.Name == nameof(UI.OnDemand) && member.GetParameters()[0].ParameterType == typeof(Func<Task<UiNode>>) ||
                member.Name.StartsWith("remove_")) continue;
            var m = member;
            if (m is MethodInfo setter && setter.ReturnParameter.GetRequiredCustomModifiers()
                .Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)))
            {
                if (t.GetProperty(m.Name[4..])?.GetMethod?.IsPublic == true)
                    yield return new(t, m, m.GetParameters(), t);
                continue;
            }
            if (member is MethodInfo { IsGenericMethodDefinition: true } generic)
            {
                if (generic.GetGenericArguments().Length != 1) throw new NotSupportedException(m.ToString());
                m = generic.MakeGenericMethod(generic.Name is "Contribute" or "ContributionType"
                    ? typeof(Func<JsonElement, JsonElement>) : typeof(JsonElement));
            }
            Type result = m is MethodInfo method ? method.ReturnType : t;
            if (!Supported(result) || !m.GetParameters().All(p => Supported(p.ParameterType)))
                throw new NotSupportedException($"{t.Name}.{m}");
            if (result.IsAssignableTo(typeof(Delegate)))
            {
                var invoke = result.GetMethod("Invoke")!;
                yield return new(t, m, invoke.GetParameters(), invoke.ReturnType);
                continue;
            }
            if (m.Name.StartsWith("add_")) result = typeof(IDisposable);
            yield return new(t, m, m.GetParameters(), result);
        }
    }
}
