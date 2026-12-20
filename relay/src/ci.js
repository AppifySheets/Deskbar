// CI news for Deskbar: the pure half of the relay's GitHub webhook route (Deskbar task 4c8b43d7).
//
// WHY: Deskbar learns about pull requests and CI runs by asking GitHub once a minute (RepoWatchPoll in the app). GitHub
// can also TELL: an organisation webhook posts every finished workflow run to this Worker, which checks the webhook's
// signature and passes a short summary on to every Deskbar that is connected and allowed to see that repository. The
// app then looks at once instead of at its next tick. The minute poll stays as the fallback, so a lost delivery or a
// PC that was asleep loses nothing; the webhook only makes the news early.
//
// This file has no Cloudflare imports, so node --test runs it as it is. The Durable Object that keeps the sockets is
// in hub.js, the routes in index.js.

const encoder = new TextEncoder();

/** The webhook events the relay passes on; everything else is answered 202 and dropped. */
export const EVENTS = ['workflow_run', 'check_suite'];

/** How long a connection's GitHub check holds before the hub asks the app to reconnect and be checked again. */
export const CHECK_HOLDS_MS = 12 * 60 * 60 * 1000;

/**
 * Checks GitHub's X-Hub-Signature-256 header ("sha256=<hex>") against the raw body and the webhook secret.
 * The comparison runs over every byte whatever it finds, so its timing says nothing about where a forgery went wrong.
 */
export const verifySignature = async (secret, body, header) => {
  if (!secret || typeof header !== 'string' || !header.startsWith('sha256=')) return false;
  const key = await crypto.subtle.importKey('raw', encoder.encode(secret), { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  // The body as GitHub sent it (bytes); a string is encoded as UTF-8, for the tests.
  const mac = new Uint8Array(await crypto.subtle.sign('HMAC', key, typeof body === 'string' ? encoder.encode(body) : body));
  const expected = [...mac].map(b => b.toString(16).padStart(2, '0')).join('');
  const given = header.slice('sha256='.length).toLowerCase();
  if (given.length !== expected.length) return false;
  let difference = 0;
  for (let i = 0; i < expected.length; i++) difference |= expected.charCodeAt(i) ^ given.charCodeAt(i);
  return difference === 0;
};

const numbersOf = pulls => Array.isArray(pulls) ? pulls.map(p => p?.number).filter(Number.isInteger) : [];

/**
 * The short form of one webhook delivery that goes to the apps, or null when it is not news: only a FINISHED run or
 * suite is passed on (a red one is the point, a green one ends a wait just as well). A check suite made by GitHub
 * Actions is dropped, because its workflow_run already says the same thing with the run's own link; a suite from any
 * other CI app is kept, since nothing else would tell of it.
 *
 * Shape: { repository, kind: 'run'|'suite', id, name, branch, sha, conclusion, url, pullRequests: [n], at }
 */
export const compact = (event, payload) => {
  if (!payload || payload.action !== 'completed') return null;
  const repository = payload.repository?.full_name;
  if (typeof repository !== 'string') return null;

  if (event === 'workflow_run') {
    const run = payload.workflow_run ?? {};
    return {
      repository,
      kind: 'run',
      id: run.id ?? null,
      name: run.name ?? null,
      branch: run.head_branch ?? null,
      sha: run.head_sha ?? null,
      conclusion: run.conclusion ?? null,
      url: run.html_url ?? null,
      pullRequests: numbersOf(run.pull_requests),
      at: run.updated_at ?? null,
    };
  }

  if (event === 'check_suite') {
    const suite = payload.check_suite ?? {};
    if (suite.app?.slug === 'github-actions') return null;
    return {
      repository,
      kind: 'suite',
      id: suite.id ?? null,
      name: suite.app?.name ?? null,
      branch: suite.head_branch ?? null,
      sha: suite.head_sha ?? null,
      conclusion: suite.conclusion ?? null,
      url: suite.head_sha ? `https://github.com/${repository}/commit/${suite.head_sha}/checks` : null,
      pullRequests: numbersOf(suite.pull_requests),
      at: suite.updated_at ?? null,
    };
  }

  return null;
};

/** The owner part of "owner/repo", lower case, since GitHub logins and organisation names ignore case. */
export const ownerOf = repository => String(repository).split('/')[0].toLowerCase();

/** Whether a connection checked for these owners (lower case) may hear news about this repository. */
export const mayHear = (owners, repository) => Array.isArray(owners) && owners.includes(ownerOf(repository));

/** Whether a connection checked at `checkedAt` must be checked again (CHECK_HOLDS_MS) before it hears more. */
export const stale = (checkedAt, now) => !(Number.isFinite(checkedAt) && now - checkedAt < CHECK_HOLDS_MS);

/**
 * Who the app's GitHub token belongs to and which owners' news it may hear: its own login, and every organisation it
 * is an ACTIVE member of. The token is used for these two reads and then dropped: nothing stores it.
 *
 * A token without the read:org scope still gets its own login's news; GitHub answers the memberships call 403 then,
 * which is not a failure of the whole check. A token GitHub refuses is { ok: false }.
 *
 * Membership is coarse on purpose: a member of an organisation hears that "org/repo had a run finish" for repositories
 * they may not read. The summary carries a repository name, a branch, a run name and a link; reading the run itself
 * still needs access. That trade keeps the check to two calls per connection instead of one per repository.
 */
export const checkToken = async (fetchImpl, token) => {
  const headers = {
    Authorization: `Bearer ${token}`,
    Accept: 'application/vnd.github+json',
    'User-Agent': 'deskbar-report-relay',
    'X-GitHub-Api-Version': '2022-11-28',
  };
  const user = await fetchImpl('https://api.github.com/user', { headers });
  if (!user.ok) return { ok: false, status: user.status };
  const login = (await user.json())?.login;
  if (typeof login !== 'string') return { ok: false, status: 502 };

  const memberships = await fetchImpl('https://api.github.com/user/memberships/orgs?state=active&per_page=100', { headers });
  const orgs = memberships.ok
    ? ((await memberships.json()) ?? []).map(m => m?.organization?.login).filter(o => typeof o === 'string')
    : [];
  const owners = [...new Set([login, ...orgs].map(o => o.toLowerCase()))];
  return { ok: true, login, owners };
};
