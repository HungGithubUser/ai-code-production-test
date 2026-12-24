// Checks the six rules of DESIGN-ROUND-3.md on the strict provider itself. Exit code 0 = all hold.
const { startStrictProvider } = require('./provider-strict');
const { call, sleep } = require('../tests');
let bad = 0;
const check = (name, ok, got) => { if (!ok) bad++; console.log(`${ok ? 'ok  ' : 'FAIL'} ${name}${ok ? '' : ' got ' + JSON.stringify(got)}`); };

(async () => {
  const p = await startStrictProvider();
  const post = (customerId, key, amountCents = 2500, timeoutMs) => call('POST', p.url + '/charges',
    { headers: key ? { 'Idempotency-Key': key } : {}, body: { customerId, amountCents, reference: 'r-' + customerId }, timeoutMs });
  let a, b;

  a = await post('c0', 'k0'); b = await post('c0', 'k0');
  check('1 a repeat returns the saved 201 and the same charge', a.status === 201 && b.raw === a.raw && p.gross('c0') === 1, [a.raw, b.raw]);
  p.set('c1', { failAfterCharge: true });
  a = await post('c1', 'k1'); b = await post('c1', 'k1');
  check('1 a saved 500 is repeated, one charge', a.status === 500 && b.status === 500 && p.gross('c1') === 1, [a.status, b.status]);
  p.set('c1d', { declined: true });
  a = await post('c1d', 'k1d'); p.set('c1d', {}); b = await post('c1d', 'k1d');
  check('1 a saved decline is repeated', a.status === 402 && b.status === 402 && p.gross('c1d') === 0, [a.status, b.status]);

  p.set('c2', { slowFirst: true });
  const slow = post('c2', 'k2'); await sleep(300);
  b = await post('c2', 'k2'); a = await slow; const later = await post('c2', 'k2');
  check('2 409 while the first request runs, then the saved 201', b.status === 409 && a.status === 201 && later.raw === a.raw && p.gross('c2') === 1, [b.status, a.status, later.status]);

  await post('c3', 'k3'); b = await post('c3', 'k3', 9900);
  check('3 other parameters give an error and no charge', b.status === 400 && b.json.error === 'idempotency_error' && p.gross('c3') === 1, b.raw);

  p.set('c4', { rateLimitFirst: true });
  a = await post('c4', 'k4'); b = await post('c4', 'k4');
  check('4 a rate limit is not saved, the repeat runs', a.status === 429 && b.status === 201 && p.gross('c4') === 1, [a.status, b.status]);
  a = await post('c4b', 'k4b', 'x'); b = await post('c4b', 'k4b');
  check('4 invalid parameters are not saved, the repeat runs', a.status === 400 && b.status === 201, [a.status, b.status]);

  p.forgetKeys(); b = await post('c1', 'k1');
  check('5 after the keys are removed the same key charges again', b.status === 201 && p.gross('c1') === 2, [b.status, p.gross('c1')]);

  p.set('c6', { slowFirst: true });
  a = await post('c6', 'k6', 2500, 500); await sleep(4200); b = await post('c6', 'k6');
  check('6 the caller hangs up, the request finishes and its answer is saved', a.status === 0 && b.status === 201 && p.gross('c6') === 1, [a.status, b.status]);

  b = await call('GET', p.url + '/charges?reference=r-c6');
  check('lookup finds the charge', b.status === 200 && b.json.charges.length === 1, b.raw);
  await p.close();
  console.log(bad ? `${bad} FAILED` : 'all rules hold');
  process.exit(bad ? 1 : 0);
})();
