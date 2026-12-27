namespace WindowsTweakingFramework;

/// <summary>A share of the bar along its horizontal or vertical axis.</summary>
public interface IRegion : IRegistration
{
    IBar Bar { get; }
    Length Size { get; set; }

    IReadOnlyList<IItem> Items { get; }

    IWidget Widget(string id, UiNode content) => Widget(id, _ => content);
    /// <summary>Initialize once at registration. Use Component for reactive structure.</summary>
    IWidget Widget(string id, Func<IWidget, UiNode> initialize);
    IIcon Icon(string id, Func<Layout, UiNode> build);
    IIcon Icon(string id, string source, Action onClick);
    /// <summary>Return the current widget or icon, or null if absent.</summary>
    IItem? FindItem(string id);
    /// <summary>Require an existing item. Throws if absent.</summary>
    IItem GetItem(string id);
}
