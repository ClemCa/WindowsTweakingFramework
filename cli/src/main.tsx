#!/usr/bin/env bun
import { parseArgs } from "node:util";
import { version } from "../../frameworks/ts/package.json";
import { planBuild, create, discover, requiresDesktop, outputs } from "./project";
import { interactive } from "./ui";
import { buildInShell, help, printReport, projectReport } from "./shell";
import { releaseCommand, resumePIN } from "./commands";

const hasTerminal = process.stdin.isTTY && process.stdout.isTTY && process.env.TERM !== "dumb";
const inline = process.stdout.isTTY && process.env.TERM !== "dumb";
const noProject = "No .wtf project here. Use wtf new to create one.";

function fail(error: unknown) {
  console.error(error instanceof Error ? error.message : String(error));
  process.exitCode = 1;
}

async function main([command, ...args]: string[]) {
  if (hasTerminal && !["logout", "--version", "verify"].includes(command)) {
    const resumed = await resumePIN();
    if (resumed && (command === "login" || command === "pin")) return;
  }
  if (!command) return hasTerminal ? interactive("home", fail) : printReport(help);
  if (command === "new") {
    if (!args.length) {
      if (!hasTerminal) throw Error("Interactive mode needs a terminal. See wtf help for command-line options.");
      return interactive("new", fail);
    }
    const { values: { name, id, language, output, runtime, desktop, features } } = parseArgs({ args, options: {
      name: { type: "string" }, id: { type: "string" }, language: { type: "string" },
      output: { type: "string" }, runtime: { type: "string" }, desktop: { type: "boolean" }, features: { type: "string" },
    } });
    if (!name || !id || !language) throw Error("Specify --name, --id and --language. See wtf help.");
    const target = { language, output: output ?? outputs(language)[0].value,
      runtime: runtime ?? (language === "typescript" ? "node" : undefined) };
    return console.log(`Created ${create({ name, id, ...target, desktop: desktop ?? requiresDesktop(target),
      features: features?.split(",").map(key => key.trim()) ?? [] })}`);
  }
  if (["login", "logout", "pin", "keys", "certify", "revoke", "sign", "verify", "publish"].includes(command))
    return releaseCommand(command, args, !!hasTerminal);
  if (args.length) throw Error("Unexpected arguments. See wtf help.");
  switch (command) {
    case "--version": return console.log(version);
    case "-h": case "--help": case "help": return printReport(help);
    case "info": {
      const repo = discover();
      if (!repo) return inline ? printReport({ title: "Project info", fields: [["Project", noProject]] }) : console.log(noProject);
      if (inline) return printReport(projectReport(repo.project, repo.root));
      const { name, id, language, desktop, features, output } = repo.project;
      const runtime = language === "typescript" ? ` · ${repo.project.runtime ?? "node"}` : "";
      return console.log(`${name}  /  ${id}\n${language} ${desktop ? "desktop" : "display"} plugin · .${output}${runtime}\nFeatures: ${features.join(", ") || "none"}\n${repo.root}`);
    }
    case "build": {
      const repo = discover();
      if (!repo) throw Error(noProject);
      const plan = planBuild(repo);
      if (hasTerminal) return buildInShell(plan);
      const path = await plan.run();
      return console.log(`Unsigned development build: ${path}`);
    }
    default: throw Error(`Unknown command: ${command}. See wtf help.`);
  }
}

main(process.argv.slice(2)).catch(error => {
  if (error?.name === "AbortError") {
    console.error(process.argv[2] === "build" ? "Build cancelled." : "Cancelled.");
    process.exitCode = 130;
    return;
  }
  fail(error);
});
