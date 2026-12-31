import { X509Certificate } from "node:crypto";
import { mkdir, readFile, rename, rm, writeFile } from "node:fs/promises";
import { homedir } from "node:os";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import defaultOrigin from "../../marketplace/origin.txt" with { type: "text" };
import { algorithm, checkChain, decode, enrollment, generateSecret, privateKey,
  publicKey, sha512, signRelease, type Chain, type verifyRelease } from "./signing";
import { checkAuthor, type Project } from "./project";

type Credentials = Pick<typeof Bun.secrets, "get" | "set" | "delete">;
type Verified = ReturnType<typeof verifyRelease>;
type Device = { login_url: string; device_code: string; interval: number; expires_in: number };
type Session = {
  status: "approved"; access_token: string; refresh_token: string; needs_pin: boolean; author: string;
};
const pendingPIN = "setup:";
type Certificate = Chain & { id: string; keyType: string; key: string; expires_at: string; revoked: boolean };
type Profile = { id: string; certificates: Certificate[] };

function validateSession(s: Session) {
  const token = /^[\w-]{43}\.[\w-]{43}$/;
  if (s?.status !== "approved" || typeof s.access_token !== "string" || typeof s.refresh_token !== "string" ||
      !token.test(s.access_token) || !token.test(s.refresh_token) || s.access_token === s.refresh_token ||
      typeof s.needs_pin !== "boolean" || typeof s.author !== "string")
    throw Error("Invalid marketplace session.");
  if (s.author) checkAuthor(s.author);
}

function origin(url: URL) {
  if (url.username || url.password || (url.protocol !== "https:" &&
      !(url.protocol === "http:" && ["localhost", "127.0.0.1", "[::1]"].includes(url.hostname))))
    throw Error("The marketplace and ClemSSO require HTTPS outside loopback.");
  return url.origin;
}

export async function writeAtomic(path: string, parts: Buffer[]) {
  const tmp = `${path}.${crypto.randomUUID()}.tmp`;
  try {
    await writeFile(tmp, parts, { flag: "wx", mode: 0o600 });
    await rename(tmp, path);
  } finally { await rm(tmp, { force: true }); }
}

// The signed release is independent of the checkout. Only public certificates
// live on disk; private keys and refresh tokens stay in the OS credential store.
export class Wallet {
  readonly #service: string;
  readonly #cache: string;
  constructor(readonly root: X509Certificate, private readonly credentials: Credentials = Bun.secrets,
      cache = join(homedir(), ".wtf", "certificates")) {
    const fingerprint = sha512(root.raw);
    this.#service = `WindowsTweakingFramework:${fingerprint}`;
    this.#cache = join(cache, fingerprint.slice(0, 32));
  }

  get(name: string) { return this.credentials.get({ service: this.#service, name }); }
  async save(name: string, value: string) {
    await this.credentials.set({ service: this.#service, name, value, persist: "local" });
  }
  async remove(name: string) { await this.credentials.delete({ service: this.#service, name }); }

  async chain(id: string) {
    checkAuthor(id);
    try { return JSON.parse(await readFile(join(this.#cache, `${id}.json`), "utf8")) as Chain; }
    catch (e) {
      if ((e as NodeJS.ErrnoException).code === "ENOENT") return;
      throw e;
    }
  }

  async activate(id: string, chain: Chain) {
    checkAuthor(id);
    await mkdir(this.#cache, { recursive: true, mode: 0o700 });
    await writeAtomic(join(this.#cache, `${id}.json`), [Buffer.from(JSON.stringify({
      issuer: chain.issuer, certificate: chain.certificate,
    }))]);
  }

  async retire(id: string, fingerprint: string) {
    const active = await this.chain(id);
    if (!active) return;
    // Removing a local reference still works after the certificate expires.
    const cert = new X509Certificate(decode(active.certificate));
    if (sha512(decode(publicKey(cert.publicKey))) === fingerprint) await rm(join(this.#cache, `${id}.json`), { force: true });
  }

  async sign(project: Project, version: string, payload: Buffer) {
    const id = project.id.split(".")[0];
    const active = await this.chain(id);
    if (!active) throw Error(`Run wtf certify ${id} before signing.`);
    const { author: cert } = checkChain(this.root, id, active);
    const fp = sha512(decode(publicKey(cert.publicKey)));
    const secret = await this.get(`author:${fp}`);
    if (!secret) throw Error(`Author key unavailable. To replace it, run wtf certify ${id} --rotate.`);
    const name = `plugin:${fp}:${project.id}`;
    let plugin = await this.get(name);
    if (!plugin) {
      plugin = generateSecret();
      await this.save(name, plugin);
    }
    return signRelease(this.root, active, privateKey(secret), privateKey(plugin), project, version, payload);
  }
}

class APIError extends Error {
  constructor(readonly status: number, message: string) { super(message); }
}

export class Marketplace {
  readonly url: string;
  readonly #session: string;
  constructor(readonly wallet: Wallet, private readonly signal: AbortSignal, url = process.env.WTF_MARKETPLACE_URL) {
    url ||= defaultOrigin.trim();
    this.url = origin(new URL(url));
    if (this.url !== url.replace(/\/$/, "")) throw Error("Use a marketplace origin without a path, query or fragment.");
    this.#session = `session:${sha512(this.url)}`;
  }

  private async request<T>(path: string, bearer?: string, body?: object): Promise<T> {
    const headers = new Headers();
    if (bearer) headers.set("Authorization", `Bearer ${bearer}`);
    const multipart = body instanceof FormData;
    if (body && !multipart) headers.set("Content-Type", "application/json");
    const result = await fetch(this.url + path, {
      method: body ? "POST" : "GET", headers, redirect: "error", cache: "no-store",
      signal: AbortSignal.any([this.signal, AbortSignal.timeout(multipart ? 300_000 : 20_000)]),
      body: multipart ? body : body && JSON.stringify(body),
    });
    if (!result.ok) {
      const data = await result.json().catch(() => undefined) as { error?: string } | undefined;
      const message = typeof data?.error === "string" && /^[ -~]{1,160}$/.test(data.error) ? data.error : "Request failed";
      throw new APIError(result.status, `${message} (${result.status}).`);
    }
    return result.status === 204 ? undefined as T : await result.json() as T;
  }

  async login(show: (url: string) => void, createPIN: () => Promise<string>) {
    const device = await this.request<Device>("/auth/login", undefined, {});
    const url = new URL(device.login_url);
    if (origin(url) !== this.url || url.hash || url.pathname !== "/auth/start" ||
        !/^\?ticket=[\w-]{43}$/.test(url.search) ||
        !/^[\w-]{43}$/.test(device.device_code) ||
        !Number.isInteger(device.expires_in) || device.expires_in < 1 ||
        !Number.isInteger(device.interval) || device.interval < 1) throw Error("Invalid login response.");
    const until = Date.now() + Math.min(device.expires_in, 600) * 1000;
    show(url.href);
    while (Date.now() < until) {
      await delay(Math.min(10, Math.max(1, device.interval)) * 1000, undefined, { signal: this.signal });
      const reply = await this.request<Session | { status: "pending" | "denied" | "expired" }>("/auth/status", device.device_code);
      if (reply.status === "pending") continue;
      if (reply.status !== "approved") throw Error(reply.status === "denied" ? "Sign-in denied." : "Sign-in expired.");
      validateSession(reply);
      await this.saveSession(reply);
      if (reply.needs_pin) await this.enroll(reply, createPIN);
      return reply.author;
    }
    throw Error("Sign-in expired.");
  }

  // Persist the setup flag and rotating refresh token in one credential before
  // showing any cancellable prompt. Never persist the PIN or access token.
  private saveSession({ refresh_token, needs_pin }: Session) {
    return this.wallet.save(this.#session, needs_pin ? pendingPIN + refresh_token : refresh_token);
  }

  private async savedSession() {
    const raw = await this.wallet.get(this.#session);
    if (!raw) return;
    const needs_pin = raw.startsWith(pendingPIN);
    return { needs_pin, refresh_token: needs_pin ? raw.slice(pendingPIN.length) : raw };
  }

  private async enroll(s: Session, createPIN: () => Promise<string>) {
    await this.request("/auth/pin", s.access_token, { pin: await createPIN() });
    await this.saveSession({ ...s, needs_pin: false });
  }

  async resumePIN(createPIN: () => Promise<string>) {
    const saved = await this.savedSession();
    if (!saved?.needs_pin) return false;
    // Another device may already have completed enrollment or revoked this session.
    let s: Session;
    try { s = await this.refresh(saved.refresh_token); }
    catch (e) {
      if (!(e instanceof APIError && e.status === 401)) throw e;
      await this.wallet.remove(this.#session);
      return false;
    }
    if (s.needs_pin) await this.enroll(s, createPIN);
    return true;
  }

  private async refresh(refresh_token: string) {
    const session = await this.request<Session>("/auth/refresh", undefined, { refresh_token });
    validateSession(session);
    await this.saveSession(session);
    return session;
  }

  private async session() {
    const saved = await this.savedSession();
    if (!saved) throw Error("Sign in with wtf login first.");
    try {
      return await this.refresh(saved.refresh_token);
    } catch (e) {
      if (e instanceof APIError && e.status === 401) throw Error("Session expired. Run wtf login.");
      throw e;
    }
  }

  async logout() {
    const saved = await this.savedSession();
    if (!saved) return;
    try { await this.request("/auth/logout", undefined, { refresh_token: saved.refresh_token }); }
    catch (e) { if (!(e instanceof APIError && e.status === 401)) throw e; }
    await this.wallet.remove(this.#session);
  }

  private async approve(s: Session, operation: string, pin: () => Promise<string>) {
    if (s.needs_pin) throw Error("Create your security PIN with wtf pin.");
    const response = await this.request<{ otc: string }>("/auth/otc", s.access_token, { operation, pin: await pin() });
    if (!/^[\w-]{43}$/.test(response.otc)) throw Error("Invalid PIN approval.");
    return response.otc;
  }

  async changePIN(current: () => Promise<string>, create: () => Promise<string>) {
    const s = await this.session();
    if (s.needs_pin) return this.enroll(s, create);
    const otc = await this.approve(s, "/auth/pin", current);
    await this.request("/auth/pin", s.access_token, { otc, pin: await create() });
  }

  async profile() {
    return this.request<Profile>("/author/info", (await this.session()).access_token);
  }

  async certify(id: string, rotate: boolean, pin: () => Promise<string>) {
    checkAuthor(id);
    const s = await this.session();
    if (s.author && s.author !== id) throw Error(`This account already owns @${s.author}.`);
    const profile = await this.request<Profile>("/author/info", s.access_token);
    let key;
    if (!rotate && profile.certificates.length) {
      for (const c of [...profile.certificates].reverse()) {
        if (c.revoked) continue;
        const existing = await this.wallet.get(`author:${sha512(decode(c.key))}`);
        if (existing && publicKey(privateKey(existing)) === c.key) {
          key = privateKey(existing);
          break;
        }
      }
      if (!key) throw Error(`No active author key on this machine. Use wtf certify ${id} --rotate to issue a new key.`);
    }
    const otc = await this.approve(s, "/author/certify", pin);
    if (!key) {
      const secret = generateSecret();
      key = privateKey(secret);
      await this.wallet.save(`author:${sha512(decode(publicKey(key)))}`, secret);
    }
    const req = enrollment(this.wallet.root, id, key, otc);
    const c = await this.request<Certificate>("/author/certify", s.access_token, req);
    const { author: cert } = checkChain(this.wallet.root, id, c);
    if (c.revoked || c.keyType !== algorithm || c.id !== id || c.key !== req.key || publicKey(cert.publicKey) !== req.key)
      throw Error("Issued certificate does not match the requested key.");
    await this.wallet.activate(id, c);
    return { fingerprint: sha512(decode(req.key)), expires: cert.validToDate };
  }

  async revoke(fingerprint: string, pin: () => Promise<string>) {
    const s = await this.session();
    const p = await this.request<Profile>("/author/info", s.access_token);
    const cert = p.certificates.find(c => !c.revoked && sha512(decode(c.key)) === fingerprint);
    if (!cert) throw Error("No matching active key. Run wtf keys to list fingerprints.");
    const otc = await this.approve(s, "/author/revoke", pin);
    await this.request("/author/revoke", s.access_token, { otc, key: cert.key });
    await this.wallet.retire(p.id, fingerprint);
  }

  async status(release: Verified) {
    const result = await this.request<{ valid: boolean; author: string; revoked: boolean }>("/author/verify", undefined, release.proof);
    if (result.revoked) throw Error("Author key revoked.");
    if (result.valid !== true || result.author !== release.id) throw Error("Author key is not active.");
  }

  async publish(verified: Verified, file: Buffer<ArrayBuffer>, pin: () => Promise<string>) {
    const s = await this.session();
    if (s.author !== verified.id) throw Error(`This session does not own @${verified.id}.`);
    await this.status(verified);
    const data = new FormData();
    data.set("otc", await this.approve(s, "/plugin/publish", pin));
    data.set("plugin", new Blob([file]), `${verified.metadata.id}.${verified.metadata.format}`);
    const result = await this.request<{ file_sha512: string }>("/plugin/publish", s.access_token, data);
    if (result.file_sha512 !== sha512(file)) throw Error("Published file digest did not match.");
  }
}
