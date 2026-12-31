import { expect, spyOn, test } from "bun:test";
import { CreateTUI } from "clemtui";
import { join } from "node:path";
import { sampleBuild, stories } from "./stories";
import { pages } from "./ui";
import { skyline } from "./skyline";
import { shellPreview } from "./preview";

test("dashboard and creation demos visit each wizard page before creating", () => {
  for (const command of ["wtf", "wtf new"]) {
    const screens = stories.get(command)!.map(scene => scene.screen);
    const wizard = screens.slice(screens.indexOf("Identity"), screens.indexOf("Created") + 1);
    expect([...new Set(wizard)]).toEqual([...pages, "Created"]);
  }
  expect(stories.get("wtf")!.at(-1)?.screen).toBe("Build");
});

test("skyline uses two pixel rows per terminal row and freezes at a fixed frame", () => {
  const image = skyline(55, 4, 0);
  expect(image.width).toBe(55);
  expect(image.height).toBe(8);
  expect(image.labels.map(label => label.text)).toEqual(["indows", "weaking", "ramework"]);
  expect(skyline(30, 4, 0).labels).toEqual([]);
  expect(image.data).toEqual(skyline(55, 4, 0).data);
  expect(image.data).not.toEqual(skyline(55, 4, 1).data);
});

test("the login preview confirms a masked PIN before completing account creation", () => {
  const titles = stories.get("wtf login")!.map(scene => scene.title);
  expect(titles.slice(-3)).toEqual(["Create security PIN  ••••••", "Confirm security PIN  ••••••", "Account ready"]);
});

test("shell previews return the prompt immediately for reports and after the last live frame", () => {
  const write = spyOn(process.stdout, "write").mockReturnValue(true);
  try {
    for (const command of ["wtf info", "wtf help", "wtf build", "wtf login", "wtf certify", "wtf sign", "wtf verify", "wtf publish"]) {
      const scenes = stories.get(command)!;
      const once = command === "wtf info" || command === "wtf help";
      expect(scenes.length === 1).toBe(once);
      for (const [i, scene] of scenes.entries()) {
        const last = i === scenes.length - 1;
        const { view } = shellPreview(command, scene, last, false, 70, 24);
        CreateTUI(() => view, {}, { localHeight: 24, printOnce: true }).run();
        const text = Bun.stripANSI(String(write.mock.calls.at(-1)![0]));
        expect(text).toContain(`PS C:\\Plugins\\Weather> ${command}`);
        expect(text.includes("PS C:\\Plugins\\Weather> ▌")).toBe(last);
        if (command === "wtf build") {
          const rows = text.split("PS C:\\Plugins\\Weather> wtf build\n")[1].split("PS C:\\Plugins\\Weather> ▌")[0].trimEnd().split("\n");
          expect(rows.length).toBeLessThanOrEqual(sampleBuild.steps.length + 1);
          expect(rows.at(-1)?.trim()).toBe(last ? sampleBuild.artifact : sampleBuild.steps[i].detail);
          if (i > 0) expect(rows[0]).toContain("Validating Weather");
        }
      }
    }
  } finally { write.mockRestore(); }
});

test("the release entry point excludes preview code, commands and stories", async () => {
  const entry = join(import.meta.dir, "main.tsx");
  const result = Bun.spawnSync([process.execPath, entry, "preview"]);
  expect(result.exitCode).toBe(1);
  expect(result.stderr.toString()).toContain("Unknown command: preview");
  const bundle = await Bun.build({ entrypoints: [entry], target: "bun" });
  expect(bundle.success).toBeTrue();
  for (const output of bundle.outputs) {
    expect(await output.text()).not.toMatch(/wtf preview|Sample data only|Confirm security PIN|Open ClemSSO in browser/);
  }
});

test("redirected preview prints all commands with mock marketplace output", () => {
  const result = Bun.spawnSync([process.execPath, join(import.meta.dir, "dev.ts"), "preview"]);
  expect(result.exitCode).toBe(0);
  const output = result.stdout.toString();
  expect(output).toContain("Preview only");
  expect(output.match(/^\$ wtf.*$/gm)).toEqual([
    "$ wtf", "$ wtf new", "$ wtf info", "$ wtf build", "$ wtf login",
    "$ wtf certify cleme", "$ wtf sign --version 1.2.0", "$ wtf verify", "$ wtf publish",
    "$ wtf keys", "$ wtf revoke $fingerprint", "$ wtf pin", "$ wtf logout", "$ wtf help", "$ wtf preview",
  ]);
  expect(output).toContain("ML-DSA-87");
  expect(output).not.toContain("Planned");
});
