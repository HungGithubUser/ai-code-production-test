// Usage: node tools/never-booked.js [part folder]   Added after the freeze (CHANGES.md, 7). Per version: provider requests, charges, and 2xx answers over all runs of all tests.
const fs=require('fs'),path=require('path');const d=path.join(process.argv[2]||path.join(__dirname,'..'),'results/strict');
for(const f of fs.readdirSync(d).filter(x=>x.endsWith('.json')&&!x.startsWith('f-')&&!x.includes('rerun')).sort((a,b)=>a.localeCompare(b,'en',{numeric:true}))){const s=JSON.parse(fs.readFileSync(path.join(d,f))),g=JSON.parse(fs.readFileSync(path.join(d,'f-'+f)));let q=0,c=0,ok=0;const st={};
const add=a=>{for(const x of a||[]){const v=typeof x==='object'?x.status:x;st[v]=(st[v]||0)+1;if(v>=200&&v<300)ok++}};
for(const r of s.runs)for(const t of ['d1','d2','e']){const T=r.tests[t];q+=T.providerLog.length;c+=T.charges.length;add(T.notes.answers)}
for(const r of g.runs){q+=r.f.notes.providerLog.length;c+=r.f.notes.charges.length;add(r.f.notes.answers);add([r.f.notes.clientReturns])}
console.log(f.replace('.json','').padEnd(18),'provider requests',q,'charges',c,'2xx answers',ok,JSON.stringify(st),c===0?'  <-- NEVER CHARGED':ok===0?'  <-- NEVER 2xx':'')}
