// The CI hub: one Durable Object that holds every connected Deskbar's WebSocket and hands each webhook's summary to the
// ones allowed to hear it (Deskbar task 4c8b43d7). index.js does the checking (the app's GitHub token, the webhook's
// signature) and only then talks to the hub, so the hub trusts what reaches it: it is not reachable from outside, only
// through the CI_HUB binding.
//
// HIBERNATION: sockets are accepted with ctx.acceptWebSocket, so an idle hub is evicted from memory while the sockets
// stay open, and Cloudflare bills no duration for the quiet hours between runs. Anything a socket must remember (who it
// is, which owners it may hear, when it was checked) is kept in its attachment, which survives that eviction; a field
// on the object would not. The app's keep-alive "ping" is answered by the runtime itself (setWebSocketAutoResponse),
// without waking the hub at all.
//
// A plain class (no import from cloudflare:workers) keeps this file loadable by node --test, which has no such module.

import { mayHear, stale } from './ci.js';

export class CiHub {
  constructor(ctx, env) {
    this.ctx = ctx;
    this.env = env;
    // Answered by the runtime while the hub sleeps. Guarded, because the class is also loaded outside the runtime.
    if (typeof WebSocketRequestResponsePair === 'function')
      ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair('ping', 'pong'));
  }

  // Two internal requests, both from index.js:
  //   GET  /connect   a WebSocket upgrade, with X-Deskbar-Login and X-Deskbar-Owners (comma-separated, lower case)
  //   POST /news      one summary from ci.js's compact, as JSON; answers { sent }
  async fetch(request) {
    const url = new URL(request.url);
    if (url.pathname === '/connect') return this.connect(request);
    if (url.pathname === '/news') return this.news(await request.json());
    return new Response('not found', { status: 404 });
  }

  connect(request) {
    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);
    this.ctx.acceptWebSocket(server);
    server.serializeAttachment({
      login: request.headers.get('X-Deskbar-Login') ?? '',
      owners: (request.headers.get('X-Deskbar-Owners') ?? '').split(',').filter(Boolean),
      checkedAt: Date.now(),
    });
    // The first message says the connection is up and whose news it carries, which the app traces.
    server.send(JSON.stringify({ hello: { owners: server.deserializeAttachment().owners } }));
    return new Response(null, { status: 101, webSocket: client });
  }

  news(summary) {
    const now = Date.now();
    const text = JSON.stringify({ news: summary });
    let sent = 0;
    for (const socket of this.ctx.getWebSockets()) {
      const seen = socket.deserializeAttachment() ?? {};
      // A check older than CHECK_HOLDS_MS is not trusted any more (someone may have left the organisation): the socket is
      // closed with 4001, and the app reconnects at once, which checks its token again.
      if (stale(seen.checkedAt, now)) {
        try { socket.close(4001, 'check again'); } catch { /* already closing */ }
        continue;
      }
      if (!mayHear(seen.owners, summary.repository)) continue;
      try { socket.send(text); sent++; } catch { /* a socket closing under us: its close handler tidies up */ }
    }
    return Response.json({ sent });
  }

  // The app sends nothing but "ping", which the runtime answers; anything else is ignored.
  webSocketMessage() {}

  webSocketClose(socket, code, reason) {
    try { socket.close(code, reason); } catch { /* already closed */ }
  }

  webSocketError() {}
}
