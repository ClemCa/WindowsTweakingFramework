# Styling and sizing

```csharp
using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Drawing.Components;
using static WindowsTaskbarFramework.Core.Drawing.Components.UI;

var count = Signal(0);
var background = Gradient.Linear(new Color(44, 80, 190), new Color(96, 42, 168), 45);
var face = new Typeface("Segoe UI", Weight: 600);

UiNode Counter() => Button(
    Text(() => $"Clicks: {count.Value}").Font(face).FontSize(14),
    () => count.Value++)
    .Padding(6)
    .Gradient(background);

using var widget = new Widget(_ => Component(Counter)
    .Align(Alignment.Center)
    .Shadow(new Shadow(new Color(0, 0, 0, 140), Y: 2, Blur: 2)), window.MeasureText);
```

`window` is the owning `BarWindow`. Pass its `MeasureText` method directly so measurement and rendering use the same typeface. A custom two-argument measurer still works, but receives only the text and size. Font families come from installed fonts. Size is in logical pixels, weight is 1–999 (400 regular, 700 bold), and `Italic` defaults to false. Text measures at its natural width without wrapping.

## Placement

`Align` places a node within its slot. `ContentAlign` controls the contents of a node, including text inside a larger rectangle. Both accept getters. The default is `Alignment.TopLeft`; the nine positions include `Center`, `Right` and `BottomRight`.

- In a box, button or grid cell, a child's `Align` overrides the parent's `ContentAlign`.
- In a row, `ContentAlign` places the whole row of children in leftover horizontal space. A child can override its vertical placement. Columns swap the axes. Use a `Fill` spacer or grid tracks to separate groups.
- `Fill` leaves no room to move on that axis. For example, `Text("Ready").Size(Fill).ContentAlign(Alignment.Right)` aligns the glyphs inside a full-size node.

## Natural sizes

Text, buttons and `Component` default to `Auto`. `Component(() => Row(...))` measures the returned subtree, including padding and gaps. `Box` still defaults to `Fill`; `.Size(Auto)` opts into measurement. During measurement a layout-aware builder sees the available constraint. Avoid computing an auto dimension from itself. Use a getter in the paint callback for the final dimensions.

`Canvas(paint)` fills its slot. Supply a reactive measure function for an auto-sized canvas:

```csharp
var width = Signal(24f);
var dot = Canvas(() => new PixelSize(width.Value, 16),
    ctx => ctx.Ellipse(ctx.Bounds, Gradient.Radial(Colors.White, Colors.Black)));
```

To pass natural size up to the item container, call `layout.RequestSize(Auto, Auto)` in the widget builder. The container still decides the allocation.

## Drawing directly

```csharp
var badge = ctx.Bounds.Align((72, 24), Alignment.BottomRight, x: -6, y: -6);
ctx.Rectangle(badge, background, cornerRadius: 6);
ctx.Text("Ready", badge, 13, Colors.White, face, Alignment.Center);
var batch = ctx.Finish(new Shadow(new Color(0, 0, 0, 150)));
```

`Paint` accepts a solid `Color` or a two-color `Gradient`. Linear angles run clockwise from horizontal in degrees. Radial gradients follow the ellipse inscribed in the bounds. Gradients work on shape fills and strokes, lines, text, button backgrounds and progress fills. Icons use a solid tint.

`Finish(shadow)` shadows a recorded batch. On a component, `.Shadow(...)` uses the alpha of the whole subtree. Blur is Gaussian standard deviation in logical pixels (0–250). Shadows add no layout space or hit area. Leave room inside the enclosing clip for the blur and offset; item boundaries always clip.
