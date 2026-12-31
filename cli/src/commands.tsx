/** @jsxImportSource clemtui */
import { CreateSignal, CreateTUI, Spinner, TextInput } from "clemtui";
import { mkdir } from "node:fs/promises";
import { dirname, extname, join, resolve } from "node:path";
import { parseArgs } from "node:util";
import { mint, muted, peach, violet } from "./controls";
import { Marketplace, Wallet, writeAtomic } from "./marketplace";
import { discover, planBuild } from "./project";
import { printReport } from "./shell";
import { algorithm, artifact, checkVersion, decode, sha512, trustedRoot, verifyRelease } from "./signing";

type Report = Parameters<typeof printReport>[0];
type Steps = {
  signal: AbortSignal;
  step(title: string, detail?: string): void;
  pin(): Promise<string>;
  newPIN(): Promise<string>;
};

// Keep secrets out of the command line, terminal history, selectable spans and
// redirected input. Only the current prompt owns a masked editor.
async function operation(rows: number, interactive: boolean, run: (steps: Steps) => Promise<Report | undefined>) {
  const cancel = new AbortController();
  const history: string[] = [];
  const title = CreateSignal("");
  const detail = CreateSignal("");
  const prompt = CreateSignal("");
  const error = CreateSignal("");
  let submit: ((value: string) => void) | undefined;
  let started = false, finished = false;
  const app = CreateTUI((_, onDispose) => {
    onDispose(() => { if (!finished) cancel.abort(); });
    return () => <vertical>
      <selectable>{history.map(line => <vertical height={1}><text color={muted}>{`  ${line}`}</text></vertical>)}</selectable>
      {prompt.value ? <vertical key={prompt.value}>
        <vertical height={1}><text bold color={violet}>{title.value}</text></vertical>
        <horizontal><text bold color={mint}>{`${prompt.value}  `}</text>
          <TextInput autoFocus mask width={13} maxLength={12} onSubmit={value => submit?.(value)} onCancel={() => app.stop()} />
          <text color={error.value ? peach : muted}>{error.value || "  6–12 digits  ·  Esc to cancel"}</text>
        </horizontal>
      </vertical> : <vertical>
        <vertical height={1}><Spinner color={violet} label={title.value} /></vertical>
        <vertical height={1}><selectable><text color={mint}>{`  ${detail.value}`}</text></selectable></vertical>
      </vertical>}
    </vertical>;
  }, {}, { localHeight: rows + 1 });
  function step(label: string, context = "") {
    cancel.signal.throwIfAborted();
    if (title.value) history.push(title.value);
    title.value = label;
    detail.value = context;
    if (interactive && !started) {
      started = true;
      app.run();
    }
  }
  function ask(label: string, confirm?: string) {
    if (!interactive) throw Error("PIN entry requires an interactive terminal.");
    cancel.signal.throwIfAborted();
    error.value = "";
    prompt.value = label;
    return new Promise<string>((resolve, reject) => {
      const abort = () => reject(cancel.signal.reason);
      cancel.signal.addEventListener("abort", abort, { once: true });
      submit = value => {
        if (!/^\d{6,12}$/.test(value)) { error.value = "  Use 6–12 digits."; return; }
        cancel.signal.removeEventListener("abort", abort);
        prompt.value = "";
        submit = undefined;
        if (confirm !== undefined && value !== confirm) reject(Error("PINs did not match."));
        else resolve(value);
      };
    });
  }
  let result: Report | undefined;
  try {
    result = await run({ signal: cancel.signal, step, pin: () => ask("Security PIN"),
      async newPIN() {
        const first = await ask("Create PIN");
        return ask("Confirm PIN", first);
      } });
    cancel.signal.throwIfAborted();
  } finally {
    finished = true;
    if (started) app.stop();
  }
  if (result) printReport(result);
  return !!result;
}

export async function resumePIN() {
  if (!process.env.WTF_MARKETPLACE_ROOT) return false;
  return operation(1, true, async ({ signal, step, newPIN }) => {
    const market = new Marketplace(new Wallet(await trustedRoot()), signal);
    const resumed = await market.resumePIN(() => {
      step("Finish setting up your account");
      return newPIN();
    });
    if (resumed) return { title: "Signed in", fields: [["Marketplace", market.url]] };
  });
}

function openBrowser(url: string) {
  if (process.platform !== "win32") return false;
  try {
    const system = join(process.env.SystemRoot ?? "C:\\Windows", "System32");
    return Bun.spawnSync([join(system, "rundll32.exe"), "url.dll,FileProtocolHandler", url],
      { cwd: system, stdout: "ignore", stderr: "ignore", timeout: 5000 }).success;
  } catch { return false; }
}

function project() {
  const repo = discover();
  if (!repo) throw Error("No .wtf project here.");
  if (repo.project.output === "ts")
    throw Error("A .ts build needs separate SDK files. Set output to mjs and rebuild for a single-file release.");
  return { ...repo, signed: join(repo.root, "dist", "signed", `${repo.project.id}.${repo.project.output}`) };
}

export async function releaseCommand(command: string, args: string[], interactive: boolean) {
  if (!interactive && ["publish", "pin", "revoke", "certify"].includes(command))
    throw Error("PIN entry requires an interactive terminal.");
  if (command === "sign") {
    const { values: { version } } = parseArgs({ args, options: { version: { type: "string" } } });
    if (!version) throw Error("Usage: wtf sign --version 1.0.0");
    checkVersion(version);
    const repo = project();
    const { artifact: path } = planBuild(repo);
    return operation(3, interactive, async ({ step }) => {
      step("Reading unsigned build", path);
      const wallet = new Wallet(await trustedRoot());
      const payload = await artifact(path);
      step("Signing release", `${repo.project.id} ${version} · ${algorithm}`);
      const trailer = await wallet.sign(repo.project, version, payload);
      step("Writing signed plugin", repo.signed);
      await mkdir(dirname(repo.signed), { recursive: true });
      await writeAtomic(repo.signed, [payload, trailer]);
      return { title: "Signed offline", fields: [["Release", `${repo.project.id} ${version}`], ["File", repo.signed]] };
    });
  }
  if (command === "verify" || command === "publish") {
    const publish = command === "publish";
    const { values, positionals } = parseArgs({ args, allowPositionals: true, options: { online: { type: "boolean" } } });
    if (positionals.length > 1 || publish && values.online) throw Error(`Usage: wtf ${command} [file]${publish ? "" : " [--online]"}`);
    const file = positionals.length ? resolve(positionals[0]) : project().signed;
    return operation(publish ? 4 : values.online ? 3 : 2, interactive, async ({ signal, step, pin }) => {
      step("Reading signed plugin", file);
      const root = await trustedRoot();
      const bytes = await artifact(file);
      step("Checking certificates, delegation and file digest", algorithm);
      const result = verifyRelease(root, bytes);
      const m = result.metadata;
      if (extname(file).toLowerCase() !== `.${m.format}`) throw Error("File extension disagrees with signed metadata.");
      const release = `${m.id} ${m.version} · ${m.permission}`;
      const fields: Report["fields"] = [["Release", release], ["Author", `@${result.id} · ${algorithm}`],
        ["Expires", result.expires.toISOString().slice(0, 10)]];
      if (!publish && !values.online)
        return { title: "Valid offline", fields: [...fields, ["Revocation", "Unchecked"]] };
      const market = new Marketplace(new Wallet(root), signal);
      step("Checking author key", `@${result.id}`);
      if (!publish) {
        await market.status(result);
        return { title: "Signature valid", fields: [...fields, ["Revocation", "Key active"]] };
      }
      await market.publish(result, bytes, () => {
        step(`Publishing ${release}`, market.url);
        return pin();
      });
      return { title: "Published", fields };
    });
  }
  const login = command === "login";
  if (login && !interactive) throw Error("Sign-in requires an interactive terminal.");
  const { values, positionals } = parseArgs({ args, allowPositionals: true,
    options: { "no-browser": { type: "boolean" }, rotate: { type: "boolean" } } });
  const expectsValue = command === "certify" || command === "revoke";
  if (positionals.length !== (expectsValue ? 1 : 0) || values.rotate && command !== "certify" || values["no-browser"] && !login)
    throw Error("Unexpected arguments. See wtf help.");
  return operation(login ? 2 : 1, interactive, async ({ signal, step, pin, newPIN }) => {
    const market = new Marketplace(new Wallet(await trustedRoot()), signal);
    switch (command) {
      case "login": {
        const author = await market.login(url => {
          if (values["no-browser"] || !openBrowser(url)) console.log(`Open this one-time link within 60 seconds:\n${url}`);
          step("Waiting for ClemSSO", "Sign in using your browser.");
        }, () => {
          step("Setting up your account");
          return newPIN();
        });
        return { title: "Signed in", fields: [["Marketplace", market.url], ...(author
          ? [["Author", `@${author}`] as [string, string]] : [["Next", "wtf certify <namespace>"] as [string, string]])] };
      }
      case "logout":
        step("Signing out", market.url);
        await market.logout();
        return { title: "Signed out", fields: [] };
      case "pin":
        step("Updating security PIN", market.url);
        await market.changePIN(pin, newPIN);
        return { title: "PIN saved", fields: [] };
      case "keys": {
        step("Checking author keys", market.url);
        const profile = await market.profile();
        return { title: "Author keys", fields: profile.certificates.length ? profile.certificates.map(c =>
          [c.revoked ? "Revoked" : c.expires_at.slice(0, 10), sha512(decode(c.key))]) : [["Next", "wtf certify <namespace>"]] };
      }
      case "certify": {
        const id = positionals[0];
        step(`Certifying @${id}`, market.url);
        const c = await market.certify(id, !!values.rotate, pin);
        return { title: "Author certified", fields: [["Author", `@${id}`], ["Expires", c.expires.toISOString().slice(0, 10)],
          ["SHA-512", c.fingerprint]] };
      }
      case "revoke": {
        const fingerprint = positionals[0];
        if (!/^[0-9a-f]{128}$/.test(fingerprint)) throw Error("Use a full SHA-512 fingerprint from wtf keys.");
        step(`Revoking author key ${fingerprint.slice(0, 12)}…${fingerprint.slice(-12)}`, market.url);
        await market.revoke(fingerprint, pin);
        return { title: "Author key revoked", fields: [["SHA-512", fingerprint]] };
      }
      default: throw Error("Unknown marketplace command.");
    }
  });
}
