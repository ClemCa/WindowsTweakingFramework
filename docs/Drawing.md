# Styling and sizing

The UI builders, styles, signals, and drawing types shown here are user-facing
plugin APIs. `Widget` and `BarWindow` are framework implementation types, however;
the first example is a component definition, not a complete plugin setup. Add
components to a plugin-owned item with `region.Widget(...)` as shown in
[Plugins.md](Plugins.md).

```csharp
using WindowsTaskbarFramework;
using WindowsTaskbarFramework.Drawing;
using static WindowsTaskbarFramework.UI;

[Plugin("sample.styled")]
public sealed class StyledPlugin : Plugin
{
    public override void Initialize()
    {
        var count = Signal(0);
        var background = Gradient.Linear(new Color(44, 80, 190), new Color(96, 42, 168), 45);
        var face = new Typeface("Segoe UI", Weight: 600);
        var bar = Desktop.Bar(Id, Edge.Top, 36);
        bar.Region("content", Fill).Widget("counter",
            Button(Text(() => $"Clicks: {count.Value}").Font(face).FontSize(14),
                () => count.Value++).Padding(6).Gradient(background));
    }
}
```

For plugin items, use `region.Widget`/`region.Icon` rather than constructing the
renderer `Widget` directly. Font families come from installed fonts. Size is in
logical pixels, weight is 1–999 (400 regular, 700 bold), and `Italic` defaults
to false. Text measures at its natural width without wrapping.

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

`Paint` accepts a solid `Color` or a two-color `Gradient`. Linear angles run clockwise from horizontal in degrees. Radial gradients follow the ellipse inscribed in the bounds. Gradients work on shape fills and strokes, lines, text, button backgrounds and progress fills. Icons use a solid tint. Use `Icon(ShellLinks.Icon(path))` for a Windows shortcut, executable or shell parsing name.

### Pointer animation

Every component accepts `animation:` alongside the pointer callbacks. Use one `WindowsTaskbarFramework.Animation.Motion` per component. For rows, columns and grids pass children as an array when using named callbacks or animations.

```csharp
var highlight = new Motion(whileHover: 1, whilePressed: .4f, durationMs: 100);
return Button(Text("Launch"), launch, animation: highlight)
    .Color(() => new Color(90, 180, 255, (byte)(20 + 55 * highlight.Value)));
```

Bind any reactive property to `Value`. Press takes precedence over hover. Transitions reverse from the current value and ease out by default (`linear: true` selects linear interpolation). The screen thread stops scheduling frames at rest. Standalone drawings without a screen thread use the target immediately.

`Finish(shadow)` shadows a recorded batch. On a component, `.Shadow(...)` uses the alpha of the whole subtree. Blur is Gaussian standard deviation in logical pixels (0–250). Shadows add no layout space or hit area. Leave room inside the enclosing clip for the blur and offset; item boundaries always clip.

## Pointer states

Pass handlers directly as optional arguments. They receive `true` when the state starts and `false` when it ends. Use a signal to drive styling:

```csharp
var over = Signal(false);
var down = Signal(false);
var button = Button(Text("Launch"),
    onClick: Launch,
    onHover: value => over.Value = value,
    onPressed: value => down.Value = value)
    .Padding(6)
    .Color(() => new Color(255, 255, 255, (byte)(down.Value ? 90 : over.Value ? 60 : 32)));
```

From the perspective of the component receiving the callback:

| State | Direct target |
| --- | --- |
| `onHover` | This component or a descendant |
| `inHover` | This component or an ancestor |
| `onPressed` | This component or a descendant when pressed |
| `inPressed` | This component or an ancestor when pressed |

The deepest visible component under the pointer is the direct target. Its own two variants are both true. Hovering a button's padding sets `inHover` on its label. Hovering the label sets `onHover` on the button. A sibling of the label receives neither in the latter case.

For rows, columns and grids with handlers, group children in an array: `Row([Icon("app.png"), Text("Launch")], onHover: Highlight)`. The press stays with its original target until release or cancellation. A click requires pressing and releasing inside the same button. Removing the pressed target cancels the gesture.
