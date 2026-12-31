/** @jsxImportSource clemtui */
import { CreateSignal } from "clemtui";

export const mint = "#65e4cf", violet = "#bf9aff", peach = "#ffb78d", muted = "#9fa6c5";
const ink = "#161627", surface = "#30304b", light = "#f3edff";

export function brand() {
  return <horizontal>{["Windows", "Tweaking", "Framework"].map((word, i) =>
    <horizontal><text bold color={violet}>{(i ? " " : "◆ ") + word[0]}</text>
      <text color={muted}>{word.slice(1)}</text></horizontal>)}</horizontal>;
}

type Action = { children: string; onClick: () => void; primary?: boolean; autoFocus?: boolean };

export function Button(_: Action) {
  const focus = CreateSignal(false), hover = CreateSignal(false), pressed = CreateSignal(false);
  return ({ children, onClick, primary, autoFocus }: Action) => {
    const fill = pressed.value ? peach : hover.value ? light : focus.value ? (primary ? mint : violet)
      : primary ? "#234743" : surface;
    const color = focus.value || hover.value || pressed.value ? ink : primary ? mint : light;
    return <clickable focusable autoFocus={autoFocus} onClick={onClick}
      onFocus={() => { focus.value = true; }} onBlur={() => { focus.value = false; }}
      onHoverEnter={() => { hover.value = true; }} onHoverLeave={() => { hover.value = pressed.value = false; }}
      onPress={() => { pressed.value = true; }} onRelease={() => { pressed.value = false; }}
      onKey={({ key }) => {
        if (key !== "Enter" && key !== " ") return false;
        onClick();
        return true;
      }}>
      <text bold color={color} background={fill}>{`${focus.value ? "›" : " "} ${children}  `}</text>
    </clickable>;
  };
}

type ChecklistProps = {
  items: readonly { value: string; label: string }[];
  current: string;
  checked: readonly string[];
  height: number;
  onNavigate: (value: string) => void;
  onToggle: (value: string) => void;
};

// The diamond doubles as the focus marker and sits flush with the heading.
export function Checklist(_: ChecklistProps) {
  const focused = CreateSignal(false);
  let first = 0;
  return ({ items, current, checked, height, onNavigate, onToggle }: ChecklistProps) => {
    const index = items.findIndex(item => item.value === current);
    first = Math.max(0, index - height + 1, Math.min(first, index, items.length - height));
    const width = Math.max(...items.map(item => Bun.stringWidth(item.label))) + 6;
    function move(to: number) {
      const item = items[Math.max(0, Math.min(to, items.length - 1))];
      if (item.value === current) return false;
      onNavigate(item.value);
      return true;
    }
    return <clickable autoFocus focusable onFocus={() => { focused.value = true; }} onBlur={() => { focused.value = false; }}
      onWheel={delta => move(index + delta)}
      onKey={({ key }) => {
        switch (key) {
          case "ArrowUp": return move(index - 1);
          case "ArrowDown": return move(index + 1);
          case "PageUp": return move(index - height);
          case "PageDown": return move(index + height);
          case "Home": return move(0);
          case "End": return move(items.length - 1);
          case "Enter": case " ": onToggle(current); return true;
        }
      }}>
      <vertical>
        {items.slice(first, first + height).map(({ value, label }) => {
          const active = value === current;
          return <clickable key={value} width={width} focusOnHover navigationOrigin={active}
            onPointerMove={() => onNavigate(value)} onClick={() => { onNavigate(value); onToggle(value); }}>
            <text color={active ? "cyan" : undefined} bold={active} inverse={active && focused.value}>
              {`${active ? "◆ " : "  "}[${checked.includes(value) ? "✓" : " "}] ${label}`}
            </text>
          </clickable>;
        })}
        {height < items.length && <text color={muted}>{`  ${first + 1}–${first + height} / ${items.length}`}</text>}
      </vertical>
    </clickable>;
  };
}

export function tag(text: string, color = violet) {
  return <text bold color={color} background={surface}>{` ${text} `}</text>;
}

export function keys(items: [string, string][]) {
  return <horizontal gap={2}>{items.map(([key, action]) =>
    <horizontal>{tag(key, light)}<text color={muted}>{` ${action}`}</text></horizontal>)}</horizontal>;
}

export function notice(text: string, error = false) {
  const color = error ? peach : mint;
  return <horizontal gap={1}>{tag(error ? "!" : "✓", color)}<text bold color={color}>{text}</text></horizontal>;
}
