import { run, UI } from './index.js';

run({ id: 'sample.ts', name: 'TypeScript counter' }, plugin => {
  const count = UI.signal(0);
  plugin.desktop().whenAvailableWithRegionId('taskbar', 'tray', region => {
    const label = UI.textDynamic(() => `TypeScript: ${count.value()}`);
    region.widget(plugin.id(), UI.button(label, () => count.setValue(Number(count.value()) + 1)));
  });
  plugin.settings().widget('reset', UI.button(UI.text('Reset TypeScript counter'), () => count.setValue(0)));
});
