// Usage: node harness/report.js   -> prints the result tables (markdown) from results/*.json
const fs = require('fs'), path = require('path');
const here = path.join(__dirname, '..');
const TESTS = ['a', 'b', 'c1', 'c2', 'd1', 'd2'], SURVIVE = ['b', 'c1', 'c2', 'd1', 'd2'];
const load = l => JSON.parse(fs.readFileSync(path.join(here, 'results', l + '.json'), 'utf8'));
const labels = fs.readdirSync(path.join(here, 'results')).filter(f => /^[ABC]-\d\.json$/.test(f)).map(f => f.replace('.json', '')).sort();
const row = l => {
  const r = load(l);
  const gen = fs.existsSync(path.join(here, 'generated', l, '_generation.json')) ? JSON.parse(fs.readFileSync(path.join(here, 'generated', l, '_generation.json'), 'utf8')) : {};
  const count = t => r.runs.filter(x => x.tests[t] && x.tests[t].pass).length;
  const n = r.runs.length || 3;
  const counts = Object.fromEntries(TESTS.map(t => [t, r.compiled ? count(t) : 0]));
  const n5xx = r.runs.reduce((s, x) => s + TESTS.reduce((q, t) => q + ((x.tests[t].notes || {}).n5xx || 0), 0), 0);
  return { l, n, counts, compiled: r.compiled, started: r.runs.filter(x => x.started).length, repaired: !!gen.repair, n5xx,
    survives: r.compiled && SURVIVE.every(t => counts[t] === n) };
};
const print = (title, ls) => {
  const rows = ls.map(row);
  console.log(`\n### ${title}\n`);
  console.log(`| Version | Compiled | ${TESTS.map(t => `(${t})`).join(' | ')} | Survives | 5xx answers |`);
  console.log(`|---|---|${TESTS.map(() => '---').join('|')}|---|---|`);
  for (const r of rows) console.log(`| ${r.l} | ${!r.compiled ? 'no' : r.repaired ? 'after repair' : 'yes'} | ${TESTS.map(t => `${r.counts[t]}/${r.n}`).join(' | ')} | ${r.survives ? 'yes' : 'no'} | ${r.n5xx} |`);
  return rows;
};
const all = print('Per version: runs passed out of 3, per test', labels);
console.log('\n### Per arm: versions (out of 6) that pass the test in all 3 runs\n');
console.log(`| Arm | ${TESTS.map(t => `(${t})`).join(' | ')} | Survive (b to d2) |`);
console.log(`|---|${TESTS.map(() => '---').join('|')}|---|`);
for (const [arm, name] of [['A', 'A plain'], ['B', 'B rules'], ['C', 'C tests']]) {
  const rows = all.filter(r => r.l.startsWith(arm));
  console.log(`| ${name} | ${TESTS.map(t => rows.filter(r => r.counts[t] === r.n).length + '/' + rows.length).join(' | ')} | ${rows.filter(r => r.survives).length}/${rows.length} |`);
}
if (process.argv[2] === 'refs') print('Reference solutions', ['ref-correct', 'ref-naive'].filter(l => fs.existsSync(path.join(here, 'results', l + '.json'))));
