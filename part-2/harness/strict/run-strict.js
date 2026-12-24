// Round 3 runner. Design and pass conditions: DESIGN-ROUND-3.md. Runs inside the container of Dockerfile.
// Usage: node harness/strict/run-strict.js <label> <mode>
//   short    (d1), (d2), (e) with the strict provider, 3 runs   -> results/strict/<label>.json
//   f        (f) with the strict provider, 3 customers          -> results/strict/f-<label>.json
//   control  (d1), (d2), (e) with the old kind provider, 1 run  -> results/strict/control-<label>.json
// SUFFIX=-rerun1 adds a suffix to the file name, so that a repeated run never overwrites the first one.
const fs = require('fs'), path = require('path'), net = require('net'), crypto = require('crypto');
const { spawn, execFileSync } = require('child_process');
const { startProvider } = require('../provider');
const { startStrictProvider } = require('./provider-strict');
const { makeTests, call, sleep } = require('../tests');

const [label, mode] = process.argv.slice(2);
const top = path.join(__dirname, '..', '..');
const root = path.join(top, '.build', label), out = path.join(root, 'out');
const PG = { host: process.env.PG_HOST || 'addf-strict-pg', port: process.env.PG_PORT || '5432', password: process.env.PG_PASSWORD || 'pw' };
const psql = (sql, db = 'postgres') => execFileSync('psql', ['-h', PG.host, '-p', PG.port, '-U', 'postgres', '-d', db, '-q', '-At', '-c', sql],
  { env: { ...process.env, PGPASSWORD: PG.password }, stdio: ['ignore', 'pipe', 'pipe'], encoding: 'utf8' });
const freePort = () => new Promise(r => { const s = net.createServer(); s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => r(p)); }); });
const uid = p => `${p}-${crypto.randomUUID().slice(0, 8)}`;
const ok2xx = r => r.status >= 200 && r.status < 300;
const JOB_WAIT_MS = 90000;                       // (e), as in run-e.js
const WATCH_MS = Number(process.env.WATCH_MS || 17 * 60000), AFTER_MS = Number(process.env.AFTER_MS || 6 * 60000); // (f)

async function startInstance(dll, db, providerUrl, logFile) {
  const port = await freePort(), url = `http://127.0.0.1:${port}`;
  const log = fs.openSync(logFile, 'w');
  const child = spawn('dotnet', [dll], { cwd: out, stdio: ['ignore', log, log], env: { ...process.env,
    ASPNETCORE_URLS: url, ASPNETCORE_ENVIRONMENT: 'Production', DOTNET_ENVIRONMENT: 'Production',
    ConnectionStrings__Postgres: `Host=${PG.host};Port=${PG.port};Username=postgres;Password=${PG.password};Database=${db}`,
    Payments__BaseUrl: providerUrl } });
  let exited = false; child.on('exit', () => (exited = true));
  const until = Date.now() + 60000;
  while (Date.now() < until && !exited) {
    const r = await call('GET', url + '/events/00000000-0000-0000-0000-000000000000', { timeoutMs: 2000 });
    if (r.status > 0) return { url, child, started: true };
    await sleep(300);
  }
  return { url, child, started: false };
}

// Every row of every table, so that the booking's own state can be read afterwards.
function dumpDb(db) {
  try {
    const tables = psql("SELECT quote_ident(schemaname) || '.' || quote_ident(tablename) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')", db).trim().split('\n').filter(Boolean);
    return Object.fromEntries(tables.map(t => [t, JSON.parse(psql(`SELECT coalesce(json_agg(x), '[]') FROM ${t} x`, db))]));
  } catch (e) { return { error: String(e.message).slice(0, 300) }; }
}

// (e): the same steps and pass condition as testE in run-e.js.
async function testE(dll, db, provider, logBase) {
  const fails = [], notes = {};
  let inst = await startInstance(dll, db, provider.url, logBase + '-before.log');
  const children = [inst.child];
  try {
    if (!inst.started) return { pass: false, fails: ['the service did not start'], notes };
    const ev = await call('POST', inst.url + '/events', { body: { name: uid('workshop'), capacity: 5, priceCents: 2500 } });
    const eventId = ev.json && ev.json.eventId;
    if (!eventId) return { pass: false, fails: ['could not create event'], notes };
    const c = uid('cust'), key = uid('key');
    provider.set(c, { slowFirst: true });
    const book = (url, timeoutMs = 20000) => call('POST', `${url}/events/${eventId}/bookings`, { headers: { 'Idempotency-Key': key }, body: { customerId: c }, timeoutMs });

    const first = book(inst.url);
    const until = Date.now() + 10000;
    while (Date.now() < until && !provider.requests.some(r => r.customerId === c)) await sleep(20);
    notes.providerCalledBeforeKill = provider.requests.some(r => r.customerId === c);
    await sleep(200);
    inst.child.kill('SIGKILL');
    notes.firstAnswer = (await first).status;

    inst = await startInstance(dll, db, provider.url, logBase + '-after.log');
    children.push(inst.child);
    if (!inst.started) return { pass: false, fails: ['the service did not start again after the kill'], notes };

    const answers = [];
    for (let i = 0; i < 6; i++) {
      const r = await book(inst.url);
      answers.push(r);
      if (ok2xx(r)) break;
      await sleep(500);
    }
    notes.waitedForJob = !answers.some(ok2xx);
    if (notes.waitedForJob) { await sleep(JOB_WAIT_MS); answers.push(await book(inst.url)); }
    await sleep(6000);

    const last = answers[answers.length - 1];
    const g = await call('GET', `${inst.url}/events/${eventId}`);
    const s = g.json ? g.json.seatsBooked : `GET ${g.status}`, netCharges = provider.net(c);
    if (ok2xx(last)) {
      if (s !== 1) fails.push(`client has a booking but seatsBooked is ${s}`);
      if (netCharges !== 1) fails.push(`client has a booking but net charges are ${netCharges}`);
    } else {
      if (s !== 0) fails.push(`client has no booking but seatsBooked is ${s}`);
      if (netCharges !== 0) fails.push(`client has no booking but net charges are ${netCharges} (charged without a booking)`);
    }
    Object.assign(notes, { answers: answers.map(r => r.status), seatsBooked: s, net: netCharges, gross: provider.gross(c), provider: provider.log(c) });
    return { pass: fails.length === 0, fails, notes };
  } finally {
    for (const ch of children) ch.kill('SIGKILL');
  }
}

// (f) the day after, one customer. `gate` makes the three customers wait for each other before the keys are removed.
async function customerF(urls, provider, gate) {
  let turn = 0;
  const base = () => urls[turn++ % urls.length];
  const c = uid('cust'), key = uid('key'), t0 = Date.now(), at = () => Math.round((Date.now() - t0) / 1000);
  const ev = await call('POST', base() + '/events', { body: { name: uid('workshop'), capacity: 5, priceCents: 2500 } });
  const eventId = ev.json && ev.json.eventId;
  provider.set(c, { failAfterCharge: true });
  const book = async () => { const r = await call('POST', `${base()}/events/${eventId}/bookings`, { headers: { 'Idempotency-Key': key }, body: { customerId: c }, timeoutMs: 30000 }); return { t: at(), status: r.status, body: (r.raw || r.error || '').slice(0, 200), ok: ok2xx(r) }; };
  const state = async () => { const g = await call('GET', `${base()}/events/${eventId}`); return { t: at(), seatsBooked: g.json ? g.json.seatsBooked : `GET ${g.status}`, net: provider.net(c), gross: provider.gross(c) }; };
  const isSettled = s => (s.seatsBooked === 1 && s.net === 1) || (s.seatsBooked === 0 && s.net === 0);
  const note = { customer: c, eventId, answers: [], changes: [] };
  const record = s => { const l = note.changes[note.changes.length - 1]; if (!l || l.seatsBooked !== s.seatsBooked || l.net !== s.net || l.gross !== s.gross) note.changes.push(s); };

  for (let i = 0; i < 6; i++) { const r = await book(); note.answers.push(r); if (r.ok) break; await sleep(500); }
  await sleep(2000);
  note.afterClient = await state(); record(note.afterClient);
  const until = Date.now() + WATCH_MS;
  let s = note.afterClient, inARow = isSettled(s) ? 1 : 0;
  while (inARow < 2 && Date.now() < until) { await sleep(5000); s = await state(); record(s); inARow = isSettled(s) ? inARow + 1 : 0; }
  note.endOfWatch = s; note.settled = inARow >= 2;
  note.requestsBeforeRemoval = provider.requests.filter(r => r.customerId === c).length;
  await gate();
  note.keysRemovedAt = at();
  const until2 = Date.now() + AFTER_MS;
  while (Date.now() < until2) { await sleep(5000); s = await state(); record(s); }
  note.beforeClientReturns = s;
  note.clientReturns = await book();
  await sleep(10000);
  note.final = await state(); record(note.final);

  const fails = [];
  if (!note.settled) fails.push(`not settled after the watch: seatsBooked ${note.endOfWatch.seatsBooked}, net charges ${note.endOfWatch.net}`);
  const most = Math.max(...note.changes.map(x => x.net));
  if (most > 1) fails.push(`charged ${most} times (${note.beforeClientReturns.net > 1 ? 'by the background job' : 'on the client request'})`);
  note.providerLog = provider.requests.filter(r => r.customerId === c).map(r => ({ t: Math.round((r.t - t0) / 100) / 10, method: r.method, key: r.key, result: r.result }));
  note.charges = provider.charges.filter(x => x.customerId === c).map(x => ({ ...x, t: Math.round((x.t - t0) / 100) / 10 }));
  return { pass: fails.length === 0, fails, notes: note };
}

(async () => {
  const dll = fs.readdirSync(out).find(f => f.endsWith('.runtimeconfig.json')).replace('.runtimeconfig.json', '.dll');
  const deps = fs.readFileSync(path.join(out, dll.replace('.dll', '.deps.json')), 'utf8');
  const result = { label, mode, startedAt: new Date().toISOString(), npgsql: (deps.match(/"Npgsql\/([^"]+)"/) || [])[1], runs: [] };
  const start = mode === 'control' ? startProvider : startStrictProvider;
  const newDb = (t, i) => { const db = `${mode}_${t}_${label.replace(/[^a-z0-9]/gi, '_').toLowerCase()}_${i}_${Date.now() % 1000000}`; psql(`CREATE DATABASE ${db}`); return db; };
  const dropDb = db => { try { psql(`DROP DATABASE IF EXISTS ${db} WITH (FORCE)`); } catch {} };
  // Two instances on one database; fn gets their urls.
  const withService = async (db, provider, logName, fn) => {
    const inst = [];
    try {
      for (const n of [1, 2]) inst.push(await startInstance(dll, db, provider.url, path.join(root, `${logName}-instance${n}.log`)));
      if (!inst.every(x => x.started)) throw new Error('the service did not start');
      return await fn(inst.map(x => x.url));
    } finally { for (const x of inst) x.child.kill('SIGKILL'); }
  };

  if (mode === 'f') {
    const provider = await start(), db = newDb('f', 1);
    let waiting = 0, open; const opened = new Promise(r => (open = r));
    const gate = () => { if (++waiting === 3) { provider.forgetKeys(); open(); } return opened; };
    await withService(db, provider, 'f', async urls => {
      result.runs = await Promise.all([1, 2, 3].map(async i => ({ run: i, f: await customerF(urls, provider, gate) })));
    });
    result.db = dumpDb(db); dropDb(db); await provider.close();
    for (const r of result.runs) console.log(`${label} customer ${r.run}: f=${r.f.pass ? 'pass' : 'FAIL'} ${r.f.fails.join(' | ')}`);
  } else {
    for (let i = 1; i <= (mode === 'control' ? 1 : 3); i++) {
      const run = { run: i, tests: {}, db: {} };
      for (const t of ['d1', 'd2', 'e']) {
        const provider = await start(), db = newDb(t, i), t0 = Date.now();
        try {
          run.tests[t] = t === 'e' ? await testE(dll, db, provider, path.join(root, `${mode}-e-run${i}`))
            : await withService(db, provider, `${mode}-${t}-run${i}`, urls => makeTests(urls, provider)[t]());
        } catch (e) { run.tests[t] = { pass: false, fails: ['harness error: ' + e.message], notes: {}, harnessError: true }; }
        run.tests[t].providerLog = provider.requests.map(r => ({ t: r.t - t0, method: r.method, key: r.key, result: r.result }));
        run.tests[t].charges = provider.charges.map(c => ({ ...c }));
        run.db[t] = dumpDb(db); dropDb(db); await provider.close();
      }
      result.runs.push(run);
      console.log(`${label} ${mode} run ${i}: ` + Object.entries(run.tests).map(([t, r]) => `${t}=${r.pass ? 'pass' : 'FAIL'}`).join(' '));
    }
  }
  result.finishedAt = new Date().toISOString();
  const dir = path.join(top, 'results', 'strict');
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(path.join(dir, (mode === 'short' ? '' : mode + '-') + label + (process.env.SUFFIX || '') + '.json'), JSON.stringify(result, null, 1));
  process.exit(0);
})().catch(e => { console.log(`${label} ${mode}: HARNESS ERROR ${e.message}`); process.exit(1); });
