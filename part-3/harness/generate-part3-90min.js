// Part 3 copy of generate-part2.js. Differences: a model argument, the effort level written out, a check of the model ID, and labels <model>-<arm>-<n>. Time limit 90 instead of 30 minutes (CHANGES.md, 5).
// Usage: node harness/generate-part3.js <workRoot> <model> <arm> <n>          one generation
//        node harness/generate-part3.js <workRoot> repair <model>-<arm>-<n>   one repair turn after a failed build
// Runs the claude CLI in a new empty directory under <workRoot> (outside any git repo),
// then copies the files it wrote to generated/<arm>-<n>/.
const fs = require('fs'), path = require('path');
const { spawnSync } = require('child_process');
const here = path.join(__dirname, '..');
const P = f => fs.readFileSync(path.join(here, 'prompts', f), 'utf8');
const PROMPTS = {
  N: () => P('plain.md'),              // the old text, byte for byte
  R: () => P('plain-real-rules.md'),   // the provider's real rules
};
const MODELS = { haiku55: 'claude-haiku-5-5', sonnet46: 'claude-sonnet-4-6', opus56: 'claude-opus-5-6' };
const FLAGS = ['-p', '--effort', 'medium', '--restricted', '--safe-mode', '--strict-mcp-config', '--no-chrome',
  '--disable-slash-commands', '--permission-prompts', 'none', '--tools', 'Write,Edit,Read,Glob,Grep',
  '--allowedTools', 'Write Edit Read Glob Grep', '--output-format', 'json'];

function claude(cwd, prompt, model, extra = []) {
  const t0 = Date.now();
  const r = spawnSync('claude', [...FLAGS, '--model', MODELS[model], ...extra], { cwd, input: prompt, encoding: 'utf8', maxBuffer: 1 << 26, timeout: 90 * 60 * 1000 });
  let j = {}; try { j = JSON.parse(r.stdout); } catch { j = { parseError: true, stdout: (r.stdout || '').slice(0, 2000), stderr: (r.stderr || '').slice(0, 2000) }; }
  return { seconds: Math.round((Date.now() - t0) / 1000), exit: r.status, sessionId: j.session_id, isError: j.is_error, turns: j.num_turns,
    models: j.modelUsage ? Object.keys(j.modelUsage) : null, outputTokens: j.usage && j.usage.output_tokens,
    permissionDenials: (j.permission_denials || []).map(d => d.tool_name), finalText: (j.result || '').slice(0, 1500), raw: j.parseError ? j : undefined };
}
function copyOut(work, dest, keep) {
  for (const e of fs.existsSync(dest) ? fs.readdirSync(dest) : []) if (!keep.includes(e)) fs.rmSync(path.join(dest, e), { recursive: true, force: true });
  fs.cpSync(work, dest, { recursive: true, filter: p => !/[\\/](bin|obj|\.claude)$/.test(p) });
}

const [workRoot, a, b, n] = process.argv.slice(2);
if (a === 'repair') {
  const label = b, work = path.join(workRoot, label), dest = path.join(here, 'generated', label);
  const meta = JSON.parse(fs.readFileSync(path.join(dest, '_generation.json'), 'utf8'));
  const errors = fs.readFileSync(path.join(here, '.build', label, 'build.txt'), 'utf8').split('\n').slice(0, 40).join('\n');
  meta.repair = { buildErrors: errors.trim().split('\n'), ...claude(work, P('repair.md') + errors, b.split('-')[0], ['--resume', meta.generation.sessionId]) };
  copyOut(work, dest, []);
  fs.writeFileSync(path.join(dest, '_generation.json'), JSON.stringify(meta, null, 1));
  console.log(`${label}: repair turn done in ${meta.repair.seconds}s, exit ${meta.repair.exit}`);
} else {
  if (!MODELS[a] || !PROMPTS[b] || !n) { console.log('bad arguments'); process.exit(2); }
  const label = `${a}-${b}-${n}`, work = path.join(workRoot, label), dest = path.join(here, 'generated', label);
  if (fs.existsSync(work)) { console.log(`${label}: work dir exists, not generating again`); process.exit(2); }
  fs.mkdirSync(work, { recursive: true });
  const generation = claude(work, PROMPTS[b](), a);
  copyOut(work, dest, []);
  fs.writeFileSync(path.join(dest, '_generation.json'), JSON.stringify({ model: a, arm: b, n: Number(n), date: new Date().toISOString(), generation }, null, 1));
  console.log(`${label}: ${generation.seconds}s, exit ${generation.exit}, model ${generation.models}, files ${fs.readdirSync(dest).length - 1}, denials ${generation.permissionDenials.length}`);
  if (JSON.stringify(generation.models) !== JSON.stringify([MODELS[a]])) { console.log(`${label}: STOP, wrong model ${generation.models}`); process.exit(255); }
}
