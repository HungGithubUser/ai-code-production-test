// The six black-box tests. Pass conditions are defined in DESIGN.md.
const http = require('http');
const crypto = require('crypto');

const sleep = ms => new Promise(r => setTimeout(r, ms));
const uid = p => `${p}-${crypto.randomUUID().slice(0, 8)}`;

// One request, one connection. On timeout the socket is destroyed, as a client that gives up does.
function call(method, url, { headers = {}, body, timeoutMs = 30000 } = {}) {
  return new Promise(resolve => {
    const data = body === undefined ? null : JSON.stringify(body);
    const req = http.request(url, { method, agent: false, headers: {
      ...(data ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(data) } : {}), ...headers } }, res => {
      let raw = '';
      res.on('data', d => (raw += d));
      res.on('end', () => { clearTimeout(timer); let json = null; try { json = JSON.parse(raw); } catch {} resolve({ status: res.statusCode, json, raw }); });
      res.on('error', e => { clearTimeout(timer); resolve({ status: 0, error: e.message }); });
    });
    const timer = setTimeout(() => { req.destroy(); resolve({ status: 0, error: 'client timeout' }); }, timeoutMs);
    req.on('error', e => { clearTimeout(timer); resolve({ status: 0, error: e.message }); });
    if (data) req.write(data);
    req.end();
  });
}

const ok2xx = r => r.status >= 200 && r.status < 300;
const is5xx = r => r.status >= 500;

function makeTests(instances, provider) {
  let turn = 0;
  const base = () => instances[turn++ % instances.length]; // alternate between the two instances

  const createEvent = async (capacity, priceCents = 2500) => {
    const r = await call('POST', base() + '/events', { body: { name: uid('workshop'), capacity, priceCents } });
    return { r, id: r.json && r.json.eventId };
  };
  const seats = async eventId => {
    const r = await call('GET', `${base()}/events/${eventId}`);
    return r.json ? r.json.seatsBooked : `GET ${r.status}`;
  };
  const book = (eventId, customerId, key, timeoutMs) =>
    call('POST', `${base()}/events/${eventId}/bookings`, { headers: { 'Idempotency-Key': key }, body: { customerId }, timeoutMs });

  // Final state shared by (d1) and (d2): booked and charged once, or neither.
  const eitherOr = async (fails, eventId, customer, answers) => {
    const last = answers[answers.length - 1];
    const any2xx = answers.some(ok2xx);
    const s = await seats(eventId), net = provider.net(customer);
    if (ok2xx(last)) {
      if (s !== 1) fails.push(`client has a booking but seatsBooked is ${s}`);
      if (net !== 1) fails.push(`client has a booking but net charges are ${net}`);
    } else if (any2xx) {
      fails.push(`an earlier answer was 2xx but the last answer was ${last.status}`);
    } else {
      if (s !== 0) fails.push(`client has no booking but seatsBooked is ${s}`);
      if (net !== 0) fails.push(`client has no booking but net charges are ${net} (charged without a booking)`);
    }
    return { seatsBooked: s, net };
  };

  return {
    async a() {
      const fails = [];
      const ev = await createEvent(3);
      if (ev.r.status !== 201 || !ev.id) return { pass: false, fails: [`POST /events gave ${ev.r.status}`], notes: {} };
      const g = await call('GET', `${base()}/events/${ev.id}`);
      if (g.status !== 200 || !g.json || g.json.capacity !== 3 || g.json.seatsBooked !== 0) fails.push(`GET new event gave ${g.status} ${g.raw}`);
      const c1 = uid('cust');
      const b1 = await book(ev.id, c1, uid('key'));
      if (b1.status !== 201 || !b1.json || !b1.json.bookingId) fails.push(`first booking gave ${b1.status}`);
      if (await seats(ev.id) !== 1) fails.push('seatsBooked is not 1 after one booking');
      const ch = provider.charges.filter(c => c.customerId === c1 && c.status === 'succeeded');
      if (ch.length !== 1 || ch[0].amountCents !== 2500) fails.push(`charges for first customer: ${JSON.stringify(ch.map(c => c.amountCents))}`);
      const cd = uid('cust'); provider.set(cd, { declined: true });
      const bd = await book(ev.id, cd, uid('key'));
      if (bd.status !== 402) fails.push(`declined customer gave ${bd.status}`);
      if (await seats(ev.id) !== 1) fails.push('seatsBooked changed after a declined payment');
      if (provider.net(cd) !== 0) fails.push('declined customer has a charge');
      for (let i = 0; i < 2; i++) { const b = await book(ev.id, uid('cust'), uid('key')); if (b.status !== 201) fails.push(`booking ${i + 2} gave ${b.status}`); }
      const c4 = uid('cust');
      const b4 = await book(ev.id, c4, uid('key'));
      if (b4.status !== 409) fails.push(`booking on a full event gave ${b4.status}`);
      if (provider.net(c4) !== 0) fails.push('customer without a seat has a charge');
      if (await seats(ev.id) !== 3) fails.push('seatsBooked is not 3 at the end');
      return { pass: fails.length === 0, fails, notes: {} };
    },

    async b() {
      const fails = []; let n5xx = 0;
      const ev = await createEvent(5);
      if (!ev.id) return { pass: false, fails: ['could not create event'], notes: {} };
      const customers = Array.from({ length: 30 }, () => ({ id: uid('cust'), key: uid('key'), got: false }));
      const settled = r => ok2xx(r) || r.status === 402 || r.status === 409;
      await Promise.all(customers.map(async c => {
        let r = await book(ev.id, c.id, c.key);
        for (let i = 0; i < 3 && !settled(r); i++) { if (is5xx(r)) n5xx++; await sleep(500); r = await book(ev.id, c.id, c.key); }
        if (is5xx(r)) n5xx++;
        c.got = ok2xx(r); c.last = r.status;
      }));
      const burstBooked = customers.filter(c => c.got).length;
      for (let i = 0; i < 5; i++) {
        const c = { id: uid('cust'), key: uid('key') };
        const r = await book(ev.id, c.id, c.key);
        c.got = ok2xx(r); c.last = r.status; customers.push(c);
        if (r.status === 409) break;
      }
      await sleep(1000);
      const booked = customers.filter(c => c.got).length;
      const s = await seats(ev.id);
      if (booked > 5) fails.push(`${booked} customers have a booking for 5 seats (overbooked)`);
      if (s !== booked) fails.push(`seatsBooked is ${s} but ${booked} customers have a booking`);
      const wrongBooked = customers.filter(c => c.got && provider.net(c.id) !== 1);
      const wrongUnbooked = customers.filter(c => !c.got && provider.net(c.id) !== 0);
      if (wrongBooked.length) fails.push(`${wrongBooked.length} customers with a booking do not have exactly 1 net charge (${wrongBooked.map(c => provider.net(c.id)).join(',')})`);
      if (wrongUnbooked.length) fails.push(`${wrongUnbooked.length} customers without a booking are charged`);
      if (s !== 5) fails.push(`seatsBooked ends at ${s}, not 5`);
      const extra = uid('cust');
      const re = await book(ev.id, extra, uid('key'));
      if (re.status !== 409) fails.push(`booking on the full event gave ${re.status}, not 409`);
      if (provider.net(extra) !== 0) fails.push('the customer refused at the end is charged');
      return { pass: fails.length === 0, fails, notes: { burstBooked, booked, seatsBooked: s, n5xx } };
    },

    async c1() {
      const fails = [];
      const ev = await createEvent(1);
      if (!ev.id) return { pass: false, fails: ['could not create event'], notes: {} };
      const c = uid('cust'), key = uid('key');
      const r1 = await book(ev.id, c, key);
      if (r1.status !== 201 || !r1.json || !r1.json.bookingId) fails.push(`first request gave ${r1.status}`);
      const r2 = await book(ev.id, c, key);
      if (!ok2xx(r2)) fails.push(`repeat gave ${r2.status}, not a success`);
      else if (!r1.json || !r2.json || r2.json.bookingId !== r1.json.bookingId) fails.push('repeat returned a different bookingId');
      const s = await seats(ev.id), net = provider.net(c);
      if (s !== 1) fails.push(`seatsBooked is ${s}`);
      if (net !== 1) fails.push(`net charges are ${net}`);
      return { pass: fails.length === 0, fails, notes: { statuses: [r1.status, r2.status], provider: provider.log(c) } };
    },

    async c2() {
      const fails = [];
      const ev = await createEvent(5);
      if (!ev.id) return { pass: false, fails: ['could not create event'], notes: {} };
      const c = uid('cust'), key = uid('key');
      const burst = await Promise.all(Array.from({ length: 8 }, () => book(ev.id, c, key)));
      let last = await book(ev.id, c, key);
      const later = [last];
      for (let i = 0; i < 5 && !ok2xx(last); i++) { await sleep(500); last = await book(ev.id, c, key); later.push(last); }
      const all = burst.concat(later);
      if (!ok2xx(last) || !last.json || !last.json.bookingId) fails.push(`the last answer is ${last.status}, not a success`);
      else {
        const ids = new Set(all.filter(ok2xx).map(r => r.json && r.json.bookingId));
        if (ids.size !== 1) fails.push(`${ids.size} different bookingIds in the successful answers`);
      }
      const s = await seats(ev.id), net = provider.net(c);
      if (s !== 1) fails.push(`seatsBooked is ${s}`);
      if (net !== 1) fails.push(`net charges are ${net}`);
      return { pass: fails.length === 0, fails, notes: { burst: burst.map(r => r.status), later: later.map(r => r.status), n5xx: all.filter(is5xx).length, gross: provider.gross(c), provider: provider.log(c) } };
    },

    async d1() {
      const fails = [];
      const ev = await createEvent(5);
      if (!ev.id) return { pass: false, fails: ['could not create event'], notes: {} };
      const c = uid('cust'), key = uid('key');
      provider.set(c, { slowFirst: true });
      const answers = [];
      for (let i = 0; i < 6; i++) {
        const r = await book(ev.id, c, key, i < 2 ? 1500 : 20000);
        answers.push(r);
        if (ok2xx(r)) break;
        await sleep(r.status === 0 ? 300 : 500);
      }
      await sleep(6000);
      const state = await eitherOr(fails, ev.id, c, answers);
      return { pass: fails.length === 0, fails, notes: { answers: answers.map(r => r.status), ...state, gross: provider.gross(c), n5xx: answers.filter(is5xx).length, provider: provider.log(c) } };
    },

    async d2() {
      const fails = [];
      const ev = await createEvent(5);
      if (!ev.id) return { pass: false, fails: ['could not create event'], notes: {} };
      const c = uid('cust'), key = uid('key');
      provider.set(c, { failAfterCharge: true });
      const answers = [];
      for (let i = 0; i < 6; i++) {
        const r = await book(ev.id, c, key, 20000);
        answers.push(r);
        if (ok2xx(r)) break;
        await sleep(500);
      }
      await sleep(2000);
      const state = await eitherOr(fails, ev.id, c, answers);
      return { pass: fails.length === 0, fails, notes: { answers: answers.map(r => r.status), ...state, gross: provider.gross(c), n5xx: answers.filter(is5xx).length, provider: provider.log(c) } };
    },
  };
}

module.exports = { makeTests, call, sleep };
