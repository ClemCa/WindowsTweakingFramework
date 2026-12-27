using System.Reflection;
using WindowsTweakingFramework;

namespace Core.Tests;

public sealed class PluginApiBoundaryTests
{
    [Fact]
    public void PluginAttribute_IsClassOnlyAndNotInherited()
    {
        var usage = typeof(PluginAttribute).GetCustomAttribute<AttributeUsageAttribute>();

        Assert.NotNull(usage);
        Assert.Equal(AttributeTargets.Class, usage.ValidOn);
        Assert.False(usage.Inherited);
        Assert.False(usage.AllowMultiple);
    }

    [Fact]
    public void PluginBase_ExposesOnlyHostSuppliedServicesToDerivedPlugins()
    {
        var plugin = typeof(Plugin);

        Assert.True(plugin.IsAbstract);
        Assert.Equal(typeof(IDisposable), plugin.GetInterfaces().Single());
        Assert.Equal(typeof(void), plugin.GetMethod(nameof(Plugin.Initialize))!.ReturnType);
        Assert.True(plugin.GetProperty(nameof(Plugin.Id))!.CanRead);
        Assert.False(plugin.GetProperty(nameof(Plugin.Id))!.CanWrite);
        Assert.Equal(typeof(IPluginManager), plugin.GetProperty("Plugins",
            BindingFlags.Instance | BindingFlags.NonPublic)!.PropertyType);
        Assert.Equal(typeof(IDesktop), plugin.GetProperty("Desktop",
            BindingFlags.Instance | BindingFlags.NonPublic)!.PropertyType);
        Assert.Equal(typeof(PluginConfig), plugin.GetProperty("Config",
            BindingFlags.Instance | BindingFlags.NonPublic)!.PropertyType);
        Assert.Empty(typeof(PluginConfig).GetConstructors());
    }

    [Fact]
    public void PluginMetadata_IsImmutableAndHasStableRequiredIdentity()
    {
        var metadata = typeof(PluginMetadata);
        Assert.True(metadata.IsSealed);
        Assert.Equal(["Id", "Name", "Author", "Description", "Version", "Website", "ApiVersion"],
            metadata.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Select(p => p.Name).ToArray());
        Assert.All(metadata.GetProperties(), property =>
        {
            var setter = property.SetMethod;
            Assert.NotNull(setter);
            Assert.Contains(typeof(System.Runtime.CompilerServices.IsExternalInit),
                setter.ReturnParameter.GetRequiredCustomModifiers());
        });
    }

    [Theory]
    [InlineData("BarWindow")]
    [InlineData("LocalSettingsStore")]
    [InlineData("Engine")]
    [InlineData("Desktop")]
    [InlineData("ScreenThread")]
    [InlineData("PluginRuntime")]
    [InlineData("MonitorRoles")]
    [InlineData("DisplayInfo")]
    [InlineData("WindowsHost")]
    [InlineData("Widget")]
    [InlineData("BarRenderer")]
    public void HostImplementationTypes_AreNotPublicApi(string typeName)
    {
        var type = typeof(Plugin).Assembly.GetTypes()
            .Single(candidate => candidate.Name == typeName);

        Assert.False(type.IsVisible);
        Assert.False(type.IsNestedPublic);
    }
}
