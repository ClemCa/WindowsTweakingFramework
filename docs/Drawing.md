# Drawing and layout

The label on this button changes each time you click it. `Text` reads the
signal through a lambda, so the button can stay in place as the count changes.

```csharp
using WindowsTweakingFramework;
using WindowsTweakingFramework.Drawing;
using static WindowsTweakingFramework.UI;
```

In `Initialize`, after [creating a region](BarWindows.md):

```csharp
var clicks = Signal(0);
var button = Button(
    Text(() => $"Clicks: {clicks.Value}").Font(new Typeface("Segoe UI", Weight: 600))
        .FontSize(14),
    () => clicks.Value++)
    .Padding(6)
    .Gradient(Gradient.Linear(new Color(44, 80, 190), new Color(96, 42, 168)));

region.Widget("counter", button);
```

Text stays on one line. Choose an installed font and specify its size in
logical pixels. A weight of 400 is regular and 700 is bold.

Buttons get their accessible names from the text they display. Give an
icon-only button a name with `.Label("Task view")`. Use `.ContextMenu(...)`
for actions that should work with both right-click and **Shift+F10**.

## Size and placement

- `Auto` measures natural content; `Fill` uses the available slot. Text, buttons
  and `Component` default to `Auto`; `Box` defaults to `Fill`.
- `Component(() => Row(...))` measures the returned subtree, including padding
  and gaps. A layout-aware builder can inspect available constraints while
  measuring. Avoid making an automatic dimension depend on itself.
- `Align` positions a node in its slot. `ContentAlign` positions content inside
  a node. Both accept getters. The default is `Alignment.TopLeft`.
- In a row, `ContentAlign` positions the row in leftover horizontal space; child
  alignment controls vertical placement. Columns swap the axes. Use a `Fill`
  spacer or grid tracks to separate groups.
- `Size(Auto)` on a `Box` opts into measurement. Use `.Size(Fill)` when content
  should occupy the full slot and `ContentAlign` should position its contents.

`Canvas(paint)` fills its slot. To measure a canvas from reactive state, provide
a measure callback:

```csharp
var width = Signal(24f);
var dot = Canvas(() => new PixelSize(width.Value, 16),
    ctx => ctx.Ellipse(ctx.Bounds, Gradient.Radial(Colors.White, Colors.Black)));
```

To ask for a widget’s natural size, call `widget.Layout.RequestSize(Auto, Auto)`
in its initializer. The region decides how much space the widget gets.

## Direct drawing

The origin of a canvas is its top left corner. This badge sits six logical
pixels from the bottom right corner:

```csharp
var status = Canvas(ctx =>
{
    var badge = ctx.Bounds.Align((72, 24), Alignment.BottomRight, x: -6, y: -6);
    ctx.Rectangle(badge, new Color(24, 95, 53), cornerRadius: 6);
    ctx.Text("Ready", badge, 13, Colors.White, alignment: Alignment.Center);
});
```

`Paint` accepts a solid `Color` or a `Gradient`. Linear angles increase clockwise
from left-to-right; radial gradients follow the ellipse in the drawing bounds.
Gradients work on shapes, strokes, lines, text, button backgrounds and progress
fills. Icons use a solid tint. `Icon(ShellLinks.Icon(path))` resolves a Windows
shortcut, executable or shell parsing name.

Use `ctx.Pixels(...)` with `PixelCanvas` to draw individual pixels.
Custom drawing keeps its own colors when Windows switches contrast themes.

## Pointer state and animation

Pointer handlers receive `true` when a state begins and `false` when it ends.
Bind them to signals to update styles:

```csharp
var over = Signal(false);
var down = Signal(false);
var button = Button(Text("Launch"),
    onClick: Launch,
    onHover: value => over.Value = value,
    onPressed: value => down.Value = value)
    .Padding(6)
    .Color(() => new Color(255, 255, 255,
        (byte)(down.Value ? 90 : over.Value ? 60 : 32)));
```

Moving the pointer over a label inside a button sets `onHover` on both the
label and the button. Move onto the button’s padding and the label loses
`onHover`, but its `inHover` stays true because the button is under the pointer.
`onPressed` and `inPressed` follow the same rule. A click requires a press
and release on the same button.

To fade the highlight, import `WindowsTweakingFramework.Animation` and give
each button its own `Motion`:

```csharp
var highlight = new Motion(whileHover: 1, whilePressed: .4f, durationMs: 100);
var button = Button(Text("Launch"), Launch, animation: highlight)
    .Color(() => new Color(90, 180, 255,
        (byte)(20 + 55 * highlight.Value)));
```

Bind any reactive property to `Motion.Value`. Press takes precedence over hover;
transitions reverse from the current value and ease out by default. Set
`linear: true` for linear interpolation.

## Shadows

`.Shadow(...)` applies to a component and its children. Blur is the Gaussian
standard deviation in logical pixels (0–250). A shadow doesn’t enlarge the
layout or the clickable area. Leave room inside the item or its edges will
clip the shadow.
