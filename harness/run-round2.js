// Round 2 copy of run.js; the only change is the INSTANCES option.
// Usage: [INSTANCES=1] node harness/run-round2.js <label> [runs=3]
// Runs all six tests <runs> times against .build/<label>/out and writes results/<label>.json.
// Needs: a PostgreSQL container named by PG_CONTAINER (default aicode-pg) in WSL Docker,
// published on PG_PORT (default 5599), superuser postgres / PG_PASSWORD (default pw).
const fs = require('fs'), path = require('path'), net = require('net');
const { spawn, execFileSync } = require('child_process');
const { startProvider } = require('./provider');
const { makeTests, call, sleep } = require('./tests');

const label = process.argv[2], runs = Number(process.argv[3] || 3);
const root = path.join(__dirname, '..', '.build', label), out = path.join(root, 'out');
const PG = { container: process.env.PG_CONTAINER || 'aicode-pg', port: process.env.PG_PORT || '5599', password: process.env.PG_PASSWORD || 'pw' };
const psql = sql => execFileSync('wsl', ['-e', 'docker', 'exec', PG.container, 'psql', '-U', 'postgres', '-q', '-c', sql], { stdio: ['ignore', 'ignore', 'pipe'] });
const freePort = () => new Promise(r => { const s = net.createServer(); s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => r(p)); }); });
const INSTANCES = Number(process.env.INSTANCES || 2); // round 2: INSTANCES=1 re-runs a version with one instance
const TESTS = ['a', 'b', 'c1', 'c2', 'd1', 'd2'];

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
    if (r.status > 0) return { url, child, started: true };
    await sleep(300);
  }
  return { url, child, started: false };
}

(async () => {
  const result = { label, runs: [] };
  const dllConfig = fs.existsSync(out) && fs.readdirSync(out).find(f => f.endsWith('.runtimeconfig.json'));
  if (!dllConfig) { result.compiled = false; }
  else {
    result.compiled = true;
    const dll = dllConfig.replace('.runtimeconfig.json', '.dll');
    for (let i = 1; i <= runs; i++) {
      const db = `t_${label.replace(/[^a-z0-9]/gi, '_').toLowerCase()}_${i}_${Date.now() % 100000}`;
      const run = { run: i, started: false, tests: {} };
      const provider = await startProvider();
      const inst = [];
      try {
        psql(`CREATE DATABASE ${db}`);
        inst.push(await startInstance(dll, db, provider.url, path.join(root, `run${i}-instance1.log`)));
        if (inst[0].started && INSTANCES === 2) inst.push(await startInstance(dll, db, provider.url, path.join(root, `run${i}-instance2.log`)));
        run.started = inst.every(x => x.started);
        if (run.started) {
          const tests = makeTests(inst.map(x => x.url), provider);
          for (const t of TESTS) {
            try { run.tests[t] = await tests[t](); }
            catch (e) { run.tests[t] = { pass: false, fails: ['harness error: ' + e.message], notes: {}, harnessError: true }; }
          }
        } else {
          for (const t of TESTS) run.tests[t] = { pass: false, fails: ['the service did not start'], notes: {} };
        }
      } finally {
        for (const x of inst) x.child.kill();
        await provider.close();
        await sleep(500);
        try { psql(`DROP DATABASE IF EXISTS ${db} WITH (FORCE)`); } catch {}
      }
      result.runs.push(run);
      console.log(`${label} run ${i}: ` + TESTS.map(t => `${t}=${run.tests[t].pass ? 'pass' : 'FAIL'}`).join(' '));
    }
  }
  fs.mkdirSync(path.join(__dirname, '..', 'results'), { recursive: true });
  fs.writeFileSync(path.join(__dirname, '..', 'results', (INSTANCES === 1 ? 'one-instance-' : '') + label + '.json'), JSON.stringify(result, null, 1));
})();
