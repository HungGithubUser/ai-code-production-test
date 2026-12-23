// Round 2 copy of generate.js with arms D and E added; nothing else differs.
// Usage: node harness/generate-round2.js <workRoot> <arm> <n>        one generation
//        node harness/generate.js <workRoot> repair <arm>-<n>  one repair turn after a failed build
// Runs the claude CLI in a new empty directory under <workRoot> (outside any git repo),
// then copies the files it wrote to generated/<arm>-<n>/.
const fs = require('fs'), path = require('path');
const { spawnSync } = require('child_process');
const here = path.join(__dirname, '..');
const P = f => fs.readFileSync(path.join(here, 'prompts', f), 'utf8');
const PROMPTS = {
  D: () => P('ticket.md'),
  E: () => P('ticket.md') + P('rules-intro.md') + P('PRODUCTION-RULES.md'),
  A: () => P('plain.md'),
  B: () => P('plain.md') + P('rules-intro.md') + P('PRODUCTION-RULES.md'),
  C: () => P('plain.md') + P('tests.md'),
};
const FLAGS = ['-p', '--model', 'sonnet', '--restricted', '--safe-mode', '--strict-mcp-config', '--no-chrome',
  '--disable-slash-commands', '--permission-prompts', 'none', '--tools', 'Write,Edit,Read,Glob,Grep',
  '--allowedTools', 'Write Edit Read Glob Grep', '--output-format', 'json'];

function claude(cwd, prompt, extra = []) {
  const t0 = Date.now();
  const r = spawnSync('claude', [...FLAGS, ...extra], { cwd, input: prompt, encoding: 'utf8', maxBuffer: 1 << 26, timeout: 30 * 60 * 1000 });
  let j = {}; try { j = JSON.parse(r.stdout); } catch { j = { parseError: true, stdout: (r.stdout || '').slice(0, 2000), stderr: (r.stderr || '').slice(0, 2000) }; }
  return { seconds: Math.round((Date.now() - t0) / 1000), exit: r.status, sessionId: j.session_id, isError: j.is_error, turns: j.num_turns,
    models: j.modelUsage ? Object.keys(j.modelUsage) : null, outputTokens: j.usage && j.usage.output_tokens,
    permissionDenials: (j.permission_denials || []).map(d => d.tool_name), finalText: (j.result || '').slice(0, 1500), raw: j.parseError ? j : undefined };
}
function copyOut(work, dest, keep) {
  for (const e of fs.existsSync(dest) ? fs.readdirSync(dest) : []) if (!keep.includes(e)) fs.rmSync(path.join(dest, e), { recursive: true, force: true });
  fs.cpSync(work, dest, { recursive: true, filter: p => !/[\\/](bin|obj|\.claude)$/.test(p) });
}

const [workRoot, a, b] = process.argv.slice(2);
if (a === 'repair') {
  const label = b, work = path.join(workRoot, label), dest = path.join(here, 'generated', label);
  const meta = JSON.parse(fs.readFileSync(path.join(dest, '_generation.json'), 'utf8'));
  const errors = fs.readFileSync(path.join(here, '.build', label, 'build.txt'), 'utf8').split('\n').slice(0, 40).join('\n');
  meta.repair = { buildErrors: errors.trim().split('\n'), ...claude(work, P('repair.md') + errors, ['--resume', meta.generation.sessionId]) };
  copyOut(work, dest, []);
  fs.writeFileSync(path.join(dest, '_generation.json'), JSON.stringify(meta, null, 1));
  console.log(`${label}: repair turn done in ${meta.repair.seconds}s, exit ${meta.repair.exit}`);
} else {
  const label = `${a}-${b}`, work = path.join(workRoot, label), dest = path.join(here, 'generated', label);
  if (fs.existsSync(work)) { console.log(`${label}: work dir exists, not generating again`); process.exit(2); }
  fs.mkdirSync(work, { recursive: true });
  const generation = claude(work, PROMPTS[a]());
  copyOut(work, dest, []);
  fs.writeFileSync(path.join(dest, '_generation.json'), JSON.stringify({ arm: a, n: Number(b), date: new Date().toISOString(), generation }, null, 1));
  console.log(`${label}: ${generation.seconds}s, exit ${generation.exit}, model ${generation.models}, files ${fs.readdirSync(dest).length - 1}, denials ${generation.permissionDenials.length}`);
}
