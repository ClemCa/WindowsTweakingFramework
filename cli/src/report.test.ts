import { expect, test } from "bun:test";
import { join } from "node:path";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { create } from "./project";

async function terminal(cwd: string, command: string, expected = 0) {
  let output = "";
  const child = Bun.spawn([process.execPath, join(import.meta.dir, "main.tsx"), command], {
    cwd, env: { ...process.env, TERM: "xterm-256color" },
    terminal: { cols: 160, rows: 24, data(_, bytes) { output += Buffer.from(bytes).toString(); } },
  });
  const timeout = setTimeout(() => child.kill(), 5000);
  try {
    expect(await child.exited).toBe(expected);
    expect(output).not.toContain("\x1b[?1049h");
    return { output, text: Bun.stripANSI(output) };
  } finally { clearTimeout(timeout); child.terminal?.close(); }
}

test("info and help leave one result in terminal history without reading input", async () => {
  const parent = mkdtempSync(join(tmpdir(), "wtf-report-"));
  try {
    const cwd = create({ name: "Rain", id: "sample.rain", language: "typescript",
      desktop: false, output: "mjs", features: [] }, parent);
    for (const command of ["info", "help"]) {
      const { output, text } = await terminal(cwd, command);
      expect(text.match(/Windows Tweaking Framework/g)).toHaveLength(1);
      expect(text).toContain(command === "info" ? "Project info" : "Help");
      expect(text).toContain(command === "info" ? cwd : "wtf build");
      expect(output).not.toMatch(/\x1b\[\?(2004|1003)h/);
    }
  } finally { rmSync(parent, { recursive: true, force: true }); }
}, 15000);

test("build closes its local window before leaving the result or diagnostics", async () => {
  const parent = mkdtempSync(join(tmpdir(), "wtf-build-"));
  try {
    const cwd = create({ name: "Rain", id: "sample.rain", language: "typescript",
      desktop: false, output: "mjs", features: [] }, parent);
    for (const failure of [false, true]) {
      if (failure) writeFileSync(join(cwd, "main.ts"), "const x = ;");
      const { output } = await terminal(cwd, "build", failure ? 1 : 0);
      const [live, result] = output.split("\x1b[?2004l");
      expect(live).toContain("\x1b[?2004h");
      expect(Bun.stripANSI(result)).toMatch(/Validating Rain[\s\S]+Preparing output[\s\S]+Bundling TypeScript/);
      expect(Bun.stripANSI(result)).toContain(failure ? "Build failed" : "Unsigned development build ready");
      expect(Bun.stripANSI(result)).toContain(failure ? "Unexpected" : join(cwd, "dist", "sample.rain.mjs"));
    }
  } finally { rmSync(parent, { recursive: true, force: true }); }
}, 15000);
