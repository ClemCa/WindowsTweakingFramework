import { existsSync, writeSync } from 'node:fs';
import { run, post, postAsync, BusContract, BusShape, QueryPlan, QueryResult, Color, UI, MenuEntry, ShellLink, ShellLinks, Theme } from './dist/index.js';

const wait = new Int32Array(new SharedArrayBuffer(4));
run({ id: 'probe' }, plugin => {
  if (existsSync('fail-initialization')) {
    while (!existsSync('allow-init-failure')) Atomics.wait(wait, 0, 0, 10);
    throw new Error('broken init');
  }
  if (existsSync('failure-probe')) {
    registerFailureProbe(plugin);
    return;
  }
  plugin.queryProcessor('probe.query', text => QueryPlan.create(1, () =>
    QueryResult.createDynamic(text, area => {
      area.pixels(canvas => canvas.setPixel(0, 0, Color.create(1, 2, 3)));
    })));
  plugin.contribute('echo', value => value);
  plugin.contributionType('echo').get()[0].tryInvoke(echo => {
    if (echo('test') !== 'test') throw new Error('echo failed');
  });
  const bus = plugin.bus();
  if (!Number.isFinite(Date.parse(plugin.clock(1000).value()))) throw new Error('clock failed');
  const theme = plugin.themes().add('probe', 'Probe', Theme.create());
  theme.update(t => t.withAccent(Color.create(1, 2, 3)));
  if (!plugin.themes().available().value().length || theme.theme().accent().r() !== 1)
    throw new Error('theme update failed');
  const entry = MenuEntry.createAction('test', () => {});
  plugin.menu('probe.menu', () => [entry]);
  if (plugin.menuEntries('probe.menu')[0].label() !== 'test') throw new Error('menu callback failed');
  if (entry.withId('id').withConfidence(.75).confidence() !== .75 || entry.id() !== null)
    throw new Error('menu copy failed');
  if (ShellLink.create('test', 'test').withInstalled('2026-03-01').installed() !== '2026-03-01')
    throw new Error('date failed');
  const mark = name => bus.set(BusContract.create(name, BusShape.boolean()), true);
  const controller = new AbortController();
  void ShellLinks.waitForChangeAsync(controller.signal).catch(error => {
    if (error === controller.signal.reason) post(() => mark('aborted'));
  });
  controller.abort();
  plugin.config().perMonitor().signalWithStatus('status', true, error => {
    if (error) throw new Error(error);
    mark('restored');
  });
  const timer = plugin.every(10, async signal => {
    const stopped = new Promise(resolve => signal.addEventListener('abort', resolve, { once: true }));
    post(() => timer.dispose());
    await stopped;
    post(() => mark('cancelled'));
  });
  plugin.settings().widget('lazy', UI.onDemand(async () => () => {
    mark('loaded');
    return UI.text('ready');
  }));
  QueryPlan.createAsync(1, async () => { throw new Error('lookup failed'); })
    .invokeProcess().catch(error => post(() =>
      bus.set(BusContract.create('failure', BusShape.string()), error.message)));
  let cancel;
  const cancelled = new Promise(resolve => { cancel = resolve; });
  plugin.queryProcessor('probe.async', text => QueryPlan.createAsync(1, async signal => {
    if (text === 'old') {
      signal.addEventListener('abort', () => cancel(), { once: true });
      post(() => bus.set(BusContract.create('started', BusShape.boolean()), true));
      await cancelled;
      return 'stale';
    }
    await cancelled;
    const owner = await postAsync(() => plugin.id());
    return () => QueryResult.create(`${owner}:${text}`);
  }));
  void plugin.runAsync(async () => 9, value =>
    bus.set(BusContract.create('computed', BusShape.integer()), value));
  const request = BusContract.create('request', BusShape.any());
  const reply = BusContract.create('reply', BusShape.any());
  bus.handle(request, reply, payload => ({ owner: plugin.id(), payload }));
  void bus.sendAsync(request, reply, 'async').then(value => {
    if (value.payload === 'async') post(() => mark('sent'));
  });
  plugin.desktop().whenAvailable('bar', bar => {
    bar.setOrder(42);
    bus.set(reply, bus.send(request, reply, ['nested', 1]));
  });
  void plugin.config().readAsync('test', 7)
    .then(value => post(() => bus.set(BusContract.create('ready', BusShape.integer()), value)))
    .catch(error => post(() => { throw error; }));
});

function registerFailureProbe(plugin) {
  const bus = plugin.bus();
  const fault = BusContract.create('fault', BusShape.string());
  const reply = BusContract.create('reply', BusShape.any());
  const entered = BusContract.create('entered-fault', BusShape.integer());
  const ready = BusContract.create('ready', BusShape.integer());
  bus.handle(fault, reply, mode => {
    post(() => {
      bus.set(entered, process.pid);
      switch (mode) {
        case 'exit': process.exit(42); break;
        case 'malformed': writeSync(1, 'not JSON\n'); break;
        case 'stall': Atomics.wait(wait, 0, 0, 30_000); break;
        default: throw new Error('unexpected fault');
      }
    });
    return true;
  });
  plugin.desktop().whenAvailable('bar', bar => {
    bar.setOrder(42);
    bus.set(ready, 7);
  });
}
