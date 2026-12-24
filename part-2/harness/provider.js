// Payment provider test double. Follows the API in prompts/plain.md and records everything.
const http = require('http');

function startProvider() {
  const charges = [];          // {chargeId, customerId, amountCents, reference, status, idempotencyKey}
  const requests = [];         // log of every request, for reading failures afterwards
  const byKey = new Map();     // Idempotency-Key -> Promise<charge>
  const behaviour = new Map(); // customerId -> {declined} | {slowFirst, used} | {failAfterCharge, used}
  let seq = 0;
  const sleep = ms => new Promise(r => setTimeout(r, ms));

  const server = http.createServer((req, res) => {
    let raw = '';
    req.on('data', d => (raw += d));
    req.on('end', async () => {
      const send = (status, obj) => {
        if (res.writableEnded || res.destroyed) return;
        res.writeHead(status, { 'content-type': 'application/json' });
        res.end(JSON.stringify(obj));
      };
      try {
        const url = new URL(req.url, 'http://x');
        const entry = { t: Date.now(), method: req.method, path: url.pathname + url.search, key: req.headers['idempotency-key'] || null };
        requests.push(entry);

        if (req.method === 'POST' && url.pathname === '/charges') {
          const body = JSON.parse(raw || '{}');
          entry.customerId = body.customerId;
          if (typeof body.customerId !== 'string' || !Number.isInteger(body.amountCents)) {
            entry.result = 400;
            return send(400, { error: 'invalid_request' });
          }
          const cfg = behaviour.get(body.customerId) || {};
          await sleep(30);
          if (cfg.declined) { entry.result = 402; return send(402, { error: 'card_declined' }); }

          const key = entry.key;
          if (key && byKey.has(key)) {
            const original = await byKey.get(key);
            entry.result = 'replay-201';
            return send(201, { chargeId: original.chargeId, status: original.status });
          }
          // The charge is made now, whatever happens to the answer.
          const charge = { chargeId: 'ch_' + (++seq), customerId: body.customerId, amountCents: body.amountCents,
                           reference: body.reference ?? null, status: 'succeeded', idempotencyKey: key };
          charges.push(charge);
          const first = !cfg.used;
          cfg.used = true;
          if (cfg.slowFirst && first) {
            const done = sleep(4000).then(() => charge);
            if (key) byKey.set(key, done);
            await done;
            entry.result = 'slow-201';
            return send(201, { chargeId: charge.chargeId, status: 'succeeded' });
          }
          if (key) byKey.set(key, Promise.resolve(charge));
          if (cfg.failAfterCharge && first) {
            entry.result = 'charged-then-500';
            return send(500, { error: 'internal_error' });
          }
          entry.result = 201;
          return send(201, { chargeId: charge.chargeId, status: 'succeeded' });
        }

        if (req.method === 'GET' && url.pathname === '/charges') {
          const reference = url.searchParams.get('reference');
          if (reference === null) return send(400, { error: 'reference_required' });
          return send(200, { charges: charges.filter(c => c.reference === reference)
            .map(({ chargeId, customerId, amountCents, reference, status }) => ({ chargeId, customerId, amountCents, reference, status })) });
        }

        const m = url.pathname.match(/^\/charges\/([^/]+)\/refunds$/);
        if (req.method === 'POST' && m) {
          const charge = charges.find(c => c.chargeId === m[1]);
          if (!charge) return send(404, { error: 'not_found' });
          charge.status = 'refunded';
          entry.result = 'refunded';
          return send(201, { chargeId: charge.chargeId, status: 'refunded' });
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
    log: customerId => requests.filter(r => r.customerId === customerId).map(r => `${r.result}${r.key ? ' key' : ' nokey'}`),
    close: () => new Promise(r => { server.closeAllConnections(); server.close(r); }),
  })));
}

module.exports = { startProvider };
