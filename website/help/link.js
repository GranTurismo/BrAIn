// The encrypted connection between the helper's page and the BrAIn that asked for help.
// The other half is BrAIn/Browser/Help/HelpCrypto.cs, where the steps are explained; the two must match byte for byte.
// Only what the browser itself provides is used (WebCrypto, WebSocket): no library, nothing loaded from anywhere else.

const ascii = s => new TextEncoder().encode(s);
const join = (...parts) => {
    const all = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
    let at = 0;
    for (const p of parts) { all.set(p, at); at += p.length; }
    return all;
};
const sha256 = async data => new Uint8Array(await crypto.subtle.digest('SHA-256', data));
const b64url = bytes => btoa(String.fromCharCode(...bytes)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');

export function secretFrom(text) {
    if (!/^[A-Za-z0-9_-]{22}$/.test(text || '')) return null;
    const raw = atob(text.replace(/-/g, '+').replace(/_/g, '/') + '==');
    return Uint8Array.from(raw, c => c.charCodeAt(0));
}

async function derive(from, salt, length, ...info) {
    const key = await crypto.subtle.importKey('raw', from, 'HKDF', false, ['deriveBits']);
    return new Uint8Array(await crypto.subtle.deriveBits({ name: 'HKDF', hash: 'SHA-256', salt, info: join(...info) }, key, length * 8));
}

/** Connects, proves it has the link and hands over decrypted messages one by one, in order.
 *  on.code(text)      both sides show these four digits
 *  on.message(bytes)  a decrypted message
 *  on.end(why)        it is over; why is one of: none, taken, busy, gone, drop, broken, lost */
export class Link {
    constructor(url, secret, on) {
        this.url = url; this.secret = secret; this.on = on;
        this.over = false; this.sent = 0n; this.received = 0n;
        this.out = Promise.resolve(); this.in = Promise.resolve(); // WebCrypto answers later: these keep the order
    }

    async open() {
        const none = new Uint8Array(0);
        const room = b64url(await derive(this.secret, none, 32, ascii('brain-help-v1 room')));
        this.auth = await derive(this.secret, none, 32, ascii('brain-help-v1 auth'));
        this.mac = await crypto.subtle.importKey('raw', this.auth, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign', 'verify']);
        this.pair = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
        this.mine = new Uint8Array(await crypto.subtle.exportKey('raw', this.pair.publicKey));
        this.commit = await sha256(join(ascii('brain-help-v1 commit'), this.mine));
        const ws = this.ws = new WebSocket(this.url);
        ws.binaryType = 'arraybuffer';
        ws.onopen = () => ws.send(JSON.stringify({ r: 'guest', room }));
        ws.onclose = () => { this.in = this.in.then(() => this.end('lost')); };
        ws.onmessage = e => { this.in = this.in.then(() => this.receive(e.data)).catch(() => this.end('broken')); };
    }

    async receive(data) {
        if (this.over) return;
        if (typeof data === 'string') {
            const m = JSON.parse(data);
            if (m.t === 'peer') this.ws.send(join([1], this.commit));
            else if (m.t === 'no') this.end(m.why);
            else if (m.t === 'gone' || m.t === 'drop') this.end(m.t);
            return;
        }
        const msg = new Uint8Array(data);
        if (!this.opens) return this.greet(msg);
        if (msg[0] !== 16) return this.end('broken');
        const plain = await crypto.subtle.decrypt({ name: 'AES-GCM', iv: nonce(this.received++) }, this.opens, msg.subarray(1));
        if (!this.over) this.on.message(new Uint8Array(plain));
    }

    async greet(msg) {
        if (msg[0] !== 2 || msg.length !== 98) return this.end('broken');
        const theirs = msg.slice(1, 66);
        if (!await crypto.subtle.verify('HMAC', this.mac, msg.slice(66), join(ascii('host'), this.commit, theirs))) return this.end('broken');
        const proof = new Uint8Array(await crypto.subtle.sign('HMAC', this.mac, join(ascii('guest'), this.commit, theirs, this.mine)));
        const key = await crypto.subtle.importKey('raw', theirs, { name: 'ECDH', namedCurve: 'P-256' }, false, []);
        const shared = new Uint8Array(await crypto.subtle.deriveBits({ name: 'ECDH', public: key }, this.pair.privateKey, 256));
        const keys = await derive(shared, this.auth, 68, ascii('brain-help-v1 keys'), this.mine, theirs);
        this.opens = await crypto.subtle.importKey('raw', keys.slice(0, 32), 'AES-GCM', false, ['decrypt']);
        this.seals = await crypto.subtle.importKey('raw', keys.slice(32, 64), 'AES-GCM', false, ['encrypt']);
        this.ws.send(join([3], this.mine, proof));
        this.on.code(String(new DataView(keys.buffer, keys.byteOffset + 64).getUint32(0) % 10000).padStart(4, '0'));
    }

    /** Sends one JSON message to BrAIn. */
    say(message) {
        this.out = this.out.then(async () => {
            if (this.over || !this.seals) return;
            const iv = nonce(this.sent++);
            const sealed = new Uint8Array(await crypto.subtle.encrypt({ name: 'AES-GCM', iv }, this.seals, ascii(JSON.stringify(message))));
            if (this.ws.readyState === 1) this.ws.send(join([16], sealed));
        });
        return this.out;
    }

    end(why) {
        if (this.over) return;
        this.over = true;
        try { this.ws.close(); } catch { }
        this.on.end(why);
    }
}

function nonce(n) {
    const iv = new Uint8Array(12);
    new DataView(iv.buffer).setBigUint64(4, n);
    return iv;
}
