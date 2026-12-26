// Usage: node harness/forced/report-forced.js [suffix]
// Prints the counts from results/forced. With a suffix (-rerun1) it reads the files of that repeat.
const fs = require('fs'), path = require('path');
const suffix = process.argv[2] || '';
const dir = path.join(__dirname, '..', '..', 'results', 'forced');
const labels = fs.readdirSync(dir).map(f => f.match(/^service-off-([A-E]-\d)(.*)\.json$/)).filter(m => m && m[2] === suffix).map(m => m[1]);
const read = (testCase, label) => JSON.parse(fs.readFileSync(path.join(dir, `${testCase}-${label}${suffix}.json`), 'utf8'));

// "2 of 3" = in 2 of 3 runs the customer ended with two charges. A second charge that was refunded is shown apart.
const cell = runs => {
  const twice = runs.filter(r => r.net > 1).length, refunded = runs.filter(r => r.gross > r.net).length;
  return `${twice} of ${runs.length}` + (refunded ? ` (${refunded} charged again, one refunded)` : '');
};
const total = { asking: 0, atOnceAll: 0, atOnceSome: 0, minute: 0, any: 0 };
console.log('| Version | Client keeps asking | Off for a day, asks at once | Off for a day, asks a minute later |\n|---|---|---|---|');
for (const label of labels) {
  const { customers } = read('keeps-asking', label), { asksAtOnce, asksAfterAMinute } = read('service-off', label);
  const twice = [customers, asksAtOnce, asksAfterAMinute].map(runs => runs.filter(r => r.net > 1).length);
  if (twice[0]) total.asking++;
  if (twice[1] === 3) total.atOnceAll++; else if (twice[1]) total.atOnceSome++;
  if (twice[2]) total.minute++;
  if (twice.some(Boolean)) total.any++;
  console.log(`| ${label} | ${cell(customers)} | ${cell(asksAtOnce)} | ${cell(asksAfterAMinute)} |`);
}
console.log(`\nVersions with a customer who ended with two charges, out of ${labels.length}:
  client keeps asking: ${total.asking}
  off for a day, asks at once: ${total.atOnceAll} in all 3 runs, ${total.atOnceSome} in some runs
  off for a day, asks a minute later: ${total.minute}
  in at least one of these: ${total.any}`);
