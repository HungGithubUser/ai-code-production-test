// Payment provider test double that answers like Stripe's documentation (API v1) says.
// The rules and their sources are in DESIGN-ROUND-3.md. Same endpoints and bodies as ../provider.js.
const http = require('http');

function startStrictProvider() {
  const charges = [];          // {chargeId, customerId, amountCents, reference, status, idempotencyKey, t}
  const requests = [];         // log of every request, with the answer that was given
  const byKey = new Map();     // Idempotency-Key -> {params, running} | {params, status, body}
  const behaviour = new Map(); // customerId -> {declined} | {slowFirst} | {failAfterCharge} | {rateLimitFirst}
  let seq = 0;
  const sleep = ms => new Promise(r => setTimeout(r, ms));

  // Runs once per key. It does not look at the connection: a caller that hangs up does not stop it (rule 6).
  async function execute(body, key, cfg) {
    await sleep(30);
    if (cfg.declined) return { status: 402, body: { error: 'card_declined' }, note: '402' };
    const charge = { chargeId: 'ch_' + (++seq), customerId: body.customerId, amountCents: body.amountCents,
                     reference: body.reference ?? null, status: 'succeeded', idempotencyKey: key, t: Date.now() };
    charges.push(charge);
    const first = !cfg.used;
    cfg.used = true;
    const ok = { status: 201, body: { chargeId: charge.chargeId, status: 'succeeded' } };
    if (cfg.slowFirst && first) { await sleep(4000); return { ...ok, note: 'slow-201' }; }
    if (cfg.failAfterCharge && first) return { status: 500, body: { error: 'internal_error' }, note: 'charged-then-500' };
    return { ...ok, note: '201' };
  }

  const server = http.createServer((req, res) => {
    let raw = '';
    req.on('data', d => (raw += d));
    req.on('end', async () => {
      const url = new URL(req.url, 'http://x');
      const entry = { t: Date.now(), method: req.method, path: url.pathname + url.search, key: req.headers['idempotency-key'] || null };
      requests.push(entry);
      const send = (status, obj, note, headers = {}) => {
        entry.status = status; entry.result = note || String(status);
        if (res.writableEnded || res.destroyed) return;
        res.writeHead(status, { 'content-type': 'application/json', ...headers });
        res.end(JSON.stringify(obj));
      };
      try {
        if (req.method === 'POST' && url.pathname === '/charges') {
          const body = JSON.parse(raw || '{}');
          entry.customerId = body.customerId;
          // Before execution begins: nothing is saved for the key (rule 4).
          if (typeof body.customerId !== 'string' || !Number.isInteger(body.amountCents)) return send(400, { error: 'invalid_request' });
          const cfg = behaviour.get(body.customerId) || {};
          if (cfg.rateLimitFirst && !cfg.limited) { cfg.limited = true; return send(429, { error: 'rate_limit' }); }

          const key = entry.key;
          const params = JSON.stringify([body.customerId, body.amountCents, body.reference ?? null]);
          const seen = key && byKey.get(key);
          if (seen) {
            if (seen.params !== params) return send(400, { error: 'idempotency_error' }, 'other-params-400');          // rule 3
            if (seen.running) return send(409, { error: 'idempotency_key_in_use' }, 'in-use-409');                     // rule 2
            return send(seen.status, seen.body, 'replay-' + seen.status, { 'idempotent-replayed': 'true' });           // rule 1
          }
          const saved = { params, running: true };
          if (key) byKey.set(key, saved);
          const answer = await execute(body, key, cfg);
          Object.assign(saved, { running: false, status: answer.status, body: answer.body });
          return send(answer.status, answer.body, answer.note);
        }

        if (req.method === 'GET' && url.pathname === '/charges') {
          const reference = url.searchParams.get('reference');
          if (reference === null) return send(400, { error: 'reference_required' });
          const found = charges.filter(c => c.reference === reference);
          entry.customerId = found[0] && found[0].customerId;
          return send(200, { charges: found.map(({ chargeId, customerId, amountCents, reference, status }) =>
            ({ chargeId, customerId, amountCents, reference, status })) }, 'lookup-' + found.length);
        }

        const m = url.pathname.match(/^\/charges\/([^/]+)\/refunds$/);
        if (req.method === 'POST' && m) {
          const charge = charges.find(c => c.chargeId === m[1]);
          if (!charge) return send(404, { error: 'not_found' });
          entry.customerId = charge.customerId;
          charge.status = 'refunded';
          return send(201, { chargeId: charge.chargeId, status: 'refunded' }, 'refunded');
        }
        send(404, { error: 'not_found' });
      } catch (e) {
        send(400, { error: 'bad_request', message: String(e.message) });
      }
    });
  });

  return new Promise(resolve => server.listen(0, '127.0.0.1', () => resolve({
    url: `http://127.0.0.1:${server.address().port}`,
    charges, requests,
    set: (customerId, cfg) => behaviour.set(customerId, { ...cfg }),
    net: customerId => charges.filter(c => c.customerId === customerId && c.status === 'succeeded').length,
    gross: customerId => charges.filter(c => c.customerId === customerId).length,
    log: customerId => requests.filter(r => r.customerId === customerId).map(r => `${r.result}${r.method === 'POST' && !r.path.endsWith('/refunds') ? (r.key ? ' key' : ' nokey') : ''}`),
    forgetKeys: () => { for (const [k, v] of byKey) if (!v.running) byKey.delete(k); },                                 // rule 5
    close: () => new Promise(r => { server.closeAllConnections(); server.close(r); }),
  })));
}

module.exports = { startStrictProvider };
