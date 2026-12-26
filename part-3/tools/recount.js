// Usage: node tools/recount.js   Counts from results/strict/*.json (raw provider and test records) and checks each verdict against runs.log. Written before the freeze.
// Rules: a test passes only if all 3 runs pass. "Charged twice": in any run of any test one customer had more than one charge that was not refunded.
const fs = require('fs'), path = require('path'), top = path.join(__dirname, '..');
const read = f => { try { return JSON.parse(fs.readFileSync(path.join(top, f), 'utf8')); } catch { return null; } };
const log = fs.existsSync(path.join(top, 'runs.log')) ? fs.readFileSync(path.join(top, 'runs.log'), 'utf8').split(/\r?\n/) : [];
const mostNet = cs => { const n = {}; for (const c of cs || []) if (c.status === 'succeeded') n[c.customerId] = (n[c.customerId] || 0) + 1; return Math.max(0, ...Object.values(n)); };
const T = {}, rows = [], K = ['d1', 'd2', 'e', 'f'];
function version(l) {
  const s = read(`results/strict/${l}.json`), f = read(`results/strict/f-${l}.json`), b = (fs.existsSync(path.join(top, 'build.log')) ? fs.readFileSync(path.join(top, 'build.log'), 'utf8') : '').split(/\r?\n/).filter(x => x.startsWith(l + ':'));
  const built = b.length ? !/FAILED|NO CSPROJ/.test(b[b.length - 1]) : null, firstBuilt = b.length ? !/FAILED|NO CSPROJ/.test(b[0]) : null;
  if (built === false) return { l, built, firstBuilt, cat: 'didNotBuild' };
  if (!s || !f || s.runs.length !== 3 || f.runs.length !== 3) return { l, built, firstBuilt, cat: 'INCOMPLETE' };
  const p = {}, tw = {}, h = [];
  for (const t of ['d1', 'd2', 'e']) { p[t] = s.runs.filter(r => r.tests[t].pass).length; tw[t] = s.runs.filter(r => mostNet(r.tests[t].charges) > 1).length; if (s.runs.some(r => r.tests[t].harnessError)) h.push(t); }
  p.f = f.runs.filter(r => r.f.pass).length; tw.f = f.runs.filter(r => Math.max(...r.f.notes.changes.map(c => c.net)) > 1).length;
  const lp = { d1: 0, d2: 0, e: 0, f: 0 }; let n = 0;
  for (const x of log) { let m; if ((m = x.match(/^(\S+) short run \d: d1=(\w+) d2=(\w+) e=(\w+)/)) && m[1] === l) { n++; ['d1', 'd2', 'e'].forEach((t, i) => lp[t] += m[i + 2] === 'pass'); } else if ((m = x.match(/^(\S+) customer \d: f=(\w+)/)) && m[1] === l) { n++; lp.f += m[2] === 'pass'; } }
  const agree = n === 6 && K.every(t => lp[t] === p[t]);
  const twice = K.some(t => tw[t]), all = K.every(t => p[t] === 3);
  return { l, built, firstBuilt, p, tw, h, agree, cat: twice ? 'chargedTwice' : all ? 'passedAll' : 'otherFailure' };
}
for (const m of ['haiku55', 'sonnet46', 'opus56']) for (const a of ['N', 'R']) for (let i = 1; i <= 6; i++) {
  const r = version(`${m}-${a}-${i}`); rows.push(r);
  const t = T[`${m} ${a}`] ||= { versions: 0, chargedTwice: 0, otherFailure: 0, passedAll: 0, didNotBuild: 0, INCOMPLETE: 0, repaired: 0, d1: 0, d2: 0, e: 0, f: 0 };
  t.versions++; t[r.cat]++; if (r.built && r.firstBuilt === false) t.repaired++; if (r.p) for (const k of K) if (r.p[k] === 3) t[k]++;
}
for (const s of [1, 2]) for (const c of ['A-1', 'A-3', 'ref-naive']) rows.push(version(`ctl${s}-${c}`));
for (const r of rows) console.log(r.l, r.cat, r.p ? K.map(k => `${k} ${r.p[k]}/3${r.tw[k] ? ' twice ' + r.tw[k] : ''}`).join(', ') : '', r.h && r.h.length ? 'HARNESS ERROR ' + r.h : '', r.p && !r.agree ? 'RUNS.LOG DIFFERS' : '');
console.table(T);
const C = (n, k) => { if (k < 0 || k > n) return 0; let r = 1; for (let i = 0; i < k; i++) r = r * (n - i) / (i + 1); return r; };
const fisher = (a, n, b, m) => { const s = a + b, pr = x => C(n, x) * C(m, s - x) / C(n + m, s); let p = 0; for (let x = Math.max(0, s - m); x <= Math.min(n, s); x++) if (pr(x) <= pr(a) * (1 + 1e-9)) p += pr(x); return p; };
const ref = { N: [11, 12], R: [0, 12] }, ms = ['haiku55', 'sonnet46', 'opus56'];
for (const a of ['N', 'R']) { const g = m => [T[`${m} ${a}`].chargedTwice, 6];
  for (const m of ms) console.log(`${a}: ${m} ${g(m).join('/')} against sonnet56 (part 2) ${ref[a].join('/')}: Fisher p = ${fisher(...g(m), ...ref[a]).toFixed(3)}`);
  for (const [x, y] of [[0, 1], [0, 2], [1, 2]]) console.log(`${a}: ${ms[x]} ${g(ms[x]).join('/')} against ${ms[y]} ${g(ms[y]).join('/')}: Fisher p = ${fisher(...g(ms[x]), ...g(ms[y])).toFixed(3)}`); }
