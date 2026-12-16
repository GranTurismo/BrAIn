// The helper's page. It shows pictures of one tab and sends back small requests: "point here", "click here", "type this".
// What is allowed is decided by the BrAIn at the other end, every time; nothing on this page can widen it.
import { Link, secretFrom } from './link.js';

const $ = id => document.getElementById(id);
const page = $('page'), over = $('over'), sheet = $('sheet'), room = $('room'), typing = $('typing'), list = $('list');
const pen = page.getContext('2d', { alpha: false }), glass = over.getContext('2d');
const touch = matchMedia('(pointer:coarse)').matches;

let link = null, name = '', live = false, control = false, can = true, asked = false, paused = null, hidden = [], rings = [];

// ---------------------------------------------------------------- coming in

const secret = secretFrom(location.hash.slice(1));
function step(which) { for (const s of document.querySelectorAll('[data-step]')) s.hidden = s.dataset.step !== which; }
function finish(title, text) {
    live = false;
    room.hidden = true; $('door').hidden = false;
    $('overTitle').textContent = title; $('overText').textContent = text;
    step('over');
    document.title = title + ' · BrAIn';
}
const ENDS = {
    none: ['This link no longer works', 'Links work for ten minutes, and only once. Ask them to make a new one.'],
    taken: ['This link has been used', 'A link lets one person in. If that wasn\'t you, tell the person who sent it, and ask for a new one.'],
    busy: ['The help service is full', 'Try the link again in a minute.'],
    drop: ['That didn\'t work', 'Open the link again and enter your name within a few seconds.'],
    no: ['They didn\'t let you in', 'If that was a mistake, ask them for a new link.'],
    time: ['The help session is over', 'It reached the longest time it can last. They can make a new link to go on.'],
    over: ['The help session is over', 'You can close this page.'],
    gone: ['The help session is over', 'Their BrAIn closed, or lost its connection.'],
    lost: ['The connection was lost', 'Check your internet connection, then ask them for a new link.'],
    broken: ['The connection was ended', 'Something on the way disturbed it, so this page stopped. Ask them for a new link.'],
};
const end = why => finish(...(ENDS[why] || ENDS.over));

if (!secret) finish('This link isn\'t complete', 'Ask the person who sent it to copy it again, with everything after the #.');
else if (!window.crypto?.subtle || !window.createImageBitmap) finish('This browser is too old', 'Open the link in an up-to-date browser.');
else if (!touch) $('name').focus();

$('join').addEventListener('submit', e => {
    e.preventDefault();
    name = $('name').value.trim();
    if (!name || link) return;
    step('wait');
    const ws = new URL('ws', location.href.split('#')[0]);
    ws.protocol = ws.protocol === 'http:' ? 'ws:' : 'wss:';
    link = new Link(ws.href, secret, {
        code(digits) { $('code').textContent = digits.slice(0, 2) + ' ' + digits.slice(2); say({ t: 'hi', n: name }); },
        message: receive,
        end(why) { if ($('overTitle').textContent === '' || live) end(why); },
    });
    link.open().catch(() => link.end('lost'));
    setTimeout(() => { if (!/\d/.test($('code').textContent)) link.end('lost'); }, 20_000);
});
const say = m => link && link.say(m);

// ---------------------------------------------------------------- what arrives

let drawing = Promise.resolve();
function receive(bytes) {
    if (bytes[0] === 1) { drawing = drawing.then(() => draw(bytes)).catch(() => { }); return; }
    const m = JSON.parse(new TextDecoder().decode(bytes.subarray(1)));
    switch (m.t) {
        case 'in':
            live = true;
            history.replaceState(null, '', location.pathname);      // the link has done its work: don't leave it in the history
            $('door').hidden = true; room.hidden = false;
            paint(); fit();
            break;
        case 'page': $('site').textContent = m.site; can = m.can; pause(null); paint(); break;
        case 'pause': pause(m.why); break;
        case 'mode':
            control = m.c; asked = false; closeList();
            if (control) { note('You can click, type and scroll now. Paying, deleting and sending stay with them.'); focusTyping(); }
            else if (m.why === 'site') note('They moved to another site. Ask again if they want you to go on there.');
            else if (m.why === 'money') note('On bank and payment pages you can only point.');
            else note('You can look and point.');
            paint();
            break;
        case 'pick': openList(m); break;
        case 'say': note(SAYS[m.k] ? SAYS[m.k](m.label) : 'That didn\'t work. Try again.'); break;
        case 'end': link.over = true; try { link.ws.close(); } catch { } end(m.why); break;
    }
}
const SAYS = {
    hidden: () => 'That field is private. They fill it in themselves.',
    person: l => `Only they can press “${l}”. It's outlined on their screen.`,
    file: () => 'Only they can choose a file from their computer.',
    save: () => 'Downloads are off while you\'re in control.',
    app: () => 'That opens another app on their computer, so only they can press it.',
    own: () => 'That belongs to their browser, not to the page.',
    busy: () => 'They\'re using the page themselves. Wait a moment.',
    look: () => 'You can look and point. Ask to click and type first.',
    site: () => 'They moved to another site. Ask again to go on there.',
    money: () => 'On bank and payment pages you can only point.',
    nofield: () => 'Click a text field first.',
    key: () => 'That key isn\'t passed on.',
    changed: () => 'The page changed just then, so nothing was pressed. Look again.',
    zoom: () => 'They zoomed in with two fingers. Wait until they zoom out.',
    slow: () => 'Their page didn\'t answer. Try again.',
};
const PAUSES = {
    tab: 'They\'re looking at another tab. You\'ll see this one again when they come back.',
    page: 'They\'re on a page that isn\'t shared. You\'ll see the next website they open.',
    zoom: 'They zoomed in with two fingers. The picture comes back when they zoom out.',
};
function pause(why) { paused = why; $('pause').hidden = !why; $('pause').textContent = why ? PAUSES[why] || 'Paused' : ''; if (why) closeList(); }

async function draw(b) {
    const head = new DataView(b.buffer, b.byteOffset).getInt32(1);
    const f = JSON.parse(new TextDecoder().decode(b.subarray(5, 5 + head)));
    let at = 5 + head;
    const parts = f.r.map(([x, y, w, h, n]) => { const d = b.subarray(at, at + n); at += n; return [x, y, createImageBitmap(new Blob([d], { type: 'image/jpeg' }))]; });
    const done = await Promise.all(parts.map(async ([x, y, p]) => [x, y, await p]));
    if (page.width !== f.w || page.height !== f.h) { page.width = over.width = f.w; page.height = over.height = f.h; fit(); }
    for (const [x, y, image] of done) { pen.drawImage(image, x, y); image.close(); }
    hidden = f.m;
    cover();
    if (paused) pause(null);
    say({ t: 'ack', s: f.s });
}

// Private fields arrive as blank boxes. Say what they are.
function cover() {
    glass.clearRect(0, 0, over.width, over.height);
    const k = over.width / (over.clientWidth || over.width);
    for (const [x, y, w, h] of hidden) {
        glass.fillStyle = '#2a2e33'; glass.fillRect(x, y, w, h);
        if (w < 30 * k || h < 14 * k) continue;
        const s = Math.min(13 * k, h * .5), cx = x + Math.min(w / 2, 16 * k), cy = y + h / 2;
        glass.strokeStyle = glass.fillStyle = '#b9c2c9'; glass.lineWidth = s / 8;
        glass.strokeRect(cx - s * .34, cy - s * .02, s * .68, s * .44);
        glass.beginPath(); glass.arc(cx, cy - s * .04, s * .22, Math.PI, 0); glass.stroke();
        glass.font = `500 ${s}px system-ui,sans-serif`; glass.textBaseline = 'middle';
        if (glass.measureText('Private').width < x + w - cx - s * 1.2) glass.fillText('Private', cx + s * .75, cy + s * .08);
    }
    for (const r of rings) {
        const t = (performance.now() - r.at) / 600;
        glass.strokeStyle = `rgba(18,165,148,${Math.max(0, 1 - t)})`; glass.lineWidth = 3 * k;
        glass.beginPath(); glass.arc(r.x * over.width, r.y * over.height, (6 + 26 * Math.min(1, t)) * k, 0, 7); glass.stroke();
    }
}
function ring(x, y) {
    rings.push({ x, y, at: performance.now() });
    const tick = () => { rings = rings.filter(r => performance.now() - r.at < 600); cover(); if (rings.length) requestAnimationFrame(tick); };
    if (rings.length === 1) requestAnimationFrame(tick);
}

function fit() {
    const s = getComputedStyle($('stage')), W = $('stage').clientWidth - 2 * parseFloat(s.paddingLeft), H = $('stage').clientHeight - 2 * parseFloat(s.paddingTop);
    const k = Math.min(W / page.width, H / page.height);
    sheet.style.width = Math.floor(page.width * k) + 'px'; sheet.style.height = Math.floor(page.height * k) + 'px';
    cover();
}
new ResizeObserver(fit).observe($('stage'));

function paint() {
    room.classList.toggle('control', control);
    $('state').textContent = control ? 'You can click and type' : 'You can point';
    const ask = $('ask');
    ask.hidden = control; ask.disabled = asked || !can;
    ask.textContent = asked ? 'Waiting for their answer…' : 'Ask to click and type';
    ask.title = can ? '' : 'Not on bank and payment pages';
    $('back').hidden = !control; $('keys').hidden = !control || !touch;
}
let noteT = 0;
function note(text) { const n = $('note'); n.textContent = text; n.classList.add('on'); clearTimeout(noteT); noteT = setTimeout(() => n.classList.remove('on'), 4200); }

// ---------------------------------------------------------------- buttons

$('ask').addEventListener('click', () => { asked = true; say({ t: 'ask' }); paint(); setTimeout(() => { if (asked) { asked = false; paint(); } }, 45_000); });
$('back').addEventListener('click', () => { say({ t: 'back' }); focusTyping(); });
$('keys').addEventListener('click', () => typing.focus());
$('leave').addEventListener('click', async () => { await say({ t: 'bye' }); link.over = true; setTimeout(() => { try { link.ws.close(); } catch { } }, 200); end('over'); });

// ---------------------------------------------------------------- pointing, clicking, scrolling

const where = e => { const r = over.getBoundingClientRect(); return { x: Math.min(1, Math.max(0, (e.clientX - r.left) / r.width)), y: Math.min(1, Math.max(0, (e.clientY - r.top) / r.height)) }; };
let pointAt = 0, pointT = 0, last = null;
function point(p) {                                                  // twenty times a second is plenty for a pointer
    last = p;
    if (pointT) return;
    pointT = setTimeout(() => { pointT = 0; pointAt = performance.now(); say({ t: 'pt', ...last }); }, Math.max(0, 50 - (performance.now() - pointAt)));
}
let down = null, scrolling = { dx: 0, dy: 0, t: 0 };
function scroll(p, dx, dy) {
    scrolling.dx += dx; scrolling.dy += dy; scrolling.p = p;
    if (!scrolling.t) scrolling.t = setTimeout(() => { say({ t: 'wheel', ...scrolling.p, dx: Math.round(scrolling.dx), dy: Math.round(scrolling.dy) }); scrolling = { dx: 0, dy: 0, t: 0 }; }, 45);
}
const scale = () => page.width / (over.clientWidth || page.width);
over.addEventListener('pointerdown', e => { if (!e.isPrimary) { down = null; return; } closeList(); down = { ...where(e), cx: e.clientX, cy: e.clientY, lx: e.clientX, ly: e.clientY, moved: false }; });
over.addEventListener('pointermove', e => {
    if (!live || !e.isPrimary) return;
    if (e.pointerType === 'touch' && down) {
        if (!down.moved && Math.hypot(e.clientX - down.cx, e.clientY - down.cy) < 9) return;
        down.moved = true;
        if (control) { scroll(where(e), (down.lx - e.clientX) * scale(), (down.ly - e.clientY) * scale()); down.lx = e.clientX; down.ly = e.clientY; return; }
    }
    point(where(e));
});
over.addEventListener('pointerleave', e => { if (live && e.pointerType !== 'touch') { clearTimeout(pointT); pointT = 0; say({ t: 'pt', x: -1, y: -1 }); } });
over.addEventListener('pointercancel', () => { down = null; });
over.addEventListener('click', e => {
    if (!live || paused || !down || down.moved) return;
    const p = where(e);
    if (!control) { ring(p.x, p.y); say({ t: 'look', ...p }); return; }
    ring(p.x, p.y);
    if (e.detail !== 2) say({ t: 'click', ...p, n: 1 });
    if (!touch) focusTyping();
});
over.addEventListener('dblclick', e => { if (live && control && !paused) say({ t: 'click', ...where(e), n: 2 }); });
over.addEventListener('contextmenu', e => { if (control) e.preventDefault(); });
over.addEventListener('wheel', e => {
    if (!live || e.ctrlKey) return;                                  // ctrl + wheel zooms this page, as everywhere
    e.preventDefault();
    if (!control) return;
    const unit = e.deltaMode === 1 ? 18 : e.deltaMode === 2 ? 500 : 1;
    scroll(where(e), e.deltaX * unit, e.deltaY * unit);
}, { passive: false });

// ---------------------------------------------------------------- typing
// A hidden text box takes the keys, so every keyboard layout, dead key and on-screen keyboard works. It always holds a little text:
// some phones report Backspace only as text disappearing.

const REST = '​​';
const KEYS = new Set(['Enter', 'Tab', 'Escape', 'Backspace', 'Delete', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Home', 'End', 'PageUp', 'PageDown']);
let composing = false, buffer = '', bufferT = 0;
function rest() { typing.value = REST; typing.setSelectionRange(REST.length, REST.length); }
function focusTyping() { if (!control) return; if (!touch) typing.focus({ preventScroll: true }); rest(); }
function send() { clearTimeout(bufferT); bufferT = 0; if (buffer) { say({ t: 'text', s: buffer }); buffer = ''; } }
function type(text) { for (let i = 0; i < text.length; i += 1500) { buffer += text.slice(i, i + 1500); if (buffer.length >= 1500) send(); } if (buffer && !bufferT) bufferT = setTimeout(send, 40); }
typing.addEventListener('keydown', e => {
    if (!live || !control || composing || e.isComposing) return;
    if (e.ctrlKey || e.metaKey || (e.altKey && KEYS.has(e.key))) return; // shortcuts stay here; paste arrives below as text
    if (!KEYS.has(e.key)) return;
    e.preventDefault();
    if (e.key === 'Escape' && !list.hidden) { closeList(); return; }
    send();
    say({ t: 'key', k: e.key, shift: e.shiftKey });
});
function collect() {
    const v = typing.value;
    if (v.length < REST.length) { send(); say({ t: 'key', k: 'Backspace' }); }
    else { const t = v.replaceAll('​', ''); if (t) type(t); }
    rest();
}
typing.addEventListener('compositionstart', () => { composing = true; });
typing.addEventListener('compositionend', () => { composing = false; if (live && control) collect(); });
typing.addEventListener('input', () => { if (live && control && !composing) collect(); });
typing.addEventListener('paste', e => { e.preventDefault(); const t = e.clipboardData?.getData('text/plain'); if (live && control && t) type(t.slice(0, 6000)); });

// ---------------------------------------------------------------- choosing from a list on their page

function openList(m) {
    list.replaceChildren(...m.o.map(([text, off], i) => {
        const b = document.createElement('button');
        b.textContent = text || ' '; b.disabled = !!off; b.setAttribute('role', 'option'); b.setAttribute('aria-selected', String(i === m.s));
        b.addEventListener('click', () => { closeList(); say({ t: 'pick', i }); focusTyping(); });
        return b;
    }));
    list.hidden = false;
    const W = sheet.clientWidth, H = sheet.clientHeight, [x, y, w, h] = m.b, below = (y + h) * H + 4;
    list.style.minWidth = Math.max(160, w * W) + 'px';
    list.style.left = Math.max(0, Math.min(x * W, W - list.offsetWidth)) + 'px';
    list.style.top = (below + list.offsetHeight > H && y * H - 4 - list.offsetHeight > 0 ? y * H - 4 - list.offsetHeight : Math.min(below, Math.max(0, H - list.offsetHeight))) + 'px';
    list.querySelector('[aria-selected=true]')?.scrollIntoView({ block: 'nearest' });
}
function closeList() { list.hidden = true; }
