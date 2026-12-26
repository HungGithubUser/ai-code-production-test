// Usage: node tools/final-count.js   Added after the freeze. The table of RESULT.md from the raw result files, both rounds; every verdict is checked against the log of its own round.
const fs=require('fs'),path=require('path'),top=path.join(__dirname,'..');const J=f=>JSON.parse(fs.readFileSync(path.join(top,'results/strict',f+'.json'),'utf8')),K=['d1','d2','e','f'];
const lines=r=>fs.readdirSync(top).filter(f=>f.startsWith(`runs-round${r}-`)).flatMap(f=>fs.readFileSync(path.join(top,f),'utf8').split(/\r?\n/));const LOG={1:lines(1),2:lines(2)};
const build=fs.readFileSync(path.join(top,'build.log'),'utf8').split(/\r?\n/);
const mostNet=cs=>{const n={};for(const c of cs)if(c.status==='succeeded')n[c.customerId]=(n[c.customerId]||0)+1;return Math.max(0,...Object.values(n))};
function v(l,round,suffix=''){const s=J(l+suffix),g=J('f-'+l+suffix),p={},tw={};let ch=0,he=0;
 for(const t of['d1','d2','e']){p[t]=s.runs.filter(r=>r.tests[t].pass).length;tw[t]=s.runs.filter(r=>mostNet(r.tests[t].charges)>1).length;for(const r of s.runs){ch+=r.tests[t].charges.length;he+=!!r.tests[t].harnessError}}
 p.f=g.runs.filter(r=>r.f.pass).length;tw.f=g.runs.filter(r=>Math.max(...r.f.notes.changes.map(c=>c.net))>1).length;for(const r of g.runs)ch+=r.f.notes.charges.length;
 const q={d1:0,d2:0,e:0,f:0};let n=0;for(const x of LOG[round]){let m;if((m=x.match(/^(\S+) short run \d: d1=(\w+) d2=(\w+) e=(\w+)/))&&m[1]===l){n++;['d1','d2','e'].forEach((t,i)=>q[t]+=m[i+2]==='pass')}else if((m=x.match(/^(\S+) customer \d: f=(\w+)/))&&m[1]===l){n++;q.f+=m[2]==='pass'}}
 const agree=n===6&&s.runs.length===3&&g.runs.length===3&&K.every(t=>q[t]===p[t]),b=build.filter(x=>x.startsWith(l+':'));
 const mixed=K.filter(t=>p[t]%3),cat=K.some(t=>tw[t])?'charged twice':!ch?'never booked anyone':K.every(t=>p[t]===3)?'passed all four':'other failure only';
 return{l,p,tw,cat,agree,he,mixed,firstBuild:!/FAILED/.test(b[0]||''),lastBuild:/compiled/.test(b[b.length-1]||'')}}
// Read from the code, not from the logs: this version refuses to repeat a charge after 23 hours (BookingEndpoints.cs, RetryPendingBooking), so its double charge exists only in the simulated day (DESIGN.md, main number).
const AGE_LIMIT=['sonnet46-R-6'];
const T={},bad=[];const show=(r,x='')=>{console.log((r.l+x).padEnd(24),r.cat.padEnd(20),K.map(k=>`${k} ${r.p[k]}/3${r.tw[k]?` twice ${r.tw[k]}`:''}`).join(', '),r.firstBuild?'':'(repaired)',r.mixed.length?'RUNS DISAGREE '+r.mixed:'');if(!r.agree||r.he||!r.lastBuild)bad.push(r.l+x)};
for(const s of[1,2])for(const c of['A-1','A-3','ref-naive']){show(v(`ctl${s}-${c}`,1,'-round1'),' round 1');show(v(`ctl${s}-${c}`,2),' round 2')}
for(const m of['haiku55','sonnet46','opus56'])for(const a of'NR')for(let i=1;i<=6;i++){const r=v(`${m}-${a}-${i}`,m==='sonnet46'?2:1);show(r);if(AGE_LIMIT.includes(r.l)&&r.cat==='charged twice'){r.cat='other failure only';r.apart=true;console.log('   ^ stops repeating before 24 hours: counted as other failure (d1, d2)')}const t=T[`${m} ${a}`]||={versions:0,'charged twice':0,'twice before reading code':0,'other failure only':0,'never booked anyone':0,'passed all four':0,'not built at first':0,d1:0,d2:0,e:0,f:0};t.versions++;t[r.cat]++;if(r.cat==='charged twice'||r.apart)t['twice before reading code']++;if(!r.firstBuild)t['not built at first']++;for(const k of K)t[k]+=r.p[k]===3}
console.table(T);const C=(n,k)=>{if(k<0||k>n)return 0;let r=1;for(let i=0;i<k;i++)r=r*(n-i)/(i+1);return r},F=(a,n,b,m)=>{const s=a+b,q=x=>C(n,x)*C(m,s-x)/C(n+m,s);let p=0;for(let x=0;x<=s;x++)if(q(x)>0&&q(x)<=q(a)*(1+1e-9))p+=q(x);return p.toFixed(4)};
const M=['haiku55','sonnet46','opus56'],P2={N:11,R:0};
for(const a of'NR'){const g=m=>T[m+' '+a]['charged twice'];for(const m of M)console.log(a,m,g(m)+'/6, sonnet56 (part 2)',P2[a]+'/12: p =',F(g(m),6,P2[a],12));for(const[x,y]of[[0,1],[0,2],[1,2]])console.log(a,M[x],g(M[x])+'/6,',M[y],g(M[y])+'/6:',Math.abs(g(M[x])-g(M[y])),'apart, p =',F(g(M[x]),6,g(M[y]),6))}
console.log('Without the version that never booked: haiku55 N 0/5, opus56 N 5/6: p =',F(0,5,5,6));
console.log('log differs, harness error or not built:',bad.length?bad:'none');
