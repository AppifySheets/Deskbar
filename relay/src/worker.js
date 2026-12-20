// The Worker's entry (wrangler.toml's main). It only puts the two exports Cloudflare needs side by side: the request
// path from index.js and the CI hub's Durable Object class from hub.js (Deskbar task 4c8b43d7). The hub imports
// cloudflare:workers, which node --test cannot load, so the tests import index.js and never this file.
export { default } from './index.js';
export { CiHub } from './hub.js';
