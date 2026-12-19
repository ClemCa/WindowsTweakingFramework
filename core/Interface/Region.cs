using WindowsTaskbarFramework.Core.Drawing.Components;

namespace WindowsTaskbarFramework.Core.Interface;

/// <summary>A share of the bar along its horizontal or vertical axis.</summary>
public interface IRegion : IRegistration
{
    IBar Bar { get; }
    Length Size { get; set; }

    IReadOnlyList<IItem> Items { get; }

    IWidget RegisterWidget(string id, Func<WidgetLayout, UiNode> build);
    IIcon RegisterIcon(string id, Func<Layout, UiNode> build);
    IIcon RegisterIcon(string id, string source, Action onClick);
    IItem GetItem(string id);
}
