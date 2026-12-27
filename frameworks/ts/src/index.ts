import { apiVersion, DesktopPlugin, Plugin } from './api.js';
import { listen } from './runtime.js';

export * from './api.js';
export { post, postAsync } from './runtime.js';

export interface Metadata {
  id: string;
  name?: string;
  author?: string;
  description?: string;
  version?: string;
  website?: string;
}

export function run(metadata: Metadata, initialize: (plugin: Plugin) => void): void {
  if (process.argv.length === 3 && process.argv[2] === '--taskbar-describe') {
    process.stdout.write(JSON.stringify({ ...metadata, apiVersion }));
    return;
  }
  listen(apiVersion, initialize);
}

/** Initialize once per desktop inside an approved SDK package. */
export function runDesktop(initialize: (plugin: DesktopPlugin) => void): void {
  listen(apiVersion, initialize);
}
