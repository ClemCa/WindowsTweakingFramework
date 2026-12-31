import { copyFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, relative, resolve } from "node:path";
import { featureOptions, initializer } from "./features";

export const languages = [
  { value: "csharp", label: "C#" },
  { value: "go", label: "Go" },
  { value: "typescript", label: "TypeScript" },
] as const;

export const runtimes = [{ value: "node", label: "Node.js" }, { value: "bun", label: "Bun" }] as const;

export type Project = {
  name: string;
  id: string;
  language: string;
  output: string;
  runtime?: string;
  desktop: boolean;
  features: string[];
};

export function runtimeLabel(p: Project) {
  return p.runtime === "bun" ? "Bun" : p.output === "ts" ? "Node.js 22.18+" : "Node.js";
}

export function outputs(language: string) {
  switch (language) {
    case "csharp": return [
      { value: "dll", label: "DLL · Managed plugin", detail: "Register the managed assembly with TaskbarHost." },
      { value: "exe", label: "EXE · Bundled launcher", detail: "Installs the plugin into the existing framework\nor runs it portably with the bundled host." },
    ];
    case "go": return [
      { value: "exe", label: "EXE · Display plugin", detail: "TaskbarHost starts a Go process per display." },
      { value: "dll", label: "DLL · Desktop package", detail: "Requires .NET 10 SDK and desktop approval." },
    ];
    case "typescript": return [
      { value: "ts", label: ".ts · TypeScript source", detail: "Source entry with a bundled SDK." },
      { value: "mjs", label: ".mjs · Bundled JavaScript", detail: "Single ES module." },
    ];
    default: throw Error("Unknown language. Choose csharp, go or typescript.");
  }
}

export function requiresDesktop(p: Pick<Project, "language" | "output">) {
  return p.language === "go" && p.output === "dll";
}

const config = ".wtf/project.json";
const quote = JSON.stringify;
// The first component of an ID also starts a Windows filename, e.g. sample.rain.exe.
const deviceName = /^(con|prn|aux|nul|com\d|lpt\d)$/i;

export function checkAuthor(id: string) {
  if (typeof id !== "string" || !/^[a-z][a-z0-9-]{0,62}$/.test(id) || deviceName.test(id) ||
      ["wtf", "core", "marketplace"].includes(id))
    throw Error("Use an unreserved, lowercase author namespace of at most 63 characters.");
}

export function checkIdentity({ name, id, desktop }: Pick<Project, "name" | "id" | "desktop">) {
  if (typeof name !== "string" || !/^[A-Za-z]([A-Za-z0-9 _-]{0,62}[A-Za-z0-9])?$/.test(name) || deviceName.test(name))
    throw Error("Use a short project name starting with a letter, e.g. Weather.");
  if (typeof id !== "string" || id.length > 128 || !/^[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)+$/.test(id))
    throw Error("Use a lowercase ID like cleme.weather.");
  if (desktop && id.length > 64) throw Error("Desktop plugins require an ID of at most 64 characters.");
  checkAuthor(id.split(".")[0]);
}

export function validate(p: Project) {
  checkIdentity(p);
  if (typeof p.desktop !== "boolean" || !Array.isArray(p.features))
    throw Error("Set desktop (boolean) and features (array) in .wtf/project.json.");
  if (!outputs(p.language).some(o => o.value === p.output))
    throw Error(`Choose an output for ${p.language}: ${outputs(p.language).map(o => o.value).join(", ")}.`);
  if (p.language === "typescript") {
    if (!runtimes.some(r => r.value === (p.runtime ?? "node"))) throw Error("Choose node or bun.");
  } else if (p.runtime !== undefined) throw Error("--runtime requires TypeScript.");
  if (p.language !== "csharp" && requiresDesktop(p) !== p.desktop)
    throw Error("Desktop access requires C# or a Go DLL. Go DLLs require desktop access.");
  for (const key of p.features)
    if (!featureOptions(p.desktop).some(f => f.value === key)) throw Error(`Unsupported feature: ${key}`);
  if (new Set(p.features).size !== p.features.length) throw Error("Duplicate features.");
}

export function discover(start = process.cwd()) {
  for (let root = resolve(start); ; root = dirname(root)) {
    const file = join(root, config);
    if (existsSync(file)) {
      const project = JSON.parse(readFileSync(file, "utf8"));
      if (project?.schemaVersion !== 1) throw Error(`Unsupported project format: ${file}`);
      validate(project);
      return { root, project: project as Project };
    }
    if (existsSync(join(root, ".git")) || dirname(root) === root) return;
  }
}

function run(cwd: string, cmd: string[]) {
  const result = Bun.spawnSync(cmd, { cwd, stdout: "pipe", stderr: "pipe" });
  if (!result.success) throw Error(`${cmd[0]} failed: ${result.stderr.toString() || result.stdout.toString()}`);
}

async function compile(cwd: string, cmd: string[], signal?: AbortSignal) {
  signal?.throwIfAborted();
  const child = Bun.spawn(cmd, { cwd, stdout: "pipe", stderr: "pipe", signal });
  const [code, stdout, stderr] = await Promise.all([
    child.exited, new Response(child.stdout).text(), new Response(child.stderr).text(),
  ]);
  signal?.throwIfAborted();
  if (code !== 0) throw Error(`${cmd[0]} failed: ${[stdout, stderr].filter(Boolean).join("\n")}`);
}

function frameworkFile(file: string) {
  const sourceRoot = resolve(import.meta.dir, "../..");
  const checkout = process.env.WTF_ROOT ?? (existsSync(join(sourceRoot, "core/WindowsTweakingFramework.Core.csproj"))
    ? sourceRoot : resolve(dirname(process.execPath), "../.."));
  const path = resolve(checkout, file);
  if (!existsSync(path)) throw Error("Set WTF_ROOT to the framework checkout.");
  return path;
}

function template(root: string, project: Project) {
  const { name, id, desktop, features, language, output } = project;
  const body = initializer(project);
  const sdk = (file: string) => {
    const path = frameworkFile(file);
    const ref = relative(root, path).replaceAll("\\", "/");
    return ref.startsWith(".") || ref.includes(":") ? ref : `./${ref}`;
  };
  if (language === "go") return {
    "go.mod": `module ${id}

go 1.26.0

require windows-tweaking-framework/frameworks/go v0.0.0

replace windows-tweaking-framework/frameworks/go => ${quote(sdk("frameworks/go"))}
`,
    "main.go": desktop ? `package main

import tb "windows-tweaking-framework/frameworks/go"

func main() {
	tb.RunDesktop(func(p *tb.DesktopPlugin) {
${body}	})
}
` : `package main

import tb "windows-tweaking-framework/frameworks/go"

func main() {
	tb.Run(tb.Metadata{ID: "${id}", Name: "${name}"}, func(p *tb.Plugin) {
${body}	})
}
`,
  };
  if (language === "typescript") return {
    "sdk.mts": `export * from ${quote(sdk("frameworks/ts/src/index.ts"))};\n`,
    "main.ts": `import { run, type Plugin${features.some(f => !["config", "tray", "overlay", "shortcut"].includes(f)) ? ", UI" : ""}${features.includes("taskbar") ? ", Edge" : ""}${features.includes("tray") ? ", Taskbar" : ""}${features.some(f => f === "overlay" || f === "shortcut") ? ", Colors, Paint" : ""}${features.includes("shortcut") ? ", Key, Modifiers" : ""} } from "./sdk.mjs";

run({ id: '${id}', name: '${name}' }, (plugin: Plugin) => {
${body}});
`,
  };
  const bundled = output === "exe";
  const reference = sdk(bundled ? "build/DesktopPlugin.targets" : "core/WindowsTweakingFramework.Core.csproj").replaceAll("&", "&amp;");
  return {
    "Plugin.csproj": `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>${id}</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  ${bundled ? `<Import Project="${reference}" />` : `<ItemGroup>
    <ProjectReference Include="${reference}" />
  </ItemGroup>`}
</Project>
`,
    "Plugin.cs": `using WindowsTweakingFramework;
${desktop || features.some(f => f === "overlay" || f === "shortcut") ? "using WindowsTweakingFramework.Drawing;\n" : ""}${desktop ? "" : "using static WindowsTweakingFramework.UI;"}

[Plugin("${id}", Name = "${name}"${desktop ? ", Permissions = PluginPermissions.Desktop" : ""})]
public sealed class ${desktop ? "Desktop" : "Display"}Entry : ${desktop ? "DesktopPlugin" : "Plugin"}
{
    public override void Initialize()
    {
${body}    }
}
`,
  };
}

export function create(p: Project, parent = process.cwd()) {
  validate(p);
  const root = join(parent, p.name);
  const files = template(root, p);
  if (!Bun.which("git")) throw Error("Install Git before creating a plugin.");
  if (existsSync(root)) throw Error(`${p.name} already exists. Choose a new folder name.`);
  mkdirSync(root);
  mkdirSync(join(root, ".wtf"));
  writeFileSync(join(root, config), JSON.stringify({ schemaVersion: 1, ...p }, null, 2) + "\n");
  writeFileSync(join(root, ".gitignore"), "/bin/\n/obj/\n/dist/\n/.wtf/local/\n");
  for (const [file, text] of Object.entries(files)) writeFileSync(join(root, file), text);
  run(root, ["git", "init", "--quiet"]);
  return root;
}

// Planning is side-effect free: the preview uses the same steps without running them.
export function planBuild({ root, project: p }: NonNullable<ReturnType<typeof discover>>) {
  const out = join(root, "dist");
  const file = `${p.id}.${p.output}`;
  const artifact = join(out, file);
  const steps: { title: string; detail: string; run: (signal?: AbortSignal) => void | Promise<void> }[] = [
    { title: `Validating ${p.name}`, detail: ".wtf/project.json", run: () => validate(p) },
    { title: "Preparing output", detail: "dist/", run: () => { mkdirSync(out, { recursive: true }); } },
  ];
  if (p.language === "csharp") {
    const action = p.output === "exe" ? "publish" : "build";
    steps.push({
      title: action === "publish" ? `Publishing ${p.name}` : `Compiling ${p.name}`,
      detail: `dotnet ${action} Plugin.csproj · Release`,
      run: signal => compile(root, ["dotnet", action, "Plugin.csproj", "-c", "Release", "-o", out], signal),
    });
  } else if (p.language === "go") {
    const staging = join(root, ".wtf/local/desktop");
    const entry = p.desktop ? join(staging, "entry.exe") : artifact;
    steps.push({
      title: `Compiling ${p.name}`, detail: `go build · ${p.desktop ? "entry.exe" : file}`,
      run(signal) {
        if (p.desktop) mkdirSync(staging, { recursive: true });
        return compile(root, ["go", "build", "-o", entry, "."], signal);
      },
    });
    if (p.desktop) steps.push({
      title: "Packaging the desktop plugin", detail: "Embedding entry.exe in Desktop.dll",
      run: signal => compile(root, ["dotnet", "build", frameworkFile("frameworks/desktop/Desktop.csproj"),
        "-c", "Release", "-o", staging, `-p:Entry=${entry}`, `-p:PluginId=${p.id}`, `-p:PluginName=${p.name}`], signal),
    }, {
      title: "Writing the DLL", detail: `dist/${file}`,
      run: () => copyFileSync(join(staging, "Desktop.dll"), artifact),
    });
  } else {
    const source = p.output === "ts";
    const target = p.runtime === "bun" ? "bun" : "node";
    const banner = `#!/usr/bin/env ${target}`;
    steps.push({
      title: source ? "Bundling the SDK" : "Bundling TypeScript",
      detail: `${source ? "sdk.mts" : "main.ts"} · ${runtimeLabel(p)}`,
      async run() {
        const result = await Bun.build({
          entrypoints: [join(root, source ? "sdk.mts" : "main.ts")], target, format: "esm",
          outdir: out, naming: source ? "sdk.mjs" : file, banner: source ? undefined : banner, throw: false,
        });
        if (!result.success) throw Error(result.logs.join("\n"));
      },
    });
    if (source) steps.push({
      title: "Preparing TypeScript source", detail: `main.ts → ${file}`,
      run() {
        const code = readFileSync(join(root, "main.ts"), "utf8").replace(/^\uFEFF?(?:#![^\n]*\n)?/, "");
        new Bun.Transpiler({ loader: "ts", target }).transformSync(code);
        writeFileSync(artifact, `${banner}\n${code}`);
        writeFileSync(join(out, "package.json"), '{"type":"module"}\n');
      },
    });
  }
  steps.push({
    title: "Checking the artifact", detail: `dist/${file}`,
    run() {
      if (!existsSync(artifact)) throw Error(`Expected ${artifact}. Check the project and .wtf/project.json.`);
    },
  });
  return {
    steps, artifact,
    async run(onStep?: (index: number) => void, signal?: AbortSignal) {
      for (const [i, step] of steps.entries()) {
        signal?.throwIfAborted();
        onStep?.(i);
        await step.run(signal);
      }
      signal?.throwIfAborted();
      return artifact;
    },
  };
}

export type BuildPlan = ReturnType<typeof planBuild>;
