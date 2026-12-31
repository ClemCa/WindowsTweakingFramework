/** @jsxImportSource clemtui */
import { CreateSignal, CreateTUI, Spinner } from "clemtui";
import { brand, mint, muted, peach, violet } from "./controls";
import { featureOptions } from "./features";
import { languages, runtimeLabel, type BuildPlan, type Project } from "./project";

type Report = { title: string; fields: [string, string][] };
export const help: Report = {
  title: "Help",
  fields: [
    ["wtf", "Open the project dashboard"],
    ["wtf info", "Show the current .wtf project"],
    ["wtf new", "Create a plugin and initialize Git"],
    ["wtf build", "Build an unsigned plugin into dist/"],
    ["wtf login", "Sign in with ClemSSO · --no-browser to open manually"],
    ["wtf certify", "<namespace> · issue or renew a certificate · --rotate for a new key"],
    ["wtf sign", "--version 1.0.0 · sign offline into dist/signed/"],
    ["wtf verify", "[file] · verify offline · --online to check revocation"],
    ["wtf publish", "[file] · publish a signed release with your PIN"],
    ["Account", "wtf pin · wtf keys · wtf revoke <fingerprint> · wtf logout"],
    ["wtf help", "Show this help · wtf --version for the CLI version"],
    ["", ""],
    ["Example", "wtf new --name Weather --id cleme.weather --language csharp --output dll --features widget,settings"],
    ["Outputs", "csharp (dll, exe), go (exe, dll), typescript (ts, mjs)"],
    ["--runtime", "TypeScript: node (default) or bun"],
    ["Display", featureOptions(false).map(f => f.value).join(", ")],
    ["Desktop", featureOptions(true).map(f => f.value).join(", ")],
    ["--desktop", "Optional for C#; required for Go DLLs."],
  ],
};

export function projectReport(p: Project, path: string): Report {
  const language = languages.find(l => l.value === p.language)!.label;
  const runtime = p.language === "typescript" ? `  ·  ${runtimeLabel(p)}` : "";
  const fields: Report["fields"] = [
    ["Plugin", `${p.name}  ·  ${p.id}`],
    ["Target", `${language}${runtime}  ·  ${p.output.toUpperCase()}  ·  ${p.desktop ? "Desktop" : "Display"}`],
    ["Features", p.features.join(", ") || "none"],
    ["Project", path],
  ];
  return { title: "Project info", fields };
}

export function reportView({ title, fields }: Report, width: number) {
  const compact = width < 33 + title.length;
  const rows = fields.flatMap(([label, value]) =>
    Bun.wrapAnsi(value, Math.max(1, width - 12), { hard: true }).split("\n")
      .map((text, i) => ({ label: i ? "" : label, text })));
  const view = <vertical>
    <horizontal>{!compact && brand()}<text color={muted}>{compact ? "◆ " : "  /  "}</text>
      <text bold color={mint}>{title}</text></horizontal>
    {rows.map(({ label, text }) => <horizontal>
      <text color={label.startsWith("wtf") ? violet : muted}>{label.padEnd(12)}</text>
      <text>{text}</text>
    </horizontal>)}
  </vertical>;
  return { view, height: rows.length + 1 };
}

export function printReport(data: Report) {
  const width = process.stdout.columns;
  const plain = () => console.log([`◆ Windows Tweaking Framework  /  ${data.title}`,
    ...data.fields.map(([label, text]) => (label.padEnd(12) + text).trimEnd())].join("\n"));
  if (!process.stdout.isTTY || process.env.TERM === "dumb" || width < 40) return plain();
  // Leave long paths unbroken so they can be copied directly from scrollback.
  if (data.fields.some(([label, value]) => (label === "Project" || label === "File" || /^[0-9a-f]{128}$/.test(value))
      && Bun.stringWidth(value) > width - 13))
    return plain();
  const { view, height } = reportView(data, width - 1);
  if (height > process.stdout.rows) return plain();
  CreateTUI(() => view, {}, { localHeight: height, printOnce: true }).run();
}

// Each stage owns one row. The line under the spinner is reused for details;
// when the artifact check succeeds those two rows become the result and path.
function traceRows(plan: BuildPlan, index: number, failed: boolean) {
  const step = plan.steps[index];
  const completed = plan.steps.slice(0, Math.min(index, plan.steps.length - 1)).map(s => `  ${s.title}`);
  const status = failed ? `× Build failed · ${step.title}` : step ? step.title : "✓ Unsigned development build ready";
  return { completed, status, detail: `  ${step?.detail ?? plan.artifact}`, running: !!step && !failed };
}

export function buildTrace(plan: BuildPlan, index: number, playing = true, failed = false) {
  const { completed, status, detail, running } = traceRows(plan, index, failed);
  return <vertical>
    <selectable>{completed.map(line => <vertical height={1}><text color={muted}>{line}</text></vertical>)}</selectable>
    <vertical height={1}>
      {running ? <Spinner color={violet} interval={playing ? 100 : 0} label={status} />
        : <text bold color={failed ? peach : mint}>{status}</text>}
    </vertical>
    <vertical height={running ? 1 : undefined}>
      <selectable><text color={running || failed ? muted : mint}>{detail}</text></selectable>
    </vertical>
  </vertical>;
}

function printTrace(plan: BuildPlan, index: number) {
  const failed = index < plan.steps.length;
  const { completed, status, detail } = traceRows(plan, index, failed);
  const lines = [...completed, status, detail];
  // Let the shell wrap long paths without inserting line breaks into them.
  if (lines.length > process.stdout.rows || lines.some(line => Bun.stringWidth(line) >= process.stdout.columns))
    return console.log(lines.join("\n"));
  CreateTUI(() => buildTrace(plan, index, false, failed), {}, { localHeight: lines.length, printOnce: true }).run();
}

export async function buildInShell(plan: BuildPlan) {
  const cancel = new AbortController();
  const index = CreateSignal(0);
  const localHeight = plan.steps.length + 1;
  let finished = false;
  const app = CreateTUI((_, onDispose) => {
    onDispose(() => { if (!finished) cancel.abort(); });
    return () => buildTrace(plan, index.value);
  }, {}, { localHeight });
  app.run();
  try {
    await plan.run(i => { index.value = i; }, cancel.signal);
    index.value = plan.steps.length;
  } finally {
    finished = true;
    app.stop();
    if (!cancel.signal.aborted) printTrace(plan, index.value);
  }
}

