using WindowsTaskbarFramework.Core.Drawing.Components;

namespace WindowsTaskbarFramework.Core.Interface;

/// <summary>Placement handle shared by widgets and icons.</summary>
public interface IItem : IRegistration
{
    IRegion Region { get; }
    void ShowStartMenu(string id = IStartMenu.DefaultId);
}

/// <summary>The container assigns both dimensions and clips drawing to the allocation.</summary>
public interface IIcon : IItem { }

/// <summary>The container chooses placement and how to accommodate the requested size.</summary>
public interface IWidget : IItem
{
    WidgetSizeRequest RequestedSize { get; }
    event Action<WidgetSizeRequest> SizeRequested;
}
