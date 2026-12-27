import { runDesktop, post, MenuEntry } from './dist/index.js';
import { writeFileSync } from 'node:fs';

runDesktop(plugin => {
  plugin.keyboard().listen(() => {}).dispose();
  plugin.displays();
  plugin.foregroundWindow();
  plugin.hideOverlay();
  let called = false;
  MenuEntry.createAction('Test', () => { called = true; }).invokeRun();
  if (!called) throw new Error('nested desktop callback failed');
  post(() => writeFileSync('result', plugin.id()));
});
