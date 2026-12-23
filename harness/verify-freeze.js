// Usage: node harness/verify-freeze.js
// Checks the sha256 hashes in FREEZE.txt and FREEZE-ROUND-2.txt against the files in this folder.
// The two design files carry a marked correction in this public copy (see the note at the top of each).
// For those two, the correction is undone in memory first, so the hash of the original frozen text is checked.
const fs = require('fs'), path = require('path'), crypto = require('crypto');
const here = path.join(__dirname, '..');
const NOTE = /> \*\*Correction \(public copy\)[^\n]*\r?\n\r?\n/;
const UNDO = {
  'DESIGN.md': [['an AI-written solution, checked against the tests.', 'a hand-written, hand-checked solution.'],
                ['written by the same author who designed the tests', 'written by the same person who designed the tests']],
  'DESIGN-ROUND-2.md': [['the ticket was written by the same author, who knew', 'the ticket was written by the same person, who knew']],
};
let bad = 0;
for (const freeze of ['FREEZE.txt', 'FREEZE-ROUND-2.txt']) {
  for (const line of fs.readFileSync(path.join(here, freeze), 'utf8').split(/\r?\n/)) {
    const m = line.match(/^([0-9a-f]{64}) \*(.+)$/); if (!m) continue;
    let text = fs.readFileSync(path.join(here, m[2]), 'latin1');
    const undo = UNDO[m[2]];
    if (undo) { text = text.replace(NOTE, ''); for (const [now, was] of undo) text = text.replace(now, was); }
    const ok = crypto.createHash('sha256').update(text, 'latin1').digest('hex') === m[1];
    if (!ok) bad++;
    console.log(`${ok ? 'ok      ' : 'MISMATCH'} ${freeze}: ${m[2]}${undo ? ' (correction undone)' : ''}`);
  }
}
process.exit(bad ? 1 : 0);
