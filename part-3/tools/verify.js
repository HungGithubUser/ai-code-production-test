// Usage: node part-3/tools/verify.js   Checks the hashes in FREEZE.txt and generated.sha256 against the files in part-3/.
// The _generation.json files cannot match: session ids and local paths were removed from them for this public copy. DESIGN.md cannot match: one sentence was changed (README.md, last section).
const fs = require('fs'), path = require('path'), crypto = require('crypto');
const here = path.join(__dirname, '..');
let bad = 0;
for (const list of ['FREEZE.txt', 'generated.sha256']) {
  let ok = 0, edited = 0;
  for (const line of fs.readFileSync(path.join(here, list), 'utf8').split(/\r?\n/)) {
    const m = line.match(/^([0-9a-f]{64}) [ *](.+)$/); if (!m) continue;
    const same = crypto.createHash('sha256').update(fs.readFileSync(path.join(here, m[2]))).digest('hex') === m[1];
    if (same) ok++;
    else if (/_generation\.json$|^DESIGN\.md$/.test(m[2])) edited++;
    else { bad++; console.log('MISMATCH', list, m[2]); }
  }
  console.log(`${list}: ${ok} match` + (edited ? `, ${edited} changed for this public copy (see README.md)` : ''));
}
process.exit(bad ? 1 : 0);
