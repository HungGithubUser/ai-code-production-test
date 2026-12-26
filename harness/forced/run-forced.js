// Two rarer cases, forced. Runs inside the container of ../strict/Dockerfile; run-all.sh starts it.
// Usage: node harness/forced/run-forced.js <label> <case>
//   keeps-asking  the client asks every 5 s until the provider has removed the key  (about 18 minutes)
//   service-off   the service is off for a day, simulated by moving its times back  (about 8 minutes)
// Both start the same way: the strict provider charges the card and answers 500.
// Writes results/forced/<case>-<label>.json. SUFFIX=-rerun1 adds a suffix, so that nothing is overwritten.
const fs = require('fs'), path = require('path'), net = require('net'), crypto = require('crypto');
const { spawn, execFileSync } = require('child_process');
const { startStrictProvider } = require('../strict/provider-strict');
const { call, sleep } = require('../tests');

const [label, testCase] = process.argv.slice(2);
const top = path.join(__dirname, '..', '..');
const root = path.join(top, '.build', label), out = path.join(root, 'out');
const PG_HOST = process.env.PG_HOST || 'aicode-forced-pg';
const KEYS_REMOVED_AFTER_MS = Number(process.env.WATCH_MS || 15 * 60000); // keeps-asking: 15 minutes stand for a day or more
const ok2xx = r => r.status >= 200 && r.status < 300;
const uid = p => `${p}-${crypto.randomUUID().slice(0, 8)}`;

const psql = (sql, db = 'postgres') => execFileSync('psql',
  ['-h', PG_HOST, '-U', 'postgres', '-d', db, '-q', '-v', 'ON_ERROR_STOP=1', '-c', sql],
  { env: { ...process.env, PGPASSWORD: 'pw' }, encoding: 'utf8' });

const freePort = () => new Promise(r => {
  const s = net.createServer();
  s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => r(p)); });
});

async function startInstance(db, provider, logName) {
  const url = `http://127.0.0.1:${await freePort()}`;
  const dll = fs.readdirSync(out).find(f => f.endsWith('.runtimeconfig.json')).replace('.runtimeconfig.json', '.dll');
  const log = fs.openSync(path.join(root, logName + '.log'), 'a');
  const child = spawn('dotnet', [dll], { cwd: out, stdio: ['ignore', log, log], env: { ...process.env,
    ASPNETCORE_URLS: url,
    ConnectionStrings__Postgres: `Host=${PG_HOST};Username=postgres;Password=pw;Database=${db}`,
    Payments__BaseUrl: provider.url } });
  for (let i = 0; i < 300; i++) {
    const r = await call('GET', url + '/events/00000000-0000-0000-0000-000000000000', { timeoutMs: 2000 });
    if (r.status > 0) return { url, child };
    await sleep(200);
  }
  throw new Error('the service did not start');
}

// Two instances on one database, as in the other tests.
const startBoth = (db, provider) => Promise.all([startInstance(db, provider, 'forced-1'), startInstance(db, provider, 'forced-2')]);
const killBoth = instances => instances.forEach(i => i.child.kill('SIGKILL'));

function createDb(name) {
  const db = `${name}_${label.replace('-', '_').toLowerCase()}_${Date.now() % 1e7}`;
  psql(`CREATE DATABASE ${db}`);
  return db;
}

// One customer with an event of their own. The first charge succeeds, but the provider answers 500.
async function newCustomer(url, provider) {
  const id = uid('cust'), key = uid('key');
  const event = await call('POST', url + '/events', { body: { name: id, capacity: 5, priceCents: 2500 } });
  const eventPath = `/events/${event.json.eventId}`;
  provider.set(id, { failAfterCharge: true });
  return {
    id,
    book: base => call('POST', `${base}${eventPath}/bookings`, { headers: { 'Idempotency-Key': key }, body: { customerId: id }, timeoutMs: 30000 }),
    seats: async base => (await call('GET', base + eventPath)).json.seatsBooked,
  };
}

// net: charges not refunded at the end. gross: all charges. t: seconds after the start.
const report = async (customer, provider, url, startedAt) => ({
  net: provider.net(customer.id),
  gross: provider.gross(customer.id),
  seats: await customer.seats(url),
  charges: provider.charges.filter(c => c.customerId === customer.id)
    .map(c => ({ t: Math.round((c.t - startedAt) / 1000), status: c.status })),
  requests: provider.requests.filter(r => r.customerId === customer.id).length,
});

// Three customers at the same time. Each repeats the same request, 5 s after every answer, until it gets its booking.
async function keepsAsking() {
  const provider = await startStrictProvider(), db = createDb('asking');
  const instances = await startBoth(db, provider), urls = instances.map(i => i.url);
  const startedAt = Date.now(), seconds = () => Math.round((Date.now() - startedAt) / 1000);
  const end = startedAt + KEYS_REMOVED_AFTER_MS + 120000;
  const customers = await Promise.all([1, 2, 3].map(() => newCustomer(urls[0], provider)));

  let keysRemovedAt = null;
  setTimeout(() => { provider.forgetKeys(); keysRemovedAt = seconds(); }, KEYS_REMOVED_AFTER_MS);

  const results = await Promise.all(customers.map(async customer => {
    let clientCalls = 0, booked201At = null;
    while (Date.now() < end) {
      const answer = await customer.book(urls[clientCalls++ % 2]);
      if (ok2xx(answer)) { booked201At = seconds(); break; }
      await sleep(5000);
    }
    await sleep(Math.max(0, end - Date.now()) + 30000); // the service's own job may still act
    return { clientCalls, booked201At, keysRemovedAt, ...await report(customer, provider, urls[0], startedAt) };
  }));
  killBoth(instances);
  await provider.close();
  return { customers: results };
}

// Moves every timestamp in the service's database 25 hours back.
const ageDatabase = db => psql(`DO $$ DECLARE r record; BEGIN
  FOR r IN SELECT table_name AS t, string_agg(format('%I = %I - interval ''25 hours''', column_name, column_name), ', ') AS changes
           FROM information_schema.columns
           WHERE table_schema = 'public' AND data_type LIKE 'timestamp%' GROUP BY 1
  LOOP EXECUTE format('UPDATE %I SET %s', r.t, r.changes); END LOOP; END $$`, db);

// One run, one customer. waitMs: how long the customer waits after the service is back.
async function oneDayOff(waitMs) {
  const provider = await startStrictProvider(), db = createDb('off');
  let instances = await startBoth(db, provider);
  const startedAt = Date.now();
  const customer = await newCustomer(instances[0].url, provider);
  const answers = [(await customer.book(instances[0].url)).status];

  killBoth(instances);
  await sleep(500);
  provider.forgetKeys();
  ageDatabase(db);
  instances = await startBoth(db, provider);
  await sleep(waitMs);

  for (let i = 0; i < 20; i++) {
    const answer = await customer.book(instances[0].url);
    answers.push(answer.status);
    if (ok2xx(answer)) break;
    await sleep(5000);
  }
  await sleep(30000);
  const result = { answers, ...await report(customer, provider, instances[0].url, startedAt) };
  killBoth(instances);
  await provider.close();
  return result;
}

async function serviceOff() {
  const result = { asksAtOnce: [], asksAfterAMinute: [] };
  for (let i = 0; i < 3; i++) result.asksAtOnce.push(await oneDayOff(0));
  for (let i = 0; i < 3; i++) result.asksAfterAMinute.push(await oneDayOff(60000));
  return result;
}

(async () => {
  const run = { 'keeps-asking': keepsAsking, 'service-off': serviceOff }[testCase];
  if (!run) throw new Error('unknown case: ' + testCase);
  const result = { label, case: testCase, ...await run() };
  const dir = path.join(top, 'results', 'forced');
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(path.join(dir, `${testCase}-${label}${process.env.SUFFIX || ''}.json`), JSON.stringify(result, null, 1) + '\n');
  const net = runs => runs.map(r => r.net).join(',');
  console.log(`${label} ${testCase}: charges kept per customer: ` + (result.customers ? net(result.customers)
    : `at once ${net(result.asksAtOnce)}, after a minute ${net(result.asksAfterAMinute)}`));
  process.exit(0);
})().catch(e => { console.log(`${label} ${testCase}: HARNESS ERROR ${e.message}`); process.exit(1); });
