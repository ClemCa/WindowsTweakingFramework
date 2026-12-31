import { expect, test } from "bun:test";
import { createHash, generateKeyPairSync } from "node:crypto";
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { version } from "../../frameworks/ts/package.json";
import { Marketplace, Wallet } from "./marketplace";
import { checkAuthor, create, discover, planBuild, type Project } from "./project";
import { artifact, checkVersion, generateSecret, privateKey, publicKey, sha512, signRelease, trustedRoot, verifyRelease } from "./signing";

const backend = resolve(import.meta.dir, "../../marketplace");
const entry = join(import.meta.dir, "main.tsx");
const host = "127.0.0.1";

function run(cmd: string[], cwd: string) {
  const result = Bun.spawnSync(cmd, { cwd, stdout: "pipe", stderr: "pipe" });
  if (!result.success) throw Error(`${cmd[0]} failed: ${result.stderr.toString()}`);
  return result.stdout.toString();
}

// Isolate all test credentials from the user's keychain. This preload is only
// used in the test child processes; the shipped CLI has no file-store option.
function testStore(dir: string) {
  const preload = join(dir, "test-store.ts");
  writeFileSync(preload, `
    import { readFileSync, writeFileSync } from "node:fs";
    const file = import.meta.dir + "/disposable-test-keys.json";
    const entries = Bun.file(file).size ? JSON.parse(readFileSync(file, "utf8")) : {};
    function save() { writeFileSync(file, JSON.stringify(entries), { mode: 0o600 }); }
    Bun.secrets = {
      async get({service,name}) { return entries[service + "/" + name] ?? null; },
      async set({service,name,value,persist}) {
        if (persist !== "local") throw Error("Unexpected credential persistence");
        entries[service + "/" + name] = value; save();
      },
      async delete({service,name}) { delete entries[service + "/" + name]; save(); }
    };
  `);
  return preload;
}

function provider() {
  let challenge = "";
  return Bun.serve({ hostname: host, port: 0, async fetch(req) {
    const url = new URL(req.url);
    if (url.pathname === "/api/oauth/authorize") {
      challenge = url.searchParams.get("code_challenge")!;
      const callback = new URL(url.searchParams.get("redirect_uri")!);
      callback.searchParams.set("state", url.searchParams.get("state")!);
      callback.searchParams.set("code", "test-code");
      return Response.redirect(callback, 302);
    }
    if (url.pathname === "/api/oauth/token") {
      const params = new URLSearchParams(await req.text());
      if (params.get("client_secret") !== "fixture-secret") return new Response(null, { status: 401 });
      const hash = createHash("sha256").update(params.get("code_verifier")!).digest("base64url");
      if (hash === challenge && params.get("code") === "test-code") return Response.json({ access_token: "sso-test" });
    }
    if (url.pathname === "/api/oauth/userinfo" && req.headers.get("authorization") === "Bearer sso-test")
      return Response.json({ sub: "cli-author" });
    return new Response(null, { status: 400 });
  } });
}

type Terminal = { wait(pattern: RegExp): Promise<RegExpMatchArray>; send(text: string): void };

function cli(dir: string, cwd: string, url: string) {
  const preload = testStore(dir);
  return async (args: string[], interact?: (t: Terminal) => Promise<void>, expected = 0) => {
    let output = "";
    let changed = Promise.withResolvers<void>();
    const child = Bun.spawn([process.execPath, "--no-env-file", "--preload", preload, entry, ...args], {
      cwd, env: { ...process.env, TERM: "xterm-256color", HOME: dir, USERPROFILE: dir,
        WTF_MARKETPLACE_ROOT: join(dir, "offline", "root.pem"), WTF_MARKETPLACE_URL: url },
      // Keep the login URL and fingerprints on a single line for extraction.
      terminal: { cols: ["login", "keys"].includes(args[0]) ? 420 : 80, rows: 24, data(_, bytes) {
        output += Buffer.from(bytes).toString();
        changed.resolve();
        changed = Promise.withResolvers<void>();
      } },
    });
    const timer = setTimeout(() => child.kill(), 12_000);
    const text = () => Bun.stripANSI(output);
    try {
      await interact?.({
        async wait(pattern) {
          while (true) {
            const match = text().match(pattern);
            if (match) return match;
            if (child.exitCode != null || child.signalCode) throw Error(`Missing ${pattern}: ${text()}`);
            await Promise.race([changed.promise, child.exited]);
          }
        },
        send(input) { child.terminal!.write(input); },
      });
      const code = await child.exited;
      if (code !== expected) throw Error(`wtf ${args[0]} exited ${code}: ${text()}`);
      expect(output).not.toContain("\x1b[?1049h");
      for (const secret of ["87492016", "38261590"]) expect(text()).not.toContain(secret);
      return text();
    } finally {
      clearTimeout(timer);
      if (child.exitCode == null && !child.signalCode) child.kill();
      await child.exited;
      child.terminal?.close();
    }
  };
}

// Verification must remain possible outside a checkout, with no SDK, keys,
// network or account. Never trust a plugin folder's environment or preloads.
function checkStandalone(dir: string, cwd: string, file: string) {
  const tool = join(dir, "wtf.exe");
  run([process.execPath, "--no-env-file", "compile.ts", tool], resolve(import.meta.dir, ".."));
  const root = join(dir, "offline", "root.pem");
  const env = { ...process.env, HOME: dir, USERPROFILE: dir, WTF_MARKETPLACE_URL: undefined,
    WTF_MARKETPLACE_ROOT: undefined, WTF_ROOT: undefined };
  writeFileSync(join(cwd, ".env"), `WTF_MARKETPLACE_ROOT="${root.replaceAll("\\", "/")}"\n`);
  writeFileSync(join(cwd, "bunfig.toml"), 'preload = ["./unexpected.ts"]\n');
  writeFileSync(join(cwd, "unexpected.ts"), 'throw Error("unexpected checkout preload");\n');
  expect(run([tool, "--version"], cwd).trim()).toBe(version);
  const withoutPin = Bun.spawnSync([tool, "verify", file], { cwd, env });
  expect(withoutPin.exitCode).toBe(1);
  expect(withoutPin.stderr.toString()).toContain("Set WTF_MARKETPLACE_ROOT");
  const verified = Bun.spawnSync([tool, "verify", file], { cwd, env: { ...env, WTF_MARKETPLACE_ROOT: root } });
  expect(verified.exitCode).toBe(0);
  expect(verified.stdout.toString()).toContain("Valid offline");
  expect(verified.stdout.toString()).toContain("sample.rain 1.0.0");
  const preview = Bun.spawnSync([tool, "preview"], { cwd, env });
  expect(preview.exitCode).toBe(1);
  expect(preview.stderr.toString()).toContain("Unknown command");
  const noninteractive = Bun.spawnSync([tool, "certify", "sample"], { cwd, env, stdin: "ignore" });
  expect(noninteractive.exitCode).toBe(1);
  expect(noninteractive.stderr.toString()).toContain("PIN entry requires an interactive terminal");
}

// Publish the production launcher with a recording stand-in as its only host.
// A direct launch must hand off the signed EXE, including a renamed path with
// spaces, without touching the actual Windows session or sign-in settings.
function checkLauncher(dir: string, sign: (payload: Buffer) => Buffer) {
  for (const folder of ["build", "TaskbarHost", "Launcher"]) mkdirSync(join(dir, folder));
  for (const file of ["DesktopPlugin.targets", "DesktopPluginMain.cs"])
    copyFileSync(resolve(backend, "../build", file), join(dir, "build", file));
  writeFileSync(join(dir, "TaskbarHost", "TaskbarHost.csproj"), `<Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>WinExe</OutputType></PropertyGroup>
  </Project>`);
  writeFileSync(join(dir, "TaskbarHost", "Program.cs"), `
    System.IO.File.WriteAllLines(System.Environment.GetEnvironmentVariable("WTF_TEST_HANDOFF")!, args);
    return 23;`);
  writeFileSync(join(dir, "Launcher", "Launcher.csproj"), `<Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
    <Import Project="../build/DesktopPlugin.targets" />
  </Project>`);
  run(["dotnet", "publish", "-c", "Release", "-o", "dist"], join(dir, "Launcher"));
  const plain = readFileSync(join(dir, "Launcher", "dist", "Launcher.exe"));
  const file = join(dir, "Sun update (2).exe"), handoff = join(dir, "handoff.txt");
  writeFileSync(file, Buffer.concat([plain, sign(plain)]));
  const env = { ...process.env, DOTNET_BUNDLE_EXTRACT_BASE_DIR: join(dir, "cache"), WTF_TEST_HANDOFF: handoff };
  expect(Bun.spawnSync([file, "--taskbar-describe"], { cwd: dir, env }).exitCode).toBe(1);
  expect(existsSync(handoff)).toBeFalse();
  expect(Bun.spawnSync([file], { cwd: dir, env }).exitCode).toBe(23);
  expect(readFileSync(handoff, "utf8").trimEnd().split(/\r?\n/)).toEqual(["register", file]);
}

// Exercise the actual Windows installer against the same Go service. Only the
// test process sees these disposable credentials; the installer gets public
// files, an isolated installation directory and in-process consent callbacks.
async function checkHost(dir: string, url: string, fingerprint: string, sun: Project) {
  const pem = join(dir, "offline", "root.pem");
  const root = await trustedRoot(pem);
  const secrets = JSON.parse(readFileSync(join(dir, "disposable-test-keys.json"), "utf8"));
  const service = `WindowsTweakingFramework:${sha512(root.raw)}/`;
  const author = privateKey(secrets[service + `author:${fingerprint}`]);
  const plugin = privateKey(secrets[service + `plugin:${fingerprint}:${sun.id}`]);
  const replacement = privateKey(generateSecret());
  const build = join(dir, sun.name, "dist");
  const plain = await artifact(join(build, sun.id + ".exe"));
  const original = await artifact(join(build, "signed", sun.id + ".exe"));
  const first = JSON.parse(Buffer.from(original.subarray(plain.length + "\n// WTF-SIGNATURE-V1 ".length, -1)
    .toString(), "base64").toString());
  const active = JSON.parse(readFileSync(join(dir, ".wtf", "certificates", sha512(root.raw).slice(0, 32), "sample.json"), "utf8"));
  const second = Object.keys(secrets).find(k => k.startsWith(service + "author:") && !k.endsWith(fingerprint))!;
  const next = privateKey(secrets[second]);
  for (const [file, chain, a, key] of [
    ["same", first, author, plugin], ["plugin", first, author, replacement],
    ["author", active, next, plugin], ["both", active, next, replacement],
  ] as const) {
    const trailer = signRelease(root, chain, a, key, sun, "2.0.0", plain);
    writeFileSync(join(dir, file + ".exe"), Buffer.concat([plain, trailer]));
  }
  writeFileSync(join(dir, "mismatch.exe"), Buffer.concat([plain,
    signRelease(root, first, author, plugin, { ...sun, desktop: true }, "2.0.0", plain)]));
  checkLauncher(dir, bytes => signRelease(root, first, author, plugin, sun, "2.0.0", bytes));
  // This signed update passes verification and discovery, then fails during
  // asynchronous startup on an attached display. The installed build must survive.
  const broken: Project = { ...sun, language: "typescript", output: "mjs", runtime: "bun" };
  mkdirSync(join(dir, "failure"));
  const failure = create(broken, join(dir, "failure"));
  writeFileSync(join(failure, "main.ts"), `import { run } from "./sdk.mjs";
    run({ id: "sample.sun", name: "Sun" }, () => { throw Error("fixture initialization failed"); });`);
  const payload = await artifact(await planBuild(discover(failure)!).run());
  writeFileSync(join(dir, "broken.mjs"), Buffer.concat([payload,
    signRelease(root, first, author, plugin, broken, "2.1.0", payload)]));
  const result = Bun.spawnSync(["dotnet", "test", "tests/Core.Tests", "-c", "Release", "--nologo",
    "--filter", "FullyQualifiedName~CliSignedReleases"], {
    cwd: resolve(backend, ".."), stdout: "pipe", stderr: "pipe",
    env: { ...process.env, WTF_TEST_RELEASES: dir, WTF_MARKETPLACE_ROOT: pem, WTF_MARKETPLACE_URL: url },
  });
  if (!result.success) throw Error(`${result.stdout}\n${result.stderr}`);
  expect(result.stdout.toString()).toContain("Passed");
}

test("the marketplace profile requires ML-DSA-87, a namespace and a numeric version", () => {
  for (const id of ["core", "wtf", "marketplace", "nul", "com1", "Me", "my.id", "../author", "a".repeat(64)])
    expect(() => checkAuthor(id)).toThrow();
  for (const version of ["01.1.1", "1.1", "1.2.3-beta", "1.2.3.4", "1.2.1234567890"])
    expect(() => checkVersion(version)).toThrow();
  expect(() => publicKey(generateKeyPairSync("ml-dsa-65").publicKey)).toThrow("ML-DSA-87");
});

test("a real Go issuer accepts CLI signatures, and offline verification needs just the pinned root", async () => {
  const dir = mkdtempSync(join(tmpdir(), "wtf-market-"));
  const sso = provider();
  const reservation = Bun.serve({ hostname: host, port: 0, fetch: () => new Response() });
  const url = reservation.url.origin;
  const ca = join(dir, "ca.exe"), server = join(dir, "marketplace.exe");
  const rootDir = join(dir, "offline"), issuerDir = join(dir, "issuer");
  let service: Bun.Subprocess | undefined;
  try {
    run(["go", "build", "-o", ca, "./cmd/ca"], backend);
    run(["go", "test", "-c", "-o", server, "."], backend);
    run([ca, "init", rootDir], dir);
    run([ca, "issue", rootDir, issuerDir], dir);
    run([ca, "pin", join(issuerDir, "pin.key")], dir);
    const app = join(dir, "app");
    mkdirSync(app);
    const secretFile = join(app, ".env");
    run([ca, "export", issuerDir, secretFile], dir);
    writeFileSync(secretFile, `# BEGIN CLEMPLOY PROJECT SECRETS\nCLEMSSO_CLIENT_ID=wtf-test\nCLEMSSO_CLIENT_SECRET=fixture-secret\n${readFileSync(secretFile, "utf8")}# END CLEMPLOY PROJECT SECRETS\n`);
    const root = await trustedRoot(join(rootDir, "root.pem"));
    const market = new Marketplace(new Wallet(root), new AbortController().signal, "");
    expect(market.url).toBe(readFileSync(join(backend, "origin.txt"), "utf8").trim());
    const cwd = create({ name: "Rain", id: "sample.rain", language: "typescript",
      desktop: false, output: "mjs", runtime: "bun", features: [] }, dir);
    const plan = planBuild(discover(cwd)!);
    const plain = await artifact(await plan.run());
    const wtf = cli(dir, cwd, url);
    const pin = async (t: Terminal) => { await t.wait(/Security PIN/); t.send("87492016\r"); };
    const signIn = async (t: Terminal) => {
      const [, link] = await t.wait(/(http:\/\/127\.0\.0\.1:\d+\/auth\/start\?ticket=[\w-]{43})/);
      expect(new URL(link).origin).toBe(url);
      await t.wait(/Sign in using your browser/);
      const start = await fetch(link, { redirect: "manual" });
      expect(start.status).toBe(302);
      const cookie = start.headers.get("set-cookie")!.split(";")[0];
      const authURL = start.headers.get("location")!;
      expect(new URL(authURL).origin).toBe(sso.url.origin);
      expect((await fetch(link, { redirect: "manual" })).status).toBe(410);
      const ssoResponse = await fetch(authURL, { redirect: "manual" });
      const callback = ssoResponse.headers.get("location")!;
      expect(new URL(callback).origin).toBe(url);
      const page = await (await fetch(callback, { headers: { cookie } })).text();
      expect(page).not.toContain("user_code");
      expect(page).not.toContain("<form");
      expect(page).toContain("Signed in with ClemSSO");
    };
    await reservation.stop(true);
    const processHandle = Bun.spawn([server, "-test.run=^TestCLIService$"], { cwd: app, env: { ...process.env, CLEMSSO_CLIENT_ID: undefined,
      CLEMSSO_CLIENT_SECRET: undefined, CLEMSSO_ORIGIN: sso.url.origin, MARKETPLACE_ORIGIN: url, MARKETPLACE_ADDR: new URL(url).host,
      DB_URL: undefined, DB_TOKEN: undefined, WTF_TEST_MARKET_SERVICE: "1",
      MARKETPLACE_CA: undefined, MARKETPLACE_PIN_KEY: undefined, MARKETPLACE_CREDENTIALS_BASE64: undefined,
    }, stderr: "pipe" });
    service = processHandle;
    const start = await processHandle.stderr.getReader().read();
    expect(new TextDecoder().decode(start.value)).toContain("Serving marketplace");
    // Cancellation and mismatched PINs retain the authenticated session.
    expect(await wtf(["login", "--no-browser"], async t => {
      await signIn(t);
      await t.wait(/Create PIN/);
      t.send("\x03");
    }, 130)).toContain("Cancelled");
    expect(await wtf([], async t => {
      await t.wait(/Create PIN/);
      t.send("87492016\r");
      await t.wait(/Confirm PIN/);
      t.send("38261590\r");
    }, 1)).toContain("PINs did not match");
    expect(await wtf(["login", "--no-browser"], async t => {
      await t.wait(/Create PIN/);
      t.send("87492016\r");
      await t.wait(/Confirm PIN/);
      t.send("87492016\r");
    })).toContain("Signed in");
    expect(await wtf(["login", "--no-browser"], signIn)).toContain("Signed in");
    expect(await wtf(["certify", "sample"], async t => {
      await t.wait(/Security PIN/);
      t.send("13\r");
      await t.wait(/Use 6.12 digits/);
      t.send("\x1b");
    }, 130)).toContain("Cancelled");
    expect(await wtf(["certify", "sample"], async t => {
      await t.wait(/Security PIN/);
      t.send("38261590\r");
    }, 1)).toContain("permission denied");
    expect(await wtf(["keys"])).toContain("wtf certify");
    expect(await wtf(["certify", "sample"], pin)).toContain("Author certified");
    const fingerprint = (await wtf(["keys"])).match(/[0-9a-f]{128}/)![0];
    expect(await wtf(["sign", "--version", "1.0.0"])).toContain("Signed offline");
    const path = join(cwd, "dist", "signed", "sample.rain.mjs");
    const bytes = await artifact(path);
    expect(bytes.subarray(0, plain.length).equals(plain)).toBeTrue();
    expect(readFileSync(plan.artifact).equals(plain)).toBeTrue();
    const verified = verifyRelease(root, bytes);
    expect(verified.metadata).toMatchObject({ id: "sample.rain", runtime: "bun", version: "1.0.0", sha512: sha512(plain) });
    expect(() => verifyRelease(root, bytes, verified.expires.getTime())).toThrow("expired");
    const modified = Buffer.from(bytes);
    modified[plain.length - 1] ^= 1;
    expect(() => verifyRelease(root, modified)).toThrow("digest");
    const changed = join(dir, "changed.mjs");
    writeFileSync(changed, modified);
    expect(await wtf(["verify", changed], undefined, 1)).toContain("digest mismatch");
    expect(await wtf(["publish", changed], undefined, 1)).toContain("digest mismatch");
    const wrongFormat = join(dir, "changed.exe");
    writeFileSync(wrongFormat, bytes);
    expect(await wtf(["verify", wrongFormat], undefined, 1)).toContain("File extension");
    const marker = Buffer.from("\n// WTF-SIGNATURE-V1 ");
    const json = Buffer.from(bytes.subarray(plain.length + marker.length, -1).toString(), "base64").toString();
    const modifiedEnvelope = (value: string) => Buffer.concat([plain, marker, Buffer.from(Buffer.from(value).toString("base64") + "\n")]);
    expect(() => verifyRelease(root, modifiedEnvelope(json.replace('"version":"1.0.0"', '"version":"2.0.0"')))).toThrow("release signature");
    expect(() => verifyRelease(root, modifiedEnvelope(json.replace("sample.rain", "sample.other")))).toThrow("delegation");
    expect(() => verifyRelease(root, modifiedEnvelope(json + " "))).toThrow("Noncanonical");
    expect(() => verifyRelease(root, bytes.subarray(0, -1))).toThrow();
    expect(() => verifyRelease(root, Buffer.concat([bytes, bytes.subarray(plain.length)]))).toThrow();
    expect(run([process.execPath, path, "--taskbar-describe"], cwd)).toContain("sample.rain");
    expect(await wtf(["verify", "--online"])).toContain("Key active");
    expect(await wtf(["publish"], pin)).toContain("Published");
    const download = url + "/plugin/download?id=sample.rain";
    expect(Buffer.from(await (await fetch(download)).arrayBuffer()).equals(bytes)).toBeTrue();
    expect(await wtf(["publish"], pin, 1)).toContain("version already published");
    // Renewal must preserve the author key and the validity of earlier bytes.
    expect(await wtf(["certify", "sample"], pin)).toContain("Author certified");
    expect((await wtf(["keys"])).match(/[0-9a-f]{128}/g)).toEqual([fingerprint]);
    expect(await wtf(["verify", "--online"])).toContain("Key active");
    expect(await wtf(["sign", "--version", "1.0.1"])).toContain("Signed offline");
    writeFileSync(join(dir, "renewed.mjs"), await artifact(path));
    writeFileSync(path, bytes);

    // Include a native EXE, a managed DLL and an apphost with an existing
    // single-file bundle. Never launch the installer during a test.
    const projects: Project[] = [
      { id: "sample.gauge", name: "Gauge", language: "go", output: "exe", desktop: false, features: [] },
      { id: "sample.clock", name: "Clock", language: "csharp", output: "dll", desktop: true, features: [] },
      { id: "sample.sun", name: "Sun", language: "csharp", output: "exe", desktop: false, features: [] },
    ];
    for (const project of projects) {
      const rootDir = create(project, dir);
      const unsigned = await artifact(await planBuild(discover(rootDir)!).run());
      const tool = cli(dir, rootDir, url);
      expect(await tool(["sign", "--version", "1.2.3"])).toContain("Signed offline");
      const path = join(rootDir, "dist", "signed", `${project.id}.${project.output}`);
      const signed = await artifact(path);
      expect(signed.subarray(0, unsigned.length).equals(unsigned)).toBeTrue();
      expect(verifyRelease(root, signed).metadata).toMatchObject({ id: project.id, format: project.output,
        runtime: "", permission: project.desktop ? "desktop" : "display", sha512: sha512(unsigned) });
      if (project.language === "go") expect(run([path, "--taskbar-describe"], rootDir)).toContain(project.id);
      if (project.output === "dll") expect(run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
        "[Reflection.AssemblyName]::GetAssemblyName((Resolve-Path dist/signed/sample.clock.dll)).Name"], rootDir).trim()).toBe(project.id);
      expect(await tool(["publish"], pin)).toContain("Published");
      const response = await fetch(url + "/plugin/download?id=" + project.id);
      expect(Buffer.from(await response.arrayBuffer()).equals(signed)).toBeTrue();
    }

    const source = create({ id: "sample.source", name: "Source", language: "typescript", output: "ts",
      runtime: "node", desktop: false, features: [] }, dir);
    expect(await cli(dir, source, url)(["sign", "--version", "1.0.0"], undefined, 1)).toContain("separate SDK files");
    expect(await wtf(["certify", "sample", "--rotate"], pin)).toContain("Author certified");
    run([ca, "init", join(dir, "unrelated")], dir);
    await checkHost(dir, url, fingerprint, projects[2]);
    expect(await wtf(["revoke", fingerprint], pin)).toContain("Author key revoked");
    expect(await wtf(["verify", "--online"], undefined, 1)).toContain("revoked");
    expect((await fetch(download)).status).toBe(404);
    expect(await wtf(["pin"], async t => {
      await pin(t);
      await t.wait(/Create PIN/);
      t.send("38261590\r");
      await t.wait(/Confirm PIN/);
      t.send("38261590\r");
    })).toContain("PIN saved");
    expect(await wtf(["certify", "sample"], pin, 1)).toContain("permission denied");
    expect(await wtf(["logout"])).toContain("Signed out");
    expect(await wtf(["keys"], undefined, 1)).toContain("Sign in with wtf login");
    service.kill();
    await service.exited;
    const original = join(dir, "sample.rain-1.0.0.mjs");
    writeFileSync(original, bytes);
    // No API calls or login needed to use the replacement key.
    expect(await wtf(["sign", "--version", "1.1.0"])).toContain("Signed offline");
    const rotated = verifyRelease(root, await artifact(path));
    expect(rotated.metadata.version).toBe("1.1.0");
    expect(rotated.proof.key).not.toBe(verified.proof.key);
    rmSync(join(dir, "disposable-test-keys.json"));
    rmSync(join(dir, ".wtf"), { recursive: true });
    expect(await wtf(["verify", original])).toContain("Unchecked");
    expect(await wtf(["verify", path])).toContain("sample.rain 1.1.0");
    const other = await trustedRoot(join(dir, "unrelated", "root.pem"));
    expect(() => verifyRelease(other, bytes)).toThrow();
    checkStandalone(dir, cwd, original);
  } finally {
    if (service?.exitCode == null && service && !service.signalCode) service.kill();
    await service?.exited;
    await sso.stop(true);
    await reservation.stop(true);
    rmSync(dir, { recursive: true, force: true });
  }
}, 300_000);
