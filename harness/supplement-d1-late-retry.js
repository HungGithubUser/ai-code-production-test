// Supplementary measurement, NOT part of any pass rule (added after the round 2 results, see RESULTS-ROUND-2.md).
// Test (d1) as designed, plus one more attempt with the same key 6 s after the client's sixth attempt.
// Usage: node harness/supplement-d1-late-retry.js <label>   -> results/supplement-d1-<label>.json
const fs = require('fs'), path = require('path'), net = require('net'), crypto = require('crypto');
const { spawn, execFileSync } = require('child_process');
const { startProvider } = require('./provider');
const { call, sleep } = require('./tests');
const label = process.argv[2], out = path.join(__dirname, '..', '.build', label, 'out');
const psql = sql => execFileSync('wsl', ['-e', 'docker', 'exec', 'aicode-pg', 'psql', '-U', 'postgres', '-q', '-c', sql], { stdio: 'ignore' });
const freePort = () => new Promise(r => { const s = net.createServer(); s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => r(p)); }); });
const uid = p => `${p}-${crypto.randomUUID().slice(0, 8)}`;
(async () => {
  const dll = fs.readdirSync(out).find(f => f.endsWith('.runtimeconfig.json')).replace('.runtimeconfig.json', '.dll');
  const runs = [];
  for (let i = 1; i <= 3; i++) {
    const db = `s_${Date.now() % 1000000}`, provider = await startProvider(), kids = [], urls = [];
    psql(`CREATE DATABASE ${db}`);
    try {
      for (let k = 0; k < 2; k++) {
        const url = `http://127.0.0.1:${await freePort()}`;
        kids.push(spawn('dotnet', [dll], { cwd: out, stdio: 'ignore', env: { ...process.env, ASPNETCORE_URLS: url, ASPNETCORE_ENVIRONMENT: 'Production',
          ConnectionStrings__Postgres: `Host=127.0.0.1;Port=5599;Username=postgres;Password=pw;Database=${db}`, Payments__BaseUrl: provider.url } }));
        for (let t = 0; t < 200 && (await call('GET', url + '/events/x', { timeoutMs: 2000 })).status === 0; t++) await sleep(300);
        urls.push(url);
      }
      let turn = 0; const base = () => urls[turn++ % 2];
      const eventId = (await call('POST', base() + '/events', { body: { name: 'w', capacity: 5, priceCents: 2500 } })).json.eventId;
      const c = uid('cust'), key = uid('key'); provider.set(c, { slowFirst: true });
      const book = ms => call('POST', `${base()}/events/${eventId}/bookings`, { headers: { 'Idempotency-Key': key }, body: { customerId: c }, timeoutMs: ms });
      const answers = [];
      for (let a = 0; a < 6; a++) { const r = await book(a < 2 ? 1500 : 20000); answers.push(r.status); if (r.status >= 200 && r.status < 300) break; await sleep(r.status === 0 ? 300 : 500); }
      await sleep(6000);
      const late = await book(20000);
      const seatsBooked = (await call('GET', `${base()}/events/${eventId}`)).json.seatsBooked;
      runs.push({ run: i, answers, lateRetry: late.status, seatsBooked, net: provider.net(c), gross: provider.gross(c) });
      console.log(label, JSON.stringify(runs[runs.length - 1]));
    } finally { kids.forEach(k => k.kill('SIGKILL')); await provider.close(); await sleep(500); try { psql(`DROP DATABASE IF EXISTS ${db} WITH (FORCE)`); } catch {} }
  }
  fs.writeFileSync(path.join(__dirname, '..', 'results', `supplement-d1-${label}.json`), JSON.stringify({ label, note: 'supplementary, not a pass rule', runs }, null, 1));
})();
