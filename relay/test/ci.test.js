// Tests for the CI news routes (Deskbar task 4c8b43d7): the webhook's signature, what a delivery is turned into, who may
// hear it, and the app's connection check. The hub is a fake that records what it is handed; GitHub is a fake fetch.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHmac } from 'node:crypto';
import { handle } from '../src/index.js';
import { CHECK_HOLDS_MS, checkToken, compact, mayHear, stale, verifySignature } from '../src/ci.js';

const SECRET = 'webhook-secret';
const sign = body => `sha256=${createHmac('sha256', SECRET).update(body).digest('hex')}`;

// A fake CI_HUB binding: every fetch to the hub is recorded and answered as the real hub would.
const fakeHub = () => {
  const calls = [];
  const stub = {
    fetch: async (url, init = {}) => {
      calls.push({ url, init });
      return String(url.url ?? url).endsWith('/news') ? Response.json({ sent: 1 }) : new Response('upgraded', { status: 200 });
    },
  };
  return { calls, binding: { idFromName: name => name, get: () => stub } };
};

const limiter = (allow = true) => ({ limit: async () => ({ success: allow }) });

const env = (hub, overrides) => ({
  GITHUB_WEBHOOK_SECRET: SECRET,
  CI_HUB: hub.binding,
  CONNECT_LIMITER: limiter(),
  ...overrides,
});

const run = (overrides = {}) => ({
  action: 'completed',
  repository: { full_name: 'AppifySheets/Deskbar' },
  workflow_run: {
    id: 7, name: 'CI', head_branch: 'feat/x', head_sha: 'abc', conclusion: 'failure',
    html_url: 'https://github.com/AppifySheets/Deskbar/actions/runs/7', pull_requests: [{ number: 12 }],
    updated_at: '2026-12-20T09:00:00Z',
  },
  ...overrides,
});

const delivery = (event, payload, signature) => {
  const body = JSON.stringify(payload);
  return new Request('https://report.deskbar.app/v1/github', {
    method: 'POST',
    body,
    headers: {
      'X-GitHub-Event': event, 'X-Hub-Signature-256': signature ?? sign(body), 'User-Agent': 'GitHub-Hookshot/1',
      'Content-Length': String(Buffer.byteLength(body)),
    },
  });
};

test('a signature over the body with the secret is accepted', async () => {
  assert.equal(await verifySignature(SECRET, 'body', sign('body')), true);
});

test('a wrong, malformed or missing signature is refused', async () => {
  assert.equal(await verifySignature(SECRET, 'body', sign('other')), false);
  assert.equal(await verifySignature(SECRET, 'body', 'sha1=abc'), false);
  assert.equal(await verifySignature(SECRET, 'body', null), false);
  assert.equal(await verifySignature('', 'body', sign('body')), false);
});

test('a finished workflow run becomes a short summary', () => {
  assert.deepEqual(compact('workflow_run', run()), {
    repository: 'AppifySheets/Deskbar', kind: 'run', id: 7, name: 'CI', branch: 'feat/x', sha: 'abc',
    conclusion: 'failure', url: 'https://github.com/AppifySheets/Deskbar/actions/runs/7', pullRequests: [12],
    at: '2026-12-20T09:00:00Z',
  });
});

test('a run that is not finished is not news', () => {
  assert.equal(compact('workflow_run', run({ action: 'requested' })), null);
  assert.equal(compact('workflow_run', run({ action: 'in_progress' })), null);
});

test('a check suite of GitHub Actions is dropped, another CI app is kept', () => {
  const suite = slug => ({
    action: 'completed',
    repository: { full_name: 'AppifySheets/Deskbar' },
    check_suite: { id: 3, head_branch: 'main', head_sha: 'def', conclusion: 'failure', app: { slug, name: slug }, pull_requests: [] },
  });
  assert.equal(compact('check_suite', suite('github-actions')), null);
  const kept = compact('check_suite', suite('buildkite'));
  assert.equal(kept.kind, 'suite');
  assert.equal(kept.url, 'https://github.com/AppifySheets/Deskbar/commit/def/checks');
});

test('news goes only to connections checked for the repository owner, in any case', () => {
  assert.equal(mayHear(['appifysheets'], 'AppifySheets/Deskbar'), true);
  assert.equal(mayHear(['petre-c'], 'AppifySheets/Deskbar'), false);
  assert.equal(mayHear(undefined, 'AppifySheets/Deskbar'), false);
});

test('a check holds for twelve hours', () => {
  assert.equal(stale(1000, 1000 + CHECK_HOLDS_MS - 1), false);
  assert.equal(stale(1000, 1000 + CHECK_HOLDS_MS), true);
  assert.equal(stale(undefined, 1000), true);
});

test('the token check takes the login and the active organisations, lower case', async () => {
  const fetchImpl = async url => url.endsWith('/user')
    ? Response.json({ login: 'Petre-C' })
    : Response.json([{ organization: { login: 'AppifySheets' } }]);
  assert.deepEqual(await checkToken(fetchImpl, 't'), { ok: true, login: 'Petre-C', owners: ['petre-c', 'appifysheets'] });
});

test('a token without read:org still hears its own login', async () => {
  const fetchImpl = async url => url.endsWith('/user') ? Response.json({ login: 'someone' }) : new Response('', { status: 403 });
  assert.deepEqual((await checkToken(fetchImpl, 't')).owners, ['someone']);
});

test('a token GitHub refuses fails the check', async () => {
  assert.deepEqual(await checkToken(async () => new Response('', { status: 401 }), 't'), { ok: false, status: 401 });
});

test('a signed finished run reaches the hub', async () => {
  const hub = fakeHub();
  const response = await handle(delivery('workflow_run', run()), env(hub), async () => { throw new Error('no GitHub call'); });
  assert.equal(response.status, 202);
  assert.equal(hub.calls.length, 1);
  assert.equal(JSON.parse(hub.calls[0].init.body).conclusion, 'failure');
});

test('a delivery without a declared length is refused unread', async () => {
  const hub = fakeHub();
  const chunked = new Request('https://report.deskbar.app/v1/github', {
    method: 'POST', duplex: 'half',
    body: new ReadableStream({ start(c) { c.enqueue(new TextEncoder().encode('{}')); c.close(); } }),
    headers: { 'X-GitHub-Event': 'workflow_run', 'X-Hub-Signature-256': sign('{}') },
  });
  assert.equal((await handle(chunked, env(hub), fetch)).status, 411);
  assert.equal(hub.calls.length, 0);
});

test('an unsigned delivery is refused and the hub hears nothing', async () => {
  const hub = fakeHub();
  const response = await handle(delivery('workflow_run', run(), 'sha256=00'), env(hub), fetch);
  assert.equal(response.status, 401);
  assert.equal(hub.calls.length, 0);
});

test('without the webhook secret the route says it is not configured', async () => {
  const hub = fakeHub();
  const response = await handle(delivery('workflow_run', run()), env(hub, { GITHUB_WEBHOOK_SECRET: undefined }), fetch);
  assert.equal(response.status, 503);
});

test('a ping is answered and other events are dropped with 202', async () => {
  const hub = fakeHub();
  assert.equal((await handle(delivery('ping', { zen: 'hi' }), env(hub), fetch)).status, 200);
  assert.equal((await handle(delivery('push', { ref: 'x' }), env(hub), fetch)).status, 202);
  assert.equal((await handle(delivery('workflow_run', run({ action: 'requested' })), env(hub), fetch)).status, 202);
  assert.equal(hub.calls.length, 0);
});

const connect = headers => new Request('https://report.deskbar.app/v1/ci', {
  headers: { 'User-Agent': 'Deskbar/2.6.300', 'CF-Connecting-IP': '203.0.113.7', Upgrade: 'websocket', ...headers },
});

test('a connection with a good token reaches the hub without the token', async () => {
  const hub = fakeHub();
  const github = async url => url.endsWith('/user') ? Response.json({ login: 'petre-c' }) : Response.json([{ organization: { login: 'AppifySheets' } }]);
  const response = await handle(connect({ Authorization: 'Bearer gho_x' }), env(hub), github);
  assert.equal(response.status, 200);
  const sent = hub.calls[0].url.headers;
  assert.equal(sent.get('X-Deskbar-Owners'), 'petre-c,appifysheets');
  assert.equal(sent.get('Upgrade'), 'websocket');
  assert.equal([...sent.values()].some(v => v.includes('gho_x')), false);
});

test('a connection without a token, with a refused token, or not from the app is turned away', async () => {
  const hub = fakeHub();
  assert.equal((await handle(connect({}), env(hub), fetch)).status, 401);
  assert.equal((await handle(connect({ Authorization: 'Bearer bad' }), env(hub), async () => new Response('', { status: 401 }))).status, 401);
  assert.equal((await handle(connect({ 'User-Agent': 'curl/8' }), env(hub), fetch)).status, 400);
  assert.equal((await handle(connect({ Upgrade: '', Authorization: 'Bearer x' }), env(hub), fetch)).status, 426);
  assert.equal((await handle(connect({ Authorization: 'Bearer x' }), env(hub, { CONNECT_LIMITER: limiter(false) }), fetch)).status, 429);
  assert.equal(hub.calls.length, 0);
});
