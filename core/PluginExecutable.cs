using System.Text.Json;
using System.Text.RegularExpressions;

namespace WindowsTweakingFramework;

/// <summary>Declares metadata for a standalone taskbar executable.</summary>
public static class PluginExecutable
{
    internal const string DescribeArgument = "--taskbar-describe";
    internal const string DesktopPermission = "desktop";

    /// <summary>
    /// Call at the start of Main. Returns false after writing the registration response;
    /// when it returns false, exit without starting the application.
    /// </summary>
    public static bool Request(string id, string name, string version, PluginPermissions permissions)
    {
        if (Environment.GetCommandLineArgs() is not [_, DescribeArgument])
            return true;

        Describe(id, name, version, permissions);
        using var output = Console.OpenStandardOutput();
        using var json = new Utf8JsonWriter(output);
        json.WriteStartObject();
        json.WriteString("id", id);
        json.WriteString("name", name);
        json.WriteString("version", version);
        json.WriteString("permissions", DesktopPermission);
        json.WriteEndObject();
        json.Flush();
        output.Flush();
        return false;
    }

    internal static PluginAttribute Describe(string id, string name, string version, PluginPermissions permissions)
    {
        if (!Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9._-]{0,63}\z") || id.StartsWith("core.", StringComparison.Ordinal))
            throw new InvalidDataException("Expected a valid, non-reserved executable plugin ID.");
        if (!Regex.IsMatch(name, @"\A[\p{L}\d][\p{L}\d ._-]{0,79}\z"))
            throw new InvalidDataException("Expected a valid executable plugin name.");
        if (version.Length > 64 || version.Any(c => !char.IsAsciiDigit(c) && c != '.') ||
            !Version.TryParse(version, out _))
            throw new InvalidDataException("Expected a numeric executable plugin version such as 1.0.");
        if (permissions != PluginPermissions.Desktop)
            throw new InvalidDataException("Executable plugins must request desktop permissions.");
        return new PluginAttribute(id) { Name = name, Version = version, Permissions = permissions };
    }
}
