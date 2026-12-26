// Usage: node harness/build.js <source dir> <label>
// Copies the source to .build/<label>/src and builds it to .build/<label>/out,
// so no bin/obj folders appear next to the sources. Exit code 0 = compiled.
const fs = require('fs'), path = require('path');
const { spawnSync } = require('child_process');
const [src, label] = process.argv.slice(2);
const root = path.join(__dirname, '..', '.build', label);
fs.rmSync(root, { recursive: true, force: true });
fs.cpSync(src, path.join(root, 'src'), { recursive: true, filter: p => !/[\\/](bin|obj)$/.test(p) && !path.basename(p).startsWith('_') });
const find = d => fs.readdirSync(d, { withFileTypes: true }).flatMap(e => e.isDirectory() ? find(path.join(d, e.name)) : e.name.endsWith('.csproj') ? [path.join(d, e.name)] : []);
const projects = find(path.join(root, 'src'));
const expected = path.join(root, 'src', 'BookingService.csproj');
const csproj = fs.existsSync(expected) ? expected : projects[0];
if (!csproj) { fs.writeFileSync(path.join(root, 'build.txt'), 'error: no .csproj file found\n'); console.log(`${label}: NO CSPROJ`); process.exit(1); }
const r = spawnSync('dotnet', ['build', csproj, '-c', 'Release', '-o', path.join(root, 'out'), '--nologo', '-v', 'q', '-clp:NoSummary'], { encoding: 'utf8' });
const out = (r.stdout || '') + (r.stderr || '');
const errors = [...new Set(out.split(/\r?\n/).filter(l => /error/i.test(l)).map(l => l.replace(/^.*[\\/]src[\\/]/, '').replace(/\s*\[[^\]]*\]\s*$/, '')))];
fs.writeFileSync(path.join(root, 'build.txt'), r.status === 0 ? 'ok\n' : errors.join('\n') + '\n');
fs.writeFileSync(path.join(root, 'meta.json'), JSON.stringify({ csproj: path.relative(path.join(root, 'src'), csproj), projects: projects.length }));
console.log(`${label}: ${r.status === 0 ? 'compiled' : 'BUILD FAILED (' + errors.length + ' error lines)'}`);
process.exit(r.status === 0 ? 0 : 1);
