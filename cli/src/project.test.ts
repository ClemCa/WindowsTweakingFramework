import { afterEach, beforeEach, expect, test } from "bun:test";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { planBuild, create, discover, requiresDesktop, languages, outputs } from "./project";
import { featureOptions, initializer } from "./features";

let parent: string;
beforeEach(() => { parent = mkdtempSync(join(tmpdir(), "wtf-cli-")); });
afterEach(() => rmSync(parent, { recursive: true, force: true }));

const sample = { id: "sample.weather", name: "Weather Station", language: "go", output: "exe", desktop: false, features: ["settings"] };

test("never overwrites existing folders or creates paths from invalid names", () => {
  for (const name of ["../outside", "NUL", "a/b"])
    expect(() => create({ ...sample, name }, parent)).toThrow();
  for (const id of ["core.weather", "wtf.weather", "marketplace.weather", "nul.weather", "a".repeat(64) + ".weather"])
    expect(() => create({ ...sample, id }, parent)).toThrow();
  create(sample, parent);
  expect(() => create(sample, parent)).toThrow("already exists");
});

test("rejects mismatched output and desktop Settings requests", () => {
  expect(() => create({ ...sample, output: "mjs" }, parent)).toThrow("output");
  expect(() => create({ ...sample, output: "dll", desktop: true }, parent)).toThrow("Unsupported feature");
  expect(() => create({ ...sample, features: ["unknown"] }, parent)).toThrow("Unsupported feature");
  expect(() => create({ ...sample, desktop: true }, parent)).toThrow("Desktop access");
  expect(() => create({ ...sample, id: "ada." + "a".repeat(61), language: "csharp", output: "dll",
    desktop: true, features: [] }, parent)).toThrow("at most 64");
  expect(() => create({ ...sample, runtime: "bun" }, parent)).toThrow("--runtime");
  expect(() => create({ ...sample, language: "typescript", output: "ts", runtime: "other" }, parent)).toThrow("node or bun");
});

test("empty selection produces no UI; widget alone attaches to the built-in taskbar", () => {
  for (const { value: language } of languages) {
    expect(initializer({ ...sample, language, features: [] })).toBe("");
    const widget = initializer({ ...sample, language, features: ["widget"] });
    expect(widget).toMatch(/whenAvailable/i);
    expect(widget).not.toMatch(/settings|\.bar\(/i);
  }
});

test("settings supplies a control; configuration adds persistence independently", () => {
  for (const { value: language } of languages) {
    const render = (...features: string[]) => initializer({ ...sample, language, features });
    expect(render("settings")).toMatch(/button\(/i);
    expect(render("settings")).not.toMatch(/config/i);
    expect(render("config")).not.toMatch(/settings/i);
    expect(render("settings", "config")).toMatch(/config.*signal/i);
    expect(render("shortcut")).toMatch(/hotkey/i);
    expect(render("overlay")).not.toMatch(/hotkey/i);
  }
});

for (const { value: language } of languages) for (const { value: output } of outputs(language)) {
  for (const desktop of language === "csharp" ? [false, true] : [requiresDesktop({ language, output })])
  for (const runtime of language === "typescript" ? ["node", "bun"] : [undefined])
  test(`create, discover and build ${language} ${output} ${runtime ?? (desktop ? "desktop" : "display")}`, async () => {
    const project = { ...sample, language, output, desktop, ...(runtime && { runtime }), features: featureOptions(desktop).map(f => f.value) };
    const root = create(project, parent);
    const source = readFileSync(join(root, language === "go" ? "main.go" : language === "csharp" ? "Plugin.cs" : "main.ts"), "utf8");
    expect(source).toMatch(/ShowOverlay/i);
    expect(source).toMatch(/Hotkey/i);
    if (!desktop) expect(source).toMatch(/StartMenu/i);
    expect(existsSync(join(root, ".git"))).toBeTrue();
    const nested = join(root, "sub");
    mkdirSync(nested);
    const repo = discover(nested)!;
    expect(repo.project).toMatchObject(project);
    const plan = planBuild(repo);
    const visited: number[] = [];
    const file = await plan.run(i => visited.push(i));
    expect(visited).toEqual(plan.steps.map((_, i) => i));
    expect(existsSync(file)).toBeTrue();
    expect(file).toBe(join(root, "dist", `${sample.id}.${output}`));
    if (language !== "csharp" && !desktop) {
      if (runtime) {
        const code = readFileSync(file, "utf8");
        expect(code.startsWith(`#!/usr/bin/env ${runtime}\n`)).toBeTrue();
        expect(code.includes("plugin: Plugin")).toBe(output === "ts");
      }
      const cmd = runtime ? [runtime, file] : [file];
      const result = Bun.spawnSync([...cmd, "--taskbar-describe"]);
      expect(result.exitCode).toBe(0);
      expect(result.stdout.toString()).toContain(sample.id);
    } else {
      const bytes = await Bun.file(file).bytes();
      expect(bytes.slice(0, 2)).toEqual(new Uint8Array([77, 90]));
      if (language === "go") expect(Buffer.from(bytes).includes("wtf.desktop.exe")).toBeTrue();
      if (output === "exe") expect(Buffer.from(bytes).includes("TaskbarHost.exe")).toBeTrue();
    }
  }, 120_000);
}
