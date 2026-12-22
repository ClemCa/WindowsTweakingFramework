import { run, post, postAsync, BusContract, BusShape, QueryMatch, QueryResult, Color } from './dist/index.js';

run(async plugin => {
  plugin.queryProcessorWithCancellation('probe.query', () => 1, text =>
    QueryResult.createDynamic(text, area => {
      area.pixels(canvas => canvas.setPixel(0, 0, Color.create(1, 2, 3)));
    }));
  plugin.contribute('echo', value => value);
  plugin.contributionType('echo').get()[0].tryInvoke(echo => {
    if (echo('test') !== 'test') throw new Error('echo failed');
  });
  const bus = plugin.bus();
  QueryMatch.createAsync(1, async () => { throw new Error('lookup failed'); })
    .invokeProcess().catch(error => post(() =>
      bus.set(BusContract.create('failure', BusShape.string()), error.message)));
  let cancel;
  const cancelled = new Promise(resolve => { cancel = resolve; });
  plugin.queryProcessorAsync('probe.async', () => 1, async (text, signal) => {
    if (text === 'old') {
      signal.addEventListener('abort', () => cancel(), { once: true });
      post(() => bus.set(BusContract.create('started', BusShape.boolean()), true));
      await cancelled;
      return 'stale';
    }
    await cancelled;
    const owner = await postAsync(() => plugin.id());
    return () => QueryResult.create(`${owner}:${text}`);
  });
  void plugin.runAsync(async () => 9, value =>
    bus.set(BusContract.create('computed', BusShape.integer()), value));
  const request = BusContract.create('request', BusShape.any());
  const reply = BusContract.create('reply', BusShape.any());
  bus.handle(request, reply, payload => ({ owner: plugin.id(), payload }));
  plugin.desktop().whenAvailable('bar', bar => {
    bar.setOrder(42);
    bus.set(reply, bus.send(request, reply, ['nested', 1]));
  });
  const value = await plugin.config().readAsync('test', 7);
  post(() => bus.set(BusContract.create('ready', BusShape.integer()), value));
});
