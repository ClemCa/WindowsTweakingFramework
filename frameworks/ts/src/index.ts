import { apiVersion, Plugin } from './api.js';
import { listen } from './runtime.js';

export * from './api.js';
export { post, postAsync } from './runtime.js';

export function run(initialize: (plugin: Plugin) => void): void {
  listen(apiVersion, initialize);
}
