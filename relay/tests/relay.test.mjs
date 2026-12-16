// The relay's rules, against a running relay: RELAY=ws://127.0.0.1:8090/help/ws node tests/relay.test.mjs
// (start it with the small limits in tests/run.sh)
import { randomBytes } from 'node:crypto';
import assert from 'node:assert/strict';
const URL_ = process.env.RELAY || 'ws://127.0.0.1:8090/help/ws';
const room = () => randomBytes(32).toString('base64url');
const sleep = ms => new Promise(r => setTimeout(r, ms));

class Side {
    constructor(opts) {
        this.in = []; this.wait = []; this.closed = false;
        this.ws = new WebSocket(URL_, opts); this.ws.binaryType = 'arraybuffer';
        this.ws.onmessage = e => { const m = typeof e.data === 'string' ? JSON.parse(e.data) : new Uint8Array(e.data); const w = this.wait.shift(); w ? w(m) : this.in.push(m); };
        this.ws.onclose = () => { this.closed = true; this.wait.splice(0).forEach(w => w('closed')); };
        this.open = new Promise((ok, no) => { this.ws.onopen = ok; this.ws.onerror = () => no(new Error('refused')); });
    }
    async join(r, room) { await this.open; this.ws.send(JSON.stringify({ r, room })); return this; }
    next(ms = 3000) {
        if (this.in.length) return Promise.resolve(this.in.shift());
        if (this.closed) return Promise.resolve('closed');
        return Promise.race([new Promise(ok => this.wait.push(ok)), sleep(ms).then(() => 'nothing')]);
    }
}
const join = (r, room, o) => new Side(o).join(r, room);
let n = 0;
async function test(name, f) { try { await f(); n++; console.log('  ok   ' + name); } catch (e) { console.log('  FAIL ' + name + ': ' + e.message); process.exitCode = 1; } }

await test('a host and a guest meet, and messages pass both ways unchanged', async () => {
    const r = room(), h = await join('host', r); assert.deepEqual(await h.next(), { t: 'ok' });
    const g = await join('guest', r); assert.deepEqual(await g.next(), { t: 'peer' }); assert.deepEqual(await h.next(), { t: 'peer' });
    const big = randomBytes(300_000); h.ws.send(big); assert.deepEqual(Buffer.from(await g.next()), big);
    g.ws.send(new Uint8Array([1, 2, 3])); assert.deepEqual([...await h.next()], [1, 2, 3]);
    g.ws.close(); assert.deepEqual(await h.next(), { t: 'gone' }); h.ws.close();
});
await test('a room nobody opened can not be joined', async () => {
    const g = await join('guest', room()); assert.deepEqual(await g.next(), { t: 'no', why: 'none' }); assert.equal(await g.next(), 'closed');
});
await test('a second guest and a second host are refused, the first pair is not disturbed', async () => {
    const r = room(), h = await join('host', r); await h.next(); const g = await join('guest', r); await g.next(); await h.next();
    const g2 = await join('guest', r); assert.deepEqual(await g2.next(), { t: 'no', why: 'taken' });
    const h2 = await join('host', r); assert.deepEqual(await h2.next(), { t: 'no', why: 'taken' });
    h.ws.send(new Uint8Array([9])); assert.deepEqual([...await g.next()], [9]); h.ws.close();
    assert.deepEqual(await g.next(), { t: 'gone' });
});
await test('dropping a guest lets another one in; a locked room stays closed even after the guest has gone', async () => {
    const r = room(), h = await join('host', r); await h.next(); const g = await join('guest', r); await g.next(); await h.next();
    h.ws.send('{"t":"drop"}'); assert.deepEqual(await g.next(), { t: 'drop' }); await sleep(100);
    const g2 = await join('guest', r); assert.deepEqual(await g2.next(), { t: 'peer' }); assert.deepEqual(await h.next(), { t: 'peer' });
    h.ws.send('{"t":"lock"}'); await sleep(100); g2.ws.close(); assert.deepEqual(await h.next(), { t: 'gone' });
    const g3 = await join('guest', r); assert.deepEqual(await g3.next(), { t: 'no', why: 'taken' }); h.ws.close();
});
await test('only a random 32-byte name is a room', async () => {
    for (const bad of ['a', '../../etc', 'x'.repeat(44), 'é'.repeat(43)]) { const h = await join('host', bad); assert.deepEqual(await h.next(), { t: 'no', why: 'hello' }, bad); }
});
await test('a guest can not send large messages', async () => {
    const r = room(), h = await join('host', r); await h.next(); const g = await join('guest', r); await g.next(); await h.next();
    g.ws.send(new Uint8Array(40_000)); assert.deepEqual(await h.next(), { t: 'gone' }); assert.equal(await g.next(), 'closed'); h.ws.close();
});
await test('a host can not send a lot while nobody is there, and large pictures pass once somebody is', async () => {
    const a = await join('host', room()); await a.next(); a.ws.send(new Uint8Array(300_000)); assert.equal(await a.next(), 'closed');
    const r = room(), h = await join('host', r); await h.next(); const g = await join('guest', r); await g.next(); await h.next();
    h.ws.send(new Uint8Array(900_000).fill(5)); const m = await g.next(); assert.equal(m.length, 900_000); assert.ok(m.every(b => b === 5)); h.ws.close();
});
await test('a connection that says nothing useful is closed', async () => {
    const s = new Side(); await s.open; s.ws.send(new Uint8Array([1])); assert.deepEqual(await s.next(), { t: 'no', why: 'hello' });
});
await test('a web page of another site can not connect', async () => {
    const s = new Side({ headers: { origin: 'https://evil.example' } }); await assert.rejects(s.open);
});
await test('a room nobody comes to ends (RELAY_WAIT=4)', async () => {
    const h = await join('host', room()); await h.next(); assert.equal(await h.next(7000), 'closed');
});
await test('one address can not take every connection (RELAY_PER_ADDRESS=14)', async () => {
    await sleep(4500); const all = []; for (let i = 0; i < 14; i++) { const h = await join('host', room()); assert.deepEqual(await h.next(), { t: 'ok' }); all.push(h); }
    const h = await join('host', room()); assert.deepEqual(await h.next(), { t: 'no', why: 'busy' }); all.forEach(x => x.ws.close());
});
console.log(process.exitCode ? 'relay: FAILED' : `relay: ${n} passed`);
process.exit();
