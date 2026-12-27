import { read, readSync, writeSync } from 'node:fs';

const types = new Map<string, new (id: number) => Remote>();
const release: number[] = [];
const cleanup = new FinalizationRegistry<number>(id => release.push(id));
const callbacks = new Map<number, Function>();
let next = 0;
let active = false;

export class Remote {
  constructor(readonly ref: number) { cleanup.register(this, ref); }
  toJSON() { return { ref: this.ref }; }
}

export function register(name: string, type: new (id: number) => Remote) {
  types.set(name, type);
}

function decode(value: any): any {
  if (!value || typeof value !== 'object') return value;
  if (Array.isArray(value)) return value.map(decode);
  if ('json' in value) return value.json;
  if (value.type === 'callback') {
    const fn = (arg: unknown) => call(value.ref, 'invoke', [arg]);
    cleanup.register(fn, value.ref);
    return fn;
  }
  const type = types.get(value.type);
  if (!type) throw new Error(`Unknown binding type ${value.type}`);
  return new type(value.ref);
}

function save(fn: Function, once = false) {
  const id = ++next;
  callbacks.set(id, once ? (...args: unknown[]) => {
    callbacks.delete(id);
    return fn(...args);
  } : fn);
  return id;
}

function send(message: object) {
  const bytes = Buffer.from(JSON.stringify(message, (_, v) => typeof v === 'function' ? save(v) : v) + '\n');
  for (let offset = 0; offset < bytes.length;) offset += writeSync(1, bytes, offset);
}

// The host waits for a reply before sending another frame. While a call is
// outstanding, it may need to run another plugin callback on this same stack.
function receive() {
  const chunk = Buffer.allocUnsafe(8192);
  const parts: Buffer[] = [];
  for (;;) {
    const n = readSync(0, chunk, 0, chunk.length, null);
    if (!n) throw new Error('TaskbarHost closed the pipe');
    parts.push(Buffer.from(chunk.subarray(0, n)));
    if (chunk[n - 1] === 10) return JSON.parse(Buffer.concat(parts).toString());
  }
}

function dispatch(message: any) {
  try {
    for (const id of message.release ?? []) callbacks.delete(id);
    const fn = callbacks.get(message.callback);
    if (!fn) throw new Error(`Unknown callback ${message.callback}`);
    const value = fn(...message.args.map(decode));
    if (value instanceof Promise) {
      value.catch(error => post(() => { throw error; }));
      return { value: null };
    }
    return { value: value ?? null };
  } catch (error) { return { error: String(error) }; }
}

export function call(target: number, name: string, args: unknown[], async = false, signal?: AbortSignal): any {
  if (!active) throw new Error('Use post() to call the framework outside a screen callback.');
  while (args.length && args.at(-1) === undefined) args.pop();
  function invoke(complete?: number) {
    send({ target, call: name, args, complete, release: release.splice(0) });
    for (;;) {
      const message = receive();
      if ('error' in message) throw new Error(message.error);
      if ('value' in message) return decode(message.value);
      send(dispatch(message));
    }
  }
  if (!async) return invoke();
  return new Promise((resolve, reject) => {
    signal?.throwIfAborted();
    const worker = name.includes('.RunAsync(') ? new AbortController() : undefined;
    const cancel = () => send({ cancel: id });
    const id = save((value: unknown, error: string | null) => {
      signal?.removeEventListener('abort', cancel);
      if (error !== null) {
        worker?.abort();
        reject(signal?.aborted ? signal.reason : new Error(error));
      } else resolve(value);
    }, true);
    const compute = args[0] as (signal: AbortSignal) => Promise<unknown>;
    if (worker) args[0] = id;
    try { invoke(id); }
    catch (error) { callbacks.delete(id); throw error; }
    if (signal?.aborted) cancel();
    else signal?.addEventListener('abort', cancel, { once: true });
    if (worker) setImmediate(() => Promise.resolve().then(() => compute(worker.signal))
      .then(value => send({ computed: id, value: value ?? null }))
      .catch(error => send({ computed: id, error: String(error) })));
  });
}

export function post(action: () => void) {
  send({ post: save(action, true) });
}

export function postAsync<T>(action: () => T): Promise<T> {
  return new Promise((resolve, reject) => post(() => {
    try { resolve(action()); }
    catch (error) { reject(error); }
  }));
}

export function deferred<T extends Remote | void>(
  process: (signal: AbortSignal) => Promise<string | T | (() => T)>,
  text?: (value: string) => T,
) {
  const controller = new AbortController();
  let build: () => T | { error: string };
  const pending = save((cancelled: boolean) => {
    if (cancelled) return controller.abort();
    try { return build(); }
    catch (error) { return { error: String(error) }; }
  }, true);
  setImmediate(async () => {
    if (controller.signal.aborted) return;
    try {
      const result = await process(controller.signal);
      build = () => typeof result === 'string' ? text!(result) :
        typeof result === 'function' ? result() : result;
    } catch (error) { build = () => ({ error: String(error) }); }
    if (!controller.signal.aborted) send({ ready: pending });
  });
  return { pending };
}

export function listen(apiVersion: number, initialize: Function) {
  callbacks.set(0, initialize);
  send({ apiVersion });
  const buffer = Buffer.allocUnsafe(8192);
  function wait() {
    read(0, buffer, 0, buffer.length, null, (error, n) => {
      if (error || !n) return;
      const chunks = [Buffer.from(buffer.subarray(0, n))];
      while (buffer[n - 1] !== 10) {
        n = readSync(0, buffer, 0, buffer.length, null);
        if (!n) return;
        chunks.push(Buffer.from(buffer.subarray(0, n)));
      }
      active = true;
      const reply = dispatch(JSON.parse(Buffer.concat(chunks).toString()));
      // Promise continuations from a completed host task run in this scope.
      setImmediate(() => {
        active = false;
        send(reply);
        wait();
      });
    });
  }
  wait();
}
