import type { Project } from "./project";

const desktop = [
  { value: "tray", label: "Tray Icon", description: "Access plugin actions from the system tray." },
  { value: "overlay", label: "Overlay", description: "Show temporary messages over windows without blocking clicks." },
  { value: "shortcut", label: "Global Shortcut", description: "Trigger an action even when another app has focus." },
];
const display = [
  { value: "taskbar", label: "Taskbar", description: "Add a custom bar along a screen edge." },
  { value: "widget", label: "Widget", description: "Show text or controls in a resizable taskbar area." },
  { value: "icon", label: "Icon", description: "Show an action or status in a fixed taskbar slot." },
  { value: "start-menu", label: "Start Menu", description: "Show content alongside the open Start menu." },
  { value: "settings", label: "Settings", description: "Add plugin options to a shared or dedicated Settings page." },
  { value: "config", label: "Configuration", description: "Save preferences across sessions." },
  ...desktop,
];

export function featureOptions(isDesktop: boolean) {
  return isDesktop ? desktop : display;
}

// Each snippet is emitted only for its selected feature. Widget and Icon
// share the same region attachment, even when both are selected.
export function initializer(p: Project) {
  const { name, language, features } = p;
  const has = (key: string) => features.includes(key);
  const go = language === "go";
  const indent = go ? "\t" : language === "csharp" ? "    " : "  ";
  const lines: string[] = [];
  const emit = (cs: string, golang: string, ts = "") =>
    lines.push(language === "csharp" ? cs : go ? golang : ts);
  if (has("overlay") || (!p.desktop && has("shortcut"))) {
    emit(`void ShowName() => ShowOverlay((draw, x, y) => draw.Text("${name}", 28, Colors.White), TimeSpan.FromSeconds(2));`,
      `showName := func() {\n\tp.ShowOverlay(func(draw *tb.DrawContext, x, y int) {\n\t\tdraw.Text("${name}", 28, tb.NewPaint(tb.ColorsWhite()))\n\t}, 2000)\n}`,
      `const showName = () => plugin.showOverlay(draw => draw.text('${name}', 28, Paint.create(Colors.white())), 2000);`);
    if (has("overlay")) emit("ShowName();", "showName()", "showName();");
  }
  if (p.desktop) {
    if (has("tray")) emit(
      `TrayIcon("${name}", null, () => [new MenuEntry("Exit", Disable)]);`,
      `p.TrayIcon("${name}", nil, func() []*tb.MenuEntry {\n\treturn []*tb.MenuEntry{tb.NewMenuEntryAction("Exit", p.Disable)}\n})`);
    if (has("shortcut")) emit(
      `Keyboard.Hotkey(Key.K, () => TogglePalette(_ => [new MenuEntry("Exit", Disable)]), Modifiers.Ctrl | Modifiers.Shift);`,
      `p.Keyboard().HotkeyWithOptions(tb.KeyK, func() {\n\tp.TogglePalette(func(query string) []*tb.MenuEntry {\n\t\treturn []*tb.MenuEntry{tb.NewMenuEntryAction("Exit", p.Disable)}\n\t})\n}, tb.ModifiersCtrl|tb.ModifiersShift)`);
  } else {
    if (has("shortcut")) emit(`Hotkey(Key.K, ShowName, Modifiers.Ctrl | Modifiers.Shift);`,
      `p.HotkeyWithOptions(tb.KeyK, showName, tb.ModifiersCtrl|tb.ModifiersShift)`,
      `plugin.hotkey(Key.K, showName, Modifiers.Ctrl | Modifiers.Shift);`);
    if (has("config")) emit(`var compact = Config.Signal("compact", false);`,
      `compact := p.Config().Signal("compact", false)${has("settings") ? "" : "\n_ = compact"}`, `const compact = plugin.config().signal('compact', false);`);
    const attach = !has("taskbar") && (has("widget") || has("icon"));
    if (has("taskbar")) {
      const needsRegion = has("widget") || has("icon");
      emit(`${needsRegion ? "var region = " : ""}Desktop.Bar(Id, Edge.Top, 36).Region("main", Fill);`,
        `${needsRegion ? "region := " : ""}p.Desktop().Bar(p.Id(), tb.EdgeTop, 36).Region("main", tb.Fill())`,
        `${needsRegion ? "const region = " : ""}plugin.desktop().bar(plugin.id(), Edge.Top, 36).region('main', UI.fill());`);
    }
    if (attach) emit(`Desktop.WhenAvailable("taskbar", "tray", region =>\n{`,
      `p.Desktop().WhenAvailableWithRegionId("taskbar", "tray", func(region *tb.IRegion) {`,
      `plugin.desktop().whenAvailableWithRegionId('taskbar', 'tray', region => {`);
    const pad = attach ? indent : "";
    if (has("widget")) emit(`${pad}region.Widget(Id, Text("${name}"));`,
      `${pad}region.Widget(p.Id(), tb.Text("${name}"))`, `${pad}region.widget(plugin.id(), UI.text('${name}'));`);
    if (has("icon")) emit(`${pad}region.Icon(Id + ".icon", _ => Text("◆"));`,
      `${pad}region.Icon(p.Id()+".icon", func(layout *tb.Layout) *tb.UiNode { return tb.Text("◆") })`,
      `${pad}region.icon(plugin.id() + '.icon', () => UI.text('◆'));`);
    if (attach) emit("});", "})", "});");
    if (has("start-menu")) emit(`StartMenu(Text("${name}"));`, `p.StartMenu(tb.Text("${name}"))`,
      `plugin.startMenu(UI.text('${name}'));`);
    if (has("settings")) {
      if (!has("config")) emit("var compact = Signal(false);", "compact := tb.NewSignal(false)", "const compact = UI.signal(false);");
      emit(`Settings.Widget("compact", Button(Text(() => compact.Value ? "Compact mode: On" : "Compact mode: Off"),\n    () => compact.Value = !compact.Value));`,
        `p.Settings().Widget("compact", tb.Button(tb.TextDynamic(func() string {\n\tif compact.Value().(bool) {\n\t\treturn "Compact mode: On"\n\t}\n\treturn "Compact mode: Off"\n}), func() { compact.SetValue(!compact.Value().(bool)) }))`,
        `plugin.settings().widget('compact', UI.button(UI.textDynamic(() => compact.value() ? 'Compact mode: On' : 'Compact mode: Off'),\n  () => compact.setValue(!compact.value())));`);
    }
    if (has("tray")) emit(`TrayIcon("${name}", null, () => MenuEntries(WindowsTweakingFramework.BuiltIn.Taskbar.StartContext));`,
      `p.TrayIcon("${name}", nil, func() []*tb.MenuEntry { return p.MenuEntries(tb.TaskbarStartContext()) })`,
      `plugin.trayIcon('${name}', null, () => plugin.menuEntries(Taskbar.startContext()));`);
  }
  const prefix = indent.repeat(language === "typescript" ? 1 : 2);
  return lines.flatMap(line => line.split("\n")).map(line => prefix + line + "\n").join("");
}
