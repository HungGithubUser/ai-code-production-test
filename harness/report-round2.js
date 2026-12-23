// Usage: node harness/report-round2.js  -> round 2 tables (markdown) from results/*.json
const fs = require('fs'), path = require('path');
const R = path.join(__dirname, '..', 'results');
const T = ['a', 'b', 'c1', 'c2', 'd1', 'd2'];
const main = l => JSON.parse(fs.readFileSync(path.join(R, l + '.json'), 'utf8'));
const e = l => JSON.parse(fs.readFileSync(path.join(R, 'e-' + l + '.json'), 'utf8'));
const cnt = (l, t) => main(l).runs.filter(x => x.tests[t].pass).length;
const ecnt = l => e(l).runs.filter(x => x.e.pass).length;
const ids = a => [1, 2, 3, 4, 5, 6].map(n => `${a}-${n}`);
console.log('### Round 2, per version: runs passed out of 3\n');
console.log(`| Version | ${T.map(t => `(${t})`).join(' | ')} | (e) |\n|---|${T.map(() => '---').join('|')}|---|`);
for (const l of [...ids('D'), ...ids('E')]) console.log(`| ${l} | ${T.map(t => cnt(l, t) + '/3').join(' | ')} | ${ecnt(l)}/3 |`);
console.log('\n### Round 2, per arm: versions (out of 6) that pass the test in all 3 runs\n');
console.log(`| Arm | ${T.map(t => `(${t})`).join(' | ')} | (e) |\n|---|${T.map(() => '---').join('|')}|---|`);
for (const [a, name] of [['D', 'D ticket'], ['E', 'E ticket + rules']])
  console.log(`| ${name} | ${T.map(t => ids(a).filter(l => cnt(l, t) === 3).length + '/6').join(' | ')} | ${ids(a).filter(l => ecnt(l) === 3).length}/6 |`);
console.log('\n### Test (e) on round 1\'s versions: versions (out of 6) that pass in all 3 runs\n');
console.log('| Arm | (e) killed during the charge | Runs passed |\n|---|---|---|');
for (const [a, name] of [['A', 'A plain'], ['B', 'B rules'], ['C', 'C tests']])
  console.log(`| ${name} | ${ids(a).filter(l => ecnt(l) === 3).length}/6 | ${ids(a).reduce((s, l) => s + ecnt(l), 0)}/18 |`);
