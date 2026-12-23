// Usage: node harness/strict/report-strict.js   Prints the round 3 results from results/strict/.
const fs = require('fs'), path = require('path');
const dir = path.join(__dirname, '..', '..', 'results', 'strict');
const load = f => { try { return JSON.parse(fs.readFileSync(path.join(dir, f + '.json'), 'utf8')); } catch { return null; } };
const labels = ['ref-correct', 'ref-naive', ...[...'ABCDE'].flatMap(a => [1, 2, 3, 4, 5, 6].map(n => `${a}-${n}`))];
const range = a => { const s = [...new Set(a)].sort((x, y) => x - y); return s.length > 1 ? `${s[0]}-${s[s.length - 1]}` : String(s[0]); };
console.log('version | control d1 d2 e | d1 d2 e (of 3) | f (of 3) | settled after s | end of watch: booked/net | after key removal: net, by job | final: client answer, booked, net');
for (const l of labels) {
  const c = load('control-' + l), s = load(l), f = load('f-' + l);
  if (!c || !s || !f) { console.log(l, 'MISSING'); continue; }
  const n = t => s.runs.filter(r => r.tests[t].pass).length;
  const F = f.runs.map(r => r.f.notes);
  const same = fn => [...new Set(F.map(fn))].join(',');
  const settledAt = F.map(x => { const k = [...x.changes].filter(y => y.t <= x.endOfWatch.t).pop(); return x.settled ? k.t : 'no'; });
  console.log([l, ['d1', 'd2', 'e'].map(t => c.runs[0].tests[t].pass ? 'P' : 'F').join(' '), `${n('d1')} ${n('d2')} ${n('e')}`, f.runs.filter(r => r.f.pass).length,
    settledAt.includes('no') ? same(x => x.settled ? 'yes' : 'no') : range(settledAt), same(x => `${x.endOfWatch.seatsBooked}/${x.endOfWatch.net}`),
    same(x => x.beforeClientReturns.net), same(x => `${x.clientReturns.status} ${x.final.seatsBooked} ${x.final.net} gross ${x.final.gross}`)].join(' | '));
}
