import { resolve } from "node:path";
import { version } from "../frameworks/ts/package.json";

await Bun.build({
  entrypoints: [resolve(import.meta.dir, "src/main.tsx")],
  target: "bun",
  compile: {
    outfile: process.argv[2] ?? resolve(import.meta.dir, "dist/wtf.exe"),
    // A plugin checkout cannot supply the verifier's trust root or preloads.
    autoloadDotenv: false,
    autoloadBunfig: false,
    windows: {
      icon: resolve(import.meta.dir, "../assets/framework.ico"),
      title: "WTF CLI",
      description: "Windows Tweaking Framework CLI",
      publisher: "Windows Tweaking Framework",
      version,
    },
  },
});
