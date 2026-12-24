// Usage: node tools/recount.js [runs.log]   Counts per group from runs.log only. Written on 25 Dec, before any (f) line of N or R existed.
// A "CUT OFF ... <label> <mode>" line drops the earlier lines of that label and mode. Pass = all 3 runs; no scoring rule is added here.
const fs = require('fs'), path = require('path');
const lines = fs.readFileSync(process.argv[2] || path.join(__dirname, '..', 'runs.log'), 'utf8').split(/\r?\n/);
const v = {}, get = l => v[l] ||= { d1: [], d2: [], e: [], f: [], twice: 0 };
let excluded = 0, errors = 0;
for (const x of lines) {
  let m;
  if ((m = x.match(/^CUT OFF .*?([NR]-\d+) (short|f)\b/))) { const g = get(m[1]); for (const t of m[2] === 'f' ? ['f'] : ['d1', 'd2', 'e']) { excluded += t === 'd1' || t === 'f' ? g[t].length : 0; g[t] = []; } if (m[2] === 'f') g.twice = 0; }
  else if (/HARNESS ERROR/.test(x)) { errors++; console.log('!', x); }
  else if ((m = x.match(/^([NR]-\d+) short run \d: d1=(\w+) d2=(\w+) e=(\w+)/))) ['d1', 'd2', 'e'].forEach((t, i) => get(m[1])[t].push(m[i + 2] === 'pass'));
  else if ((m = x.match(/^([NR]-\d+) customer \d: f=(\w+) ?(.*)/))) { const g = get(m[1]); g.f.push(m[2] === 'pass'); if (/charged (\d+) times/.test(m[3])) g.twice++; }
}
const T = {};
for (const a of 'NR') for (let i = 1; i <= 12; i++) {
  const l = `${a}-${i}`, g = get(l), t = T[a] ||= { versions: 0, incomplete: 0, passedAll: 0, chargedTwice: 0, otherFailure: 0, d1: 0, d2: 0, e: 0, f: 0 };
  const n = k => g[k].filter(Boolean).length;
  t.versions++;
  if (['d1', 'd2', 'e', 'f'].some(k => g[k].length !== 3)) { t.incomplete++; console.log(l, 'INCOMPLETE', ['d1', 'd2', 'e', 'f'].map(k => g[k].length).join(' ')); continue; }
  const ok = ['d1', 'd2', 'e', 'f'].map(k => n(k) === 3); ['d1', 'd2', 'e', 'f'].forEach((k, j) => { if (ok[j]) t[k]++; });
  const cat = g.twice ? 'chargedTwice' : ok.every(Boolean) ? 'passedAll' : 'otherFailure'; t[cat]++;
  console.log(l, `d1 ${n('d1')}/3 d2 ${n('d2')}/3 e ${n('e')}/3 f ${n('f')}/3`, g.twice ? `charged twice: ${g.twice} of 3 customers` : '', cat);
}
console.log(T, { excludedRuns: excluded, harnessErrors: errors });
