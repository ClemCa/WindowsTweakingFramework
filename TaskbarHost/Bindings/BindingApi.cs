using System.Reflection;
using System.Text.Json;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;

// Shared by the generator and dispatcher. Only these members can be called over the pipe.
internal static class BindingApi
{
    internal static readonly Type[] Types = [.. typeof(Plugin).Assembly.GetExportedTypes()
        .Where(t => !t.IsGenericType && !t.IsByRefLike && t != typeof(PluginAttribute) && t != typeof(WindowsTweakingFramework.Hosting.PluginLauncher)
            && t != typeof(PluginExecutable) && t != typeof(DesktopPlugin) && t != typeof(PluginPermissions)
            && t != typeof(ClockExtensions) && !t.IsAssignableTo(typeof(Delegate))),
        typeof(PixelCanvas), typeof(IDisposable), typeof(Signal<JsonElement>), typeof(Contributions<Func<JsonElement, JsonElement>>),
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

    internal static string Name(Type t) => t.IsArray ? Name(t.GetElementType()!) + "[]" :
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
        internal bool Static => Member is ConstructorInfo or FieldInfo or MethodInfo { IsStatic: true };
        internal bool DelegateProperty => Member is MethodInfo m && m.ReturnType.IsAssignableTo(typeof(Delegate));
        internal string Key => Name(Owner) + "." + Member.Name + "(" +
            string.Join(",", Parameters.Select(p => Name(p.ParameterType))) + ")";
    }

    internal static readonly Dictionary<string, Operation> Operations = Types.Where(t => !t.IsEnum)
        .SelectMany(Members).ToDictionary(op => op.Key);

    private static bool Supported(Type t)
    {
        if (System.Nullable.GetUnderlyingType(t) is { } value) return Supported(value);
        t = WireType(t);
        // The local clock uses DateTime signals and .NET task callbacks.
        if (t == typeof(ClockSource)) return false;
        if (Element(t) is { } element) return Supported(element);
        if (t.IsAssignableTo(typeof(Delegate)) || IsTask(t) ||
            t.IsGenericType && t.GetGenericTypeDefinition() == typeof(ValueTuple<,>))
            return t.GenericTypeArguments.All(Supported);
        return t == typeof(void) || t.IsPrimitive || t == typeof(string) || t == typeof(JsonElement) ||
            t == typeof(CancellationToken) || Types.Contains(t);
    }

    private static IEnumerable<Operation> Members(Type t)
    {
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Static))
            if (Supported(f.FieldType)) yield return new(t, f, [], f.FieldType);

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        var methods = t.GetMethods(flags).Concat(t.IsInterface
            ? t.GetInterfaces().SelectMany(i => i.GetMethods()) : []).Distinct();
        foreach (var member in methods.Cast<MethodBase>().Concat(t.IsAbstract || t == typeof(PixelCanvas) ? [] : t.GetConstructors()))
        {
            if (!member.IsPublic && !(t == typeof(Plugin) && (member.IsFamily || member.IsFamilyOrAssembly))) continue;
            if (member.DeclaringType == typeof(object) || member.Name is "Equals" or "GetHashCode" or "ToString"
                or "Deconstruct" or "<Clone>$" or "Initialize" or "Finalize" ||
                member.Name.StartsWith("op_") && member.Name != "op_Implicit" ||
                t == typeof(Plugin) && member.Name is "Dispose" or "PostAsync" ||
                t == typeof(PluginBus) && member.Name is "SendAsync" or "InvokeAsync" ||
                // The wire protocol cannot return a deferred UI handle from a callback.
                t == typeof(UI) && member.Name == nameof(UI.OnDemand) ||
                member.Name.StartsWith("remove_")) continue;
            var m = member;
            if (m is MethodInfo setter && setter.ReturnParameter.GetRequiredCustomModifiers()
                .Contains(typeof(System.Runtime.CompilerServices.IsExternalInit))) continue;
            if (member is MethodInfo { IsGenericMethodDefinition: true } generic)
            {
                if (generic.GetGenericArguments().Length != 1) continue;
                m = generic.MakeGenericMethod(generic.Name is "Contribute" or "ContributionType"
                    ? typeof(Func<JsonElement, JsonElement>) : typeof(JsonElement));
            }
            Type result = m is MethodInfo method ? method.ReturnType : t;
            if (!Supported(result) || !m.GetParameters().All(p => Supported(p.ParameterType))) continue;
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
