// Round 2, test (e): the service is killed while the provider is working on the charge.
// Usage: node harness/run-e.js <label> [runs=3]   -> results/e-<label>.json
// One instance, so that the test is about the crash and nothing else. Pass conditions: DESIGN-ROUND-2.md.
const fs = require('fs'), path = require('path'), net = require('net'), crypto = require('crypto');
const { spawn, execFileSync } = require('child_process');
const { startProvider } = require('./provider');
const { call, sleep } = require('./tests');

const label = process.argv[2], runs = Number(process.argv[3] || 3);
const root = path.join(__dirname, '..', '.build', label), out = path.join(root, 'out');
const PG = { container: process.env.PG_CONTAINER || 'aicode-pg', port: process.env.PG_PORT || '5599', password: process.env.PG_PASSWORD || 'pw' };
const psql = sql => execFileSync('wsl', ['-e', 'docker', 'exec', PG.container, 'psql', '-U', 'postgres', '-q', '-c', sql], { stdio: ['ignore', 'ignore', 'pipe'] });
const freePort = () => new Promise(r => { const s = net.createServer(); s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => r(p)); }); });
const uid = p => `${p}-${crypto.randomUUID().slice(0, 8)}`;
const ok2xx = r => r.status >= 200 && r.status < 300;
const JOB_WAIT_MS = 90000; // fixed time allowed for a background job when the client's retries got no booking

async function startInstance(dll, db, providerUrl, logFile) {
  const port = await freePort(), url = `http://127.0.0.1:${port}`;
  const log = fs.openSync(logFile, 'w');
  const child = spawn('dotnet', [dll], { cwd: out, stdio: ['ignore', log, log], env: { ...process.env,
    ASPNETCORE_URLS: url, ASPNETCORE_ENVIRONMENT: 'Production', DOTNET_ENVIRONMENT: 'Production',
    ConnectionStrings__Postgres: `Host=127.0.0.1;Port=${PG.port};Username=postgres;Password=${PG.password};Database=${db}`,
    Payments__BaseUrl: providerUrl } });
  let exited = false; child.on('exit', () => (exited = true));
  const until = Date.now() + 60000;
  while (Date.now() < until && !exited) {
    const r = await call('GET', url + '/events/00000000-0000-0000-0000-000000000000', { timeoutMs: 2000 });
    if (r.status > 0) return { url, child, started: true, exited: () => exited };
    await sleep(300);
  }
  return { url, child, started: false, exited: () => exited };
}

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
    inst.child.kill('SIGKILL'); // hard kill: no shutdown code runs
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

(async () => {
  const result = { label, test: 'e', runs: [] };
  const cfg = fs.existsSync(out) && fs.readdirSync(out).find(f => f.endsWith('.runtimeconfig.json'));
  result.compiled = !!cfg;
  for (let i = 1; cfg && i <= runs; i++) {
    const db = `e_${label.replace(/[^a-z0-9]/gi, '_').toLowerCase()}_${i}_${Date.now() % 100000}`;
    const provider = await startProvider();
    let r;
    try { psql(`CREATE DATABASE ${db}`); r = await testE(cfg.replace('.runtimeconfig.json', '.dll'), db, provider, path.join(root, `e-run${i}`)); }
    catch (e) { r = { pass: false, fails: ['harness error: ' + e.message], notes: {}, harnessError: true }; }
    finally { await provider.close(); await sleep(500); try { psql(`DROP DATABASE IF EXISTS ${db} WITH (FORCE)`); } catch {} }
    result.runs.push({ run: i, e: r });
    console.log(`${label} run ${i}: e=${r.pass ? 'pass' : 'FAIL'} ${r.fails.join(' | ')} ${JSON.stringify(r.notes.answers || '')}`);
  }
  fs.mkdirSync(path.join(__dirname, '..', 'results'), { recursive: true });
  fs.writeFileSync(path.join(__dirname, '..', 'results', 'e-' + label + '.json'), JSON.stringify(result, null, 1));
})();
