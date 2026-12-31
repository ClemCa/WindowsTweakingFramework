/** @jsxImportSource clemtui */
import { join } from "node:path";
import { CreateSignal, CreateTUI, Panel, RadioGroup, ScrollBox, SetSignal, TextInput, type OnDispose } from "clemtui";
import { brand, Button, Checklist, keys, mint, muted, notice, peach, tag, violet } from "./controls";
import { buildTrace } from "./shell";
import { planBuild, create, discover, requiresDesktop, languages, outputs, runtimes, runtimeLabel, validate, type BuildPlan, type Project } from "./project";
import { featureOptions } from "./features";
import { skyline } from "./skyline";

export const pages = ["Identity", "Language", "Output", "Permissions", "Features", "Review"] as const;
export type Screen = typeof pages[number] | "Welcome" | "Overview" | "Files" | "Build" | "Created";

const kits = {
  csharp: { sdk: ".NET 10 SDK", files: ["Plugin.cs", "Plugin.csproj"] },
  go: { sdk: "Go 1.26+", files: ["main.go", "go.mod"] },
  typescript: { sdk: "Node.js or Bun", files: ["main.ts", "sdk.mts"] },
};
const empty = (): Project => ({ name: "", id: "", language: "csharp", output: "dll", desktop: false, features: [] });

type WorkspaceOptions = {
  stop: () => void;
  repo?: ReturnType<typeof discover>;
  startNew?: boolean;
  parent: string;
  initial: Project;
  create: (project: Project) => string;
  onBuild?: () => void;
  onInteract?: () => void;
};

export function workspace(options: WorkspaceOptions, onDispose: OnDispose) {
    let repo = options.repo;
    const page = CreateSignal<Screen>(options.startNew ? "Identity" : repo ? "Overview" : "Welcome");
    const error = CreateSignal("");
    const busy = CreateSignal(false);
    const buildStep = CreateSignal(0);
    let plan: BuildPlan;
    const cancelBuild = new AbortController();
    const draft = CreateSignal<Project>(repo?.project ?? options.initial);
    const runtime = CreateSignal(repo?.project.runtime ?? "node");
    const highlighted = CreateSignal("");
    const selections = new Map<boolean, string[]>();
    function currentProject(): Project {
      return { name: draft.name.value, id: draft.id.value,
        language: draft.language.value, output: draft.output.value, desktop: draft.desktop.value,
        runtime: draft.language.value === "typescript" ? runtime.value : undefined,
        features: Array.from({ length: draft.features.length.value }, (_, i) => draft.features[i].value) };
    }
    const columns = CreateSignal(process.stdout.columns);
    const rows = CreateSignal(process.stdout.rows);
    function resize() {
      columns.value = process.stdout.columns;
      rows.value = process.stdout.rows;
    }
    process.stdout.on("resize", resize);
    onDispose(() => {
      cancelBuild.abort();
      process.stdout.off("resize", resize);
    });

    function open(next: Screen, project?: Project, build?: { plan: BuildPlan; index: number }) {
      error.value = "";
      page.value = next;
      highlighted.value = project?.features.at(-1) ?? "";
      if (project) {
        SetSignal(draft, project);
        runtime.value = project.runtime ?? "node";
        selections.clear();
      }
      if (build) {
        plan = build.plan;
        buildStep.value = build.index;
        busy.value = build.index < plan.steps.length;
      }
    }
    function go(next: Screen, project?: Project) {
      options.onInteract?.();
      open(next, project);
    }
    function edit(changes: Partial<Project>) {
      options.onInteract?.();
      const previous = currentProject();
      const next = { ...previous, ...changes };
      if (next.language !== "csharp") next.desktop = requiresDesktop(next);
      else if (previous.language !== "csharp") next.desktop = false;
      if (next.desktop !== previous.desktop) {
        selections.set(previous.desktop, previous.features);
        next.features = selections.get(next.desktop) ?? [];
      }
      SetSignal(draft, next);
      error.value = "";
    }
    function start() {
      go("Identity", options.initial);
    }
    function cancel() {
      if (options.startNew && !repo) return options.stop();
      go(repo ? "Overview" : "Welcome", repo?.project ?? options.initial);
    }
    function advance() {
      options.onInteract?.();
      const p = currentProject();
      try {
        const project = { ...p, name: p.name.trim(), id: p.id.trim() };
        validate(project);
        SetSignal(draft, project);
        if (page.value !== "Review") {
          go(pages[pages.findIndex(name => name === page.value) + 1]);
          return;
        }
        repo = { root: options.create(project), project };
        go("Created");
      } catch (e) { error.value = e instanceof Error ? e.message : String(e); }
    }
    async function compile() {
      if (options.onBuild) return options.onBuild();
      if (!repo || busy.value) return;
      open("Build", repo.project, { plan: planBuild(repo), index: 0 });
      try {
        await plan.run(i => { buildStep.value = i; }, cancelBuild.signal);
        buildStep.value = plan.steps.length;
      }
      catch (e) { error.value = e instanceof Error ? e.message : String(e); }
      finally { busy.value = false; }
    }

    function content(panelWidth: number, panelHeight: number, playing: boolean) {
      // Reserve the focus marker and brackets outside the editable cells.
      const inputSize = { width: "auto", minWidth: 8, maxWidth: panelWidth - 3 } as const;
      const p = currentProject();
      const kit = kits[p.language as keyof typeof kits];
      const ts = p.language === "typescript";
      const lang = languages.find(l => l.value === p.language)!.label;
      const file = `${p.id}.${p.output}`;
      const choices = outputs(p.language);
      const { desktop } = p;
      const features = featureOptions(desktop);
      // Step bar, heading, hint and actions each take a row plus a gap.
      const available = panelHeight - 8;
      const featureRows = features.length <= available ? features.length : Math.max(3, available - 1);
      const focus = features.find(o => o.value === highlighted.value) ?? features[0];
      const labels = features.filter(o => p.features.includes(o.value)).map(o => o.label);
      const root = repo?.root ?? options.parent;
      const fields = [
        ["Plugin", `${p.name}  ·  ${p.id}`], ["Language", `${lang}  /  ${ts ? runtimeLabel(p) : kit.sdk}`],
        ["Permission", desktop ? "Desktop · approval required" : "Display"],
        ["Features", labels.join(", ") || "None"], ["Output", `dist\\${file}`],
      ];
      const summary = <selectable><vertical>{fields.map(([label, value]) => <horizontal>
        <text color={muted}>{label.padEnd(12)}</text><text>{value}</text>
      </horizontal>)}</vertical></selectable>;
      const tree = <selectable><vertical>
        <text bold color={peach}>{p.name}/</text>
        {[".git/", ".gitignore", ".wtf/project.json", ...kit.files].map((path, i, all) =>
          <text color={i < 3 ? muted : mint}>{`${i === all.length - 1 ? "╰" : "├"}─ ${path}`}</text>)}
      </vertical></selectable>;
      const step = pages.findIndex(name => name === page.value);
      if (step >= 0) {
        const review = page.value === "Review";
        return <vertical key={page.value} gap={1}>
          <horizontal>{pages.map((pageName, i) => {
            const title = ts && i === 2 ? "Runtime" : pageName;
            const number = ts && i >= 2 ? (i === 2 ? "2.5" : i) : i + 1;
            return <horizontal>
            {i > 0 && <text color={i <= step ? mint : muted}>─</text>}
            {i === step ? tag(`${number} ${title}`) : <text color={i < step ? mint : muted}>
              {` ${i < step ? "✓" : number}${panelWidth >= 76 ? ` ${title}` : ""} `}
            </text>}
          </horizontal>})}</horizontal>
          {page.value === "Identity" ? <vertical gap={1}>
            <selectable><text bold>What are you building?</text></selectable>
            <TextInput autoFocus label="Project name" {...inputSize} placeholder="Weather" value={p.name}
              onChange={name => edit({ name })} onCancel={cancel} />
            <TextInput label="Plugin ID" {...inputSize} placeholder="cleme.weather" value={p.id}
              onChange={id => edit({ id })} onSubmit={advance} onCancel={cancel} />
          </vertical> : page.value === "Language" ? <vertical gap={1}>
            <text bold>Plugin language</text>
            <RadioGroup autoFocus options={languages} value={p.language}
              onChange={language => edit({ language, output: outputs(language)[0].value })} />
            <selectable><text color={mint}>{kit.sdk}</text>
            <text color={muted}>{kit.files.join("   ·   ")}</text></selectable>
          </vertical> : page.value === "Output" && ts ? <horizontal gap={3}>
            <vertical gap={1}>
              <text bold>Runtime</text>
              <RadioGroup autoFocus options={runtimes} value={runtime.value}
                onChange={value => { options.onInteract?.(); runtime.value = value; }} />
            </vertical>
            <vertical gap={1}>
              <text bold>File format</text>
              <RadioGroup options={choices} value={p.output} onChange={output => edit({ output })} />
              <selectable><text color={mint}>{runtimeLabel(p)}</text>
                <text color={muted}>{`dist\\${file}`}</text></selectable>
            </vertical>
          </horizontal> : page.value === "Output" ? <vertical gap={1}>
            <text bold>{`${lang} output`}</text>
            <RadioGroup autoFocus options={choices} value={p.output}
              onChange={output => edit({ output })} />
            <vertical>
              <selectable><text color={mint}>{choices.find(o => o.value === p.output)!.detail}</text>
              <text color={muted}>{`dist\\${file}`}</text></selectable>
            </vertical>
          </vertical> : page.value === "Permissions" ? <vertical gap={1}>
            <text bold>Plugin access</text>
            <RadioGroup autoFocus value={desktop ? "desktop" : "display"} options={[
              { value: "display", label: "Display · Recommended", disabled: requiresDesktop(p) },
              { value: "desktop", label: "Desktop · Requires approval", disabled: p.language !== "csharp" && !requiresDesktop(p) },
            ]} onChange={value => edit({ desktop: value === "desktop" })} />
            <vertical>
              <selectable><text color={desktop ? peach : mint}>{desktop
                ? "Direct Windows access with standard-user permissions."
                : "Runs per display at low integrity."}</text>
              {desktop && <text color={muted}>Runs once per user session.</text>}
              {p.language === "go" && <text color={muted}>Go: EXE uses Display · DLL uses Desktop.</text>}
              {p.language === "typescript" && <text color={muted}>TypeScript supports Display only.</text>}</selectable>
            </vertical>
          </vertical> : page.value === "Features" ? <vertical gap={1}>
            <text bold>{`Starter features · ${labels.length} selected`}</text>
            <horizontal gap={2}>
              <Checklist items={features} current={focus.value} checked={p.features}
                height={featureRows}
                onNavigate={key => { highlighted.value = key; }}
                onToggle={key => edit({ features: p.features.includes(key)
                  ? p.features.filter(item => item !== key) : [...p.features, key] })} />
              <vertical width={0} expand={{ width: true }}>
                <selectable><text bold color={mint}>{focus.label}</text>
                <text>{focus.description}</text></selectable>
              </vertical>
            </horizontal>
            <text color={muted}>Space to toggle · All optional</text>
          </vertical> : <vertical gap={1}>
            <text color={peach} bold>Project summary</text>
            <vertical>
              {summary}
              <selectable><text color={muted}>{`Files       ${kit.files.join(", ")}, .wtf/project.json`}</text>
              <text color={mint}>{`Git init    ${join(options.parent, p.name)}`}</text></selectable>
            </vertical>
          </vertical>}
          {error.value ? <selectable>{notice(error.value, true)}</selectable> : null}
          <horizontal gap={1}>
            <Button autoFocus={review} primary onClick={advance}>{review ? "Create project" : "Continue →"}</Button>
            {step > 0 && <Button onClick={() => go(pages[step - 1])}>← Back</Button>}
            <Button onClick={cancel}>Cancel</Button>
          </horizontal>
        </vertical>;
      }
      switch (page.value) {
        case "Welcome": return <vertical gap={1}>
          <text bold>No .wtf project in this folder</text>
          <horizontal gap={1}>{languages.map(l => tag(l.label, mint))}</horizontal>
          <horizontal gap={1}>
            <Button primary onClick={start}>New plugin →</Button>
            <Button onClick={options.stop}>Quit</Button>
          </horizontal>
        </vertical>;
        case "Created": return <vertical gap={1}>
          {notice(`${p.name} created · Git initialized`)}
          {tree}
          <horizontal gap={1}>
            <Button primary onClick={() => go("Overview")}>Open project</Button>
            <Button onClick={compile}>Build unsigned</Button>
            <Button onClick={options.stop}>Done</Button>
          </horizontal>
        </vertical>;
        case "Overview": case "Files": return <vertical gap={1}>
          <horizontal gap={1}>
            {tag(p.name, mint)}<selectable><text color={muted}>{root}</text></selectable>
          </horizontal>
          <horizontal gap={1}>
            <Button primary={page.value === "Overview"} onClick={() => go("Overview")}>Overview</Button>
            <Button primary={page.value === "Files"} onClick={() => go("Files")}>Starter files</Button>
          </horizontal>
          {page.value === "Overview" ? summary : tree}
          <horizontal gap={1}>
            <Button primary onClick={compile}>Build unsigned</Button>
            <Button onClick={start}>New plugin</Button>
            <Button onClick={options.stop}>Quit</Button>
          </horizontal>
        </vertical>;
        case "Build": {
          return <vertical gap={1}>
            {buildTrace(plan, buildStep.value, playing, !!error.value)}
            {error.value ? <ScrollBox height={Math.max(2, rows.value - plan.steps.length - 10)}>
              <selectable>{error.value.split(/\r?\n/).map(line => <text color={peach}>{line}</text>)}</selectable>
            </ScrollBox> : null}
            {!busy.value && <horizontal gap={1}>
              <Button primary onClick={() => go("Overview")}>Dashboard</Button>
              <Button onClick={compile}>Build again</Button>
              <Button onClick={options.stop}>Done</Button>
            </horizontal>}
          </vertical>;
        }
      }
    }

    let banner: ReturnType<typeof skyline> | undefined;
    let bannerKey = "";
    function panel(width: number, panelHeight: number, phase = 0, playing = true, reclaimTitle = false) {
      const height = error.value && (page.value === "Build" || panelHeight < 23) ? 0 :
        rows.value >= 36 ? 7 : rows.value >= 28 ? 5 : rows.value >= 24 ? 4 : 0;
      const key = `${width}/${height}/${phase}`;
      if (height && key !== bannerKey) {
        banner = skyline(width, height, phase);
        bannerKey = key;
      }
      const branded = height > 0 && !!banner?.labels.length;
      if (branded && reclaimTitle) panelHeight++;
      return { branded, view: <vertical gap={1}>
        {height > 0 && banner && <vertical width={width} height={height}>
          <image src={banner} width={width} height={height} fit="stretch" highRes={false} alt="Windows Tweaking Framework" />
          {banner.labels.map(({ x, y, text }) =>
            <absolute x={x} y={y}><text bold color="#d4c6ff">{text}</text></absolute>)}
        </vertical>}
        {content(width, panelHeight - (height ? height + 1 : 0), playing)}
      </vertical> };
    }

    return { columns, rows, open, panel };
}

export function interactive(mode: "home" | "new", fail: (err: Error) => void) {
  const app = CreateTUI((_, onDispose) => {
    const ui = workspace({
      stop: () => app.stop(), parent: process.cwd(), initial: empty(), create,
      repo: mode === "home" ? discover() : undefined, startNew: mode === "new",
    }, onDispose);
    return () => {
      const panel = ui.panel(Math.max(12, ui.columns.value - 6), ui.rows.value - 4, 0, true, true);
      return <vertical padding={{ horizontal: 1 }} flexWidth={100} flexHeight={100}>
        {!panel.branded && brand()}
        <Panel color={violet} flexWidth={100} height={0} expand={{ height: true }}>
          {panel.view}
        </Panel>
        {keys([["Tab", "Move"], ["↑↓", "Choose"], ["Enter", "Select"], ["Ctrl+C", "Exit"]])}
      </vertical>;
    };
  }, {});
  app.run(fail);
}
