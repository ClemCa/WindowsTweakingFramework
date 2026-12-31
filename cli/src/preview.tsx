/** @jsxImportSource clemtui */
import { dirname, join } from "node:path";
import { CreateSignal, CreateTUI, List, Panel, ScrollBox, Spinner } from "clemtui";
import { brand, keys, mint, muted, peach, tag, violet } from "./controls";
import { buildTrace, help, projectReport, reportView } from "./shell";
import { planned, sampleBuild, sampleRoot, stories, weather, type Scene } from "./stories";
import { workspace } from "./ui";

export function shellPreview(command: string, scene: Scene, last: boolean, playing: boolean, width: number, height: number) {
  const plan = planned.get(command);
  const prompt = (input?: string) => <horizontal>
    <text color={mint}>PS </text><text color={violet}>{`${sampleRoot}> `}</text>
    <text bold color={input ? peach : mint}>{input ?? "▌"}</text>
  </horizontal>;
  const data = command === "wtf help" ? help : command === "wtf info" ? projectReport(weather, sampleRoot) : undefined;
  // Reserve the same history through the final frame so the command stays put.
  const finalReport = data && reportView(data, width);
  const history = (finalReport?.height ?? (scene.buildStep !== undefined ? sampleBuild.steps.length + 1 : 8)) + 6 <= height;
  const report = last ? finalReport : undefined;
  const space = height - (history ? 5 : 2);
  const scrollable = !!report && report.height > space;
  const result = report ? <selectable>{report.view}</selectable> :
    scene.buildStep !== undefined ? buildTrace(sampleBuild, scene.buildStep, playing) :
    <vertical>
      <selectable>{scene.lines?.map(line => <text color={muted}>{`  ${line}`}</text>)}</selectable>
      {last ? <text bold color={mint}>{`✓ ${scene.title}`}</text>
        : <Spinner color={violet} interval={playing ? 100 : 0} label={scene.title} />}
    </vertical>;
  const view = <vertical>
    {history && <vertical><text color={muted}>PS C:\Plugins&gt; cd Weather</text>
      <text color={muted}>{`PS ${sampleRoot}> git status -sb`}</text>
      <text color={muted}>## main</text></vertical>}
    {prompt(command)}
    {plan && tag(`Planned · ${plan}`, peach)}
    {scrollable ? <ScrollBox key={command} height={Math.max(1, space - 1)}>{result}</ScrollBox> : result}
    {last && prompt()}
  </vertical>;
  return { view, scrollable };
}

export function preview() {
  if (!process.stdin.isTTY || !process.stdout.isTTY || process.env.TERM === "dumb") {
    console.log("Preview only · Sample data");
    for (const [name, scenes] of stories) {
      console.log(`\n$ ${name}`);
      if (planned.has(name)) console.log(`Planned · ${planned.get(name)}`);
      for (const scene of scenes) console.log(scene.title);
    }
    return;
  }
  const app = CreateTUI((_, onDispose) => {
    const command = CreateSignal("wtf");
    const frame = CreateSignal(0);
    const playing = CreateSignal(true);
    const commands = [...stories.keys()];
    const timeline = () => stories.get(command.value)!;
    const scene = () => timeline()[frame.value];
    let timer: ReturnType<typeof setTimeout>;
    onDispose(() => clearTimeout(timer));
    const parent = dirname(sampleRoot);
    const ui = workspace({
      stop: () => app.stop(), parent, initial: weather, repo: { root: sampleRoot, project: weather },
      create: project => join(parent, project.name),
      onBuild: () => choose("wtf build"), onInteract: pause,
    }, onDispose);

    function pause() {
      clearTimeout(timer);
      playing.value = false;
    }
    function show(index: number, play: boolean) {
      clearTimeout(timer);
      const count = timeline().length;
      frame.value = (index + count) % count;
      playing.value = play && count > 1;
      const current = scene();
      if (current.screen !== "Transcript") {
        ui.open(current.screen, { ...weather, ...current.draft },
          current.buildStep === undefined ? undefined : { plan: sampleBuild, index: current.buildStep });
      }
      if (playing.value) timer = setTimeout(() => show(frame.value + 1, true),
        current.duration ?? (frame.value === count - 1 ? 3000 : 1600));
    }
    function choose(name: string) {
      if (command.value === name) return;
      command.value = name;
      show(0, true);
    }
    show(0, true);

    return () => {
      const sidebar = ui.columns.value >= 76;
      const width = Math.max(12, ui.columns.value - (sidebar ? 25 : 21));
      const count = timeline().length;
      const last = frame.value === count - 1;
      const shell = planned.has(command.value) || ["wtf info", "wtf help", "wtf build"].includes(command.value)
        ? shellPreview(command.value, scene(), last, playing.value, width, ui.rows.value - 6)
        : undefined;
      const hints: [string, string][] = [["↑↓", "Browse"]];
      if (count > 1) hints.push(["←→", "Step"], ["P", playing.value ? "Pause" : "Play"]);
      if (ui.columns.value >= 68 && (command.value === "wtf" || command.value === "wtf new"))
        hints.push(["Tab", "Interact"]);
      if (shell?.scrollable) hints.push(["Tab", "Scroll"]);
      hints.push(["Ctrl+C", "Exit"]);
      return <vertical padding={{ horizontal: 1 }} flexWidth={100} flexHeight={100}>
        <horizontal gap={1}>
          {brand()}{tag("PREVIEW", peach)}
          {ui.columns.value >= 56 && <text color={muted}>Sample data only</text>}
        </horizontal>
        <horizontal gap={1} flexWidth={100} height={0} expand={{ height: true }}>
          <Panel title={sidebar ? "Commands" : "Demo"} color={muted}>
            <List options={sidebar ? commands : commands.map(value => ({ value, label: value.slice(4) || "home" }))}
              value={command.value} onNavigate={choose} onSelect={choose} onBlur={pause}
              navigation={{ left: () => show(frame.value - 1, false), right: () => show(frame.value + 1, false) }}
              onKey={event => {
                if ((event.text ?? event.key).toLowerCase() !== "p") return false;
                show(frame.value, !playing.value);
                return true;
              }} />
          </Panel>
          <Panel title={shell ? "PowerShell" : undefined} color={violet} width={0} expand={{ width: true }} flexHeight={100}>
            {shell?.view ?? (scene().screen === "Transcript" ? <selectable>
              <text bold color={peach}>{`$ ${command.value}`}</text>
              {scene().lines?.map(line => <text color={muted}>{`  ${line}`}</text>)}
              <text color={last ? mint : violet} bold>{`${last ? "✓" : "›"} ${scene().title}`}</text>
            </selectable> : ui.panel(width, ui.rows.value - 5, frame.value % 4, playing.value))}
          </Panel>
        </horizontal>
        <horizontal gap={1}>
          {count === 1 ? tag("One pass", mint) : tag(playing.value ? "▶ Playing" : "Ⅱ Paused", playing.value ? mint : peach)}
          {count > 1 && <text color={muted}>{`${frame.value + 1}/${count}`}</text>}
          <text>{scene().title}</text>
        </horizontal>
        {keys(hints)}
      </vertical>;
    };
  }, {});
  app.run();
}
