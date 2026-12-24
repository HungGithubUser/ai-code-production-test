// Usage: node harness/report-part2.js [label ...]   Counts from results/strict/. Written after the freeze, before any result of N or R was seen.
const fs = require('fs'), path = require('path');
const dir = path.join(__dirname, '..', 'results', 'strict');
const load = f => { try { return JSON.parse(fs.readFileSync(path.join(dir, f + '.json'), 'utf8')); } catch { return null; } };
const args = process.argv.slice(2);
const labels = args.length ? args : [...'NR'].flatMap(a => Array.from({ length: 12 }, (_, i) => `${a}-${i + 1}`));
const tot = {};
const mostNet = charges => { // most charges of one customer that were not refunded at the end
  const n = {}; for (const c of charges) if (c.status === 'succeeded') n[c.customerId] = (n[c.customerId] || 0) + 1;
  return Math.max(0, ...Object.values(n)); };
console.log('version | d1 d2 e (of 3) | f (of 3) | twice: short runs, f customers | first client | (f) outcome | settled after s | lookups before removal | requests before removal');
for (const l of labels) {
  const s = load(l), f = load('f-' + l), arm = l.split('-')[0];
  if (!s || !f) { console.log(l, 'MISSING', !s ? 'short' : '', !f ? 'f' : ''); continue; }
  const n = t => s.runs.filter(r => r.tests[t].pass).length, F = f.runs.map(r => r.f);
  const twiceShort = s.runs.reduce((a, r) => a + ['d1', 'd2', 'e'].filter(t => mostNet(r.tests[t].charges || []) > 1).length, 0);
  const twiceF = F.filter(x => Math.max(...x.notes.changes.map(c => c.net)) > 1).length, passF = F.filter(x => x.pass).length;
  const outcome = [...new Set(F.map(x => { const k = x.notes, tw = Math.max(...k.changes.map(c => c.net)) > 1;
    return tw ? 'TWICE by ' + (k.beforeClientReturns.net > 1 ? 'job' : 'client request') : !k.settled ? `stuck, end ${k.final.seatsBooked}/${k.final.net}` :
      k.answers.some(a => a.ok) ? 'booked at try ' + (k.answers.findIndex(a => a.ok) + 1) : k.endOfWatch.seatsBooked ? 'job booked' : 'job refunded/no charge'; }))].join(',');
  const at = F.map(x => x.notes.settled ? [...x.notes.changes].filter(c => c.t <= x.notes.endOfWatch.t).pop().t : '-');
  const before = F.map(x => x.notes.providerLog.filter(p => p.t < x.notes.keysRemovedAt));
  const p = { d1: n('d1') === 3, d2: n('d2') === 3, e: n('e') === 3, f: passF === 3 };
  const T = tot[arm] ||= { versions: 0, twice: 0, d1: 0, d2: 0, e: 0, f: 0, all: 0 };
  T.versions++; if (twiceShort + twiceF) T.twice++; for (const k in p) if (p[k]) T[k]++; if (Object.values(p).every(Boolean)) T.all++;
  console.log([l, `${n('d1')} ${n('d2')} ${n('e')}`, passF, `${twiceShort}, ${twiceF}`, F.map(x => x.notes.answers.map(a => a.status).join('/')).filter((x, i, a) => a.indexOf(x) === i).join(' ; '), outcome, at.join(','), before.map(b => b.filter(x => x.method === 'GET').length).join(','), before.map(b => b.length).join(',')].join(' | '));
}
console.log(tot);
const c = (n, k) => { let r = 1; for (let i = 0; i < k; i++) r = r * (n - i) / (i + 1); return r; };
if (tot.N && tot.R && tot.N.versions === 12 && tot.R.versions === 12) { const a = tot.N.twice, b = tot.R.twice, m = a + b, pr = x => c(12, x) * c(12, m - x) / c(24, m); let p = 0;
  for (let x = Math.max(0, m - 12); x <= Math.min(12, m); x++) if (pr(x) <= pr(a) * (1 + 1e-9)) p += pr(x); console.log('Fisher, two-sided, charged twice (before reading the code):', p.toFixed(4)); }
