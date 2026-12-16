/* "Get help": what BrAIn needs to know about the page while someone else is looking at it (see BrowserController.Help.cs).
 * Runs in its own script world, where the page's scripts can't see or change it: it decides what a helper must not see and must not press.
 * An action names the document the helper was looking at (d) and does nothing in any other.
 * Every function answers with a JSON string. Coordinates are CSS pixels of the visible page. */
(function () {
    if (window.__bh) return;
    var doc = Math.random().toString(36).slice(2);          // which document answered: two looks at one page must be at the same one
    var once = new WeakSet();                               // fields that have been a password field (the "show password" eye turns them into text)
    // Names are compared in plain words ("smsCode", "otp_code" and "cc-num" become "sms code", "otp code", "cc num"), see said().
    var WORDS = /pass ?(word|wd|phrase|code)|\bpass\b|\bp(wd|swd|sw)\b|pwd|secret|token|\b(otp|totp|pins?|m?tan|mfa|2 ?fa|ssn|iban|bic|swift|blz|acct)\b|one ?time|social ?security|pin ?code|(account|routing|acct|konto) ?(num|no\b|nr)|konto|sort ?code|seed ?(phrase|words)|mnemonic|private ?key|recovery ?(code|phrase|key)|security ?(code|number|answer)|(verif|confirm|auth|access|login|sms|backup)\w* ?code|\d ?-? ?digit|\bdigit ?\d|პაროლ|პინ|ანგარიშ|парол|\bпин|сч[её]т|kennwort|passwort|contrase[ñn]a|\bclave\b|cuenta|mot de passe|senha|has[łl]o|[şs]ifre|wachtwoord|l[öo]senord|salasana|jelsz|heslo|parola|κωδικ|密码|密碼|验证码|驗證碼|暗証|認証|パスワード|비밀번호|인증번호/;
    var CARD = /(credit|debit|bank|payment|gift) ?card|\bcard ?(num|no\b|nr|holder|exp|code|sec)|\bcc ?(n|num|number|no|name|exp|month|year)\b|\bccn\b|\bcv[vcn] ?2?\b|\bcsc\b|\bexp(iry|iration)\b|\bmm ?\/? ?yy|kreditkarte|kartennummer|carte (bancaire|bleue)|num[ée]ro de carte|tarjeta|номер карт|ბარათ/;
    var CODE = /\bcode\b|код|კოდ/, NOTCODE = /zip|post|promo|coupon|discount|country|area|dial|\bqr\b|source|product|\bitem\b|language|\bsku\b|referral|საფოსტო|პრომო|почт|промо|страны|кодиров/;
    // short numbers that are nobody's secret
    var NUMBER = /zip|post|plz|qty|quant|year|month|\bday|date|amount|price|\bsum\b|guest|people|adult|child|\bage\b|time|hour|minute|page|size|width|height|search|city|state|country|house|flat|apart|room|percent|count|phone|mobile|ინდექს|წელ|თვე|დღე|რაოდენ|თანხ|ტელეფ|\bгод|месяц|день|сумма|индекс|кол-во|колич|телефон|jahr|monat|menge|betrag|telefon|año|teléfono/;
    var TEXTS = /^(button|submit|reset|checkbox|radio|file|image|range|color|hidden)$/i;

    function attr(el, n) { return (el.getAttribute && el.getAttribute(n)) || ''; }
    function tag(el) { return String(el.tagName || '').toLowerCase(); }
    function typeOf(el) { return String(el.type || '').toLowerCase(); }
    function labels(el) {
        var t = '';
        try { for (var i = 0; el.labels && i < el.labels.length && i < 3; i++) t += ' ' + el.labels[i].textContent.slice(0, 80); } catch (e) { }
        return t;
    }
    function editable(el) { var t = tag(el); return !!el.isContentEditable || t === 'textarea' || (t === 'input' && !TEXTS.test(el.type || 'text')); }

    function plain(t) { return t.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/([a-z])(\d)/gi, '$1 $2').replace(/[_\-.:\[\]\s]+/g, ' ').toLowerCase(); }
    function byIds(el, n) {
        return attr(el, n).split(/\s+/).map(function (id) { var o = id && el.getRootNode().getElementById && el.getRootNode().getElementById(id); return o ? o.textContent.slice(0, 120) : ''; }).join(' ');
    }
    // The words next to a field that has no label of its own ("Enter the code" in a line above it).
    function near(el) {
        for (var p = el.parentElement, i = 0; p && i < 3; i++, p = p.parentElement) {
            if (p.querySelectorAll('input:not([type=hidden]),textarea,select').length > 1) return '';
            var t = (p.textContent || '').trim();
            if (t) return t.length <= 160 ? ' ' + t : '';
        }
        return '';
    }
    // Everything the page calls a field by.
    function said(el) {
        var own = [el.name, el.id, attr(el, 'placeholder'), attr(el, 'aria-label'), attr(el, 'title'), attr(el, 'data-testid'), attr(el, 'class').slice(0, 120), byIds(el, 'aria-labelledby')].join(' ') + labels(el);
        var hasLabel = !!(el.labels && el.labels.length), p = plain(own);
        return hasLabel || typeOf(el) === 'email' || /mail|phone|user|name|search|address/.test(p) ? p : p + plain(near(el));
    }

    // A field whose contents are nobody else's business. When in doubt: yes.
    function secret(el) {
        var t = tag(el);
        if (t === 'input' && typeOf(el) === 'password') { once.add(el); return true; }
        if (once.has(el)) return true;
        if (t === 'input' && TEXTS.test(el.type || 'text')) return false;
        if (/(^|\s)(cc-|one-time-code|current-password|new-password)/.test(attr(el, 'autocomplete').toLowerCase())) return true;
        try { var s = getComputedStyle(el); if (s.webkitTextSecurity && s.webkitTextSecurity !== 'none') return true; } catch (e) { }
        var w = said(el);
        if (WORDS.test(w) || CARD.test(w) || (CODE.test(w) && !NOTCODE.test(w))) return true;
        if (t !== 'input') return false;
        if (/\bsms\b|смс|სმს/.test(w)) return true;
        // one box per digit, or a short number the page doesn't explain: that is what codes look like
        var most = el.maxLength, digits = attr(el, 'inputmode').toLowerCase() === 'numeric';
        return most === 1 || ((digits || (most >= 3 && most <= 8)) && !NUMBER.test(w));
    }
    function cardField(el) { return /(^|\s)cc-/.test(attr(el, 'autocomplete').toLowerCase()) || CARD.test(said(el)); }

    // ---------------- what must not be seen ----------------

    // Shadow roots. An open one can be looked into; on macOS a closed one too, as this script's world is allowed to (the mode leaves out the
    // engine's own, inside of fields and videos).
    function inside(el) { var r = el.shadowRoot; return r && (r.mode === 'open' || r.mode === 'closed') ? r : null; }

    // Whether an element keeps what it shows to itself, so that nobody here can tell what that is. A custom element can be asked, once (it is
    // asked after it has been set up, when those that need the answer themselves have it already: then the question fails, which counts as yes).
    // A plain one gives itself away by being taller than nothing inside it explains.
    var asked = new WeakMap(), HOSTS = /^(div|section|span|article|aside|main|nav|header|footer|p|blockquote|h[1-6])$/;
    function closed(el, t) {
        if (t.indexOf('-') > 0) {
            if (!el.firstChild) return true;
            if (!asked.has(el) && el.matches(':defined')) { var c = true; try { c = !!el.attachInternals().shadowRoot; } catch (e) { } asked.set(el, c); }
            return asked.get(el) === true;
        }
        if (el.firstChild || !HOSTS.test(t) || el.offsetWidth < 60 || el.offsetHeight < 16) return false;
        var was = asked.get(el), now = performance.now();
        if (was && (was.yes || now - was.at < 700)) return was.yes;
        var yes = taller(el);
        asked.set(el, { yes: yes, at: now });
        return yes;
    }
    function taller(el) {
        if (el.isContentEditable || !el.computedStyleMap || !el.parentElement) return false;
        var s = getComputedStyle(el), m = el.computedStyleMap(), up_ = getComputedStyle(el.parentElement).display;
        function said(n) { try { return String(m.get(n)); } catch (e) { return 'auto'; } }
        if (said('height') !== 'auto' || !/^(auto|0px)$/.test(said('min-height')) || !/^(auto|null|undefined)$/.test(said('aspect-ratio'))) return false;
        if (!/^(block|inline-block|flow-root|flex|grid)$/.test(s.display) || /flex|grid/.test(up_) || /absolute|fixed/.test(s.position) && said('top') !== 'auto' && said('bottom') !== 'auto') return false;
        for (var i = 0; i < 2; i++) if (!/^(none|normal)$/.test(getComputedStyle(el, i ? '::after' : '::before').content)) return false;
        return el.clientHeight - parseFloat(s.paddingTop) - parseFloat(s.paddingBottom) > 8;
    }
    // display: contents: it has no box of its own. If it is found anywhere in the box around it, that one counts.
    function boxless(el) {
        if (getComputedStyle(el).display !== 'contents') return null;
        var p = el.parentElement, r = null, n = el.getRootNode();
        while (p && (r = p.getBoundingClientRect()).width < 2) p = p.parentElement;
        for (var i = 0; p && r && i < 49; i++)
            if (n.elementFromPoint(r.left + r.width * (i % 7 + .5) / 7, r.top + r.height * ((i / 7 | 0) + .5) / 7) === el) return r;
        return null;
    }

    // Every place on the page the helper gets to see as a blank box, looking into open shadow roots and frames of the same site.
    // What can't be looked into (another site's frame, a closed component) is hidden whole: BrAIn can't tell whether a card form is in it,
    // and the address a frame was given says nothing about where it has gone since.
    var cardSeen = false;                                   // the last hidden() met a place to type a payment card
    var roots = [];                                         // the documents and shadow roots the last hidden() looked into
    function hidden(note) {                                 // note: told about each one, also outside of the visible part
        cardSeen = false; roots = [];
        var out = [], W = innerWidth, H = innerHeight;
        function put(r, ox, oy, k, el) {
            var x = ox + r.left * k, y = oy + r.top * k, w = r.width * k, h = r.height * k;
            if (w < 2 || h < 2) return;
            if (note) note(el, x, y, w, h);
            if (x >= W || y >= H || x + w <= 0 || y + h <= 0) return;
            out.push([x, y, w, h]);
        }
        function root(node, ox, oy, k) {
            roots.push(node);
            var all = node.querySelectorAll('*');
            for (var i = 0; i < all.length; i++) {
                var el = all[i], t = el.localName;
                if (t === 'input' || t === 'textarea') {
                    if (secret(el)) put(el.getBoundingClientRect(), ox, oy, k, el);
                    if (!cardSeen && !TEXTS.test(el.type || 'text') && cardField(el) && shown(el)) cardSeen = true;
                }
                else if (t === 'iframe' || t === 'frame' || t === 'object' || t === 'embed') {
                    var r = el.getBoundingClientRect();
                    if (r.width < 2 || r.height < 2) continue;
                    var d = null;
                    try { d = el.contentDocument; } catch (e) { }
                    if (d && d.documentElement) {
                        var s = r.width / (el.offsetWidth || r.width);
                        root(d, ox + (r.left + el.clientLeft * s) * k, oy + (r.top + el.clientTop * s) * k, k * s);
                        continue;
                    }
                    if (t === 'iframe' || t === 'frame' || el.src || el.data) put(r, ox, oy, k, el);
                    if (r.height > 12 && /card|payment input|\bcvc|expir/.test(plain([el.title, el.name, el.id].join(' ')))) cardSeen = true; // a payment company's field in a frame
                }
                else if (inside(el)) {
                    if (el.id === '__brain-chrome-host') own(el.shadowRoot, put);
                    else root(inside(el), ox, oy, k);
                }
                else if (closed(el, t)) {
                    var c = el.getBoundingClientRect(), z = c.width / (el.offsetWidth || c.width) || 1;
                    if (c.width < 2) c = boxless(el) || c;
                    c = { left: c.left, top: c.top, width: Math.max(c.width, el.scrollWidth * z), height: Math.max(c.height, el.scrollHeight * z) }; // what sticks out too
                    if (c.width >= 60 && c.height >= 16) put(c, ox, oy, k, el);
                }
                else if (el.isContentEditable && attr(el, 'contenteditable') && secret(el)) put(el.getBoundingClientRect(), ox, oy, k, el);
            }
        }
        root(document, 0, 0, 1);
        return out;
    }

    // BrAIn's own cards on the page (saved sign-ins, the right-click menu, developer tools) are the person's, not the page's.
    function own(sr, put) {
        // by every element with the id, not the first: a card that closes leaves a fading copy of itself for a moment
        var ids = ['pweye', 'pwfill', 'pwsave', 'pmenu', 'dt', 'dtpin', 'reccard', 'rwview', 'rwbar', 'rwmenu', 'rwres', 'fbar', 'wtfx'];
        sr.querySelectorAll(ids.map(function (id) { return '[id="' + id + '"]'; }).join(',') + ',.brain-exit').forEach(function (el) {
            var s = getComputedStyle(el);
            if (s.display === 'none' || s.visibility === 'hidden') return;
            put(el.getBoundingClientRect(), 0, 0, 1, el);
        });
    }

    // Was the page the same before and after a picture? Each change a script makes to the page is noted at once, before anything else can
    // happen in it, so also one that was taken back. Together with where the private places were, that says: the picture shows the page as
    // it was measured. On macOS and Linux the page's own process makes the picture, right between the two looks, and only such a picture is used.
    var noted = new MutationObserver(function () { touched = true; }), touched = false, first = null;
    function watch(n) {
        noted.disconnect(); touched = false; first = n;
        roots.forEach(function (r) { noted.observe(r, { subtree: true, childList: true, attributes: true, characterData: true }); });
    }
    function same(n) {
        var was = first, quiet = !touched && !noted.takeRecords().length;
        noted.disconnect(); first = null;
        return !!was && quiet && was.length === n.length && n.every(function (q, i) { return q.every(function (v, k) { return Math.abs(v - was[i][k]) <= 1; }); });
    }

    // On Windows the picture comes from what is drawn on the screen, some frames after it was asked for. There the private places are followed
    // meanwhile: in every frame, and once more when it has been drawn. Covered is all of the way each one went, and a little further the
    // faster it went. One that came or went in between wasn't seen all the time: it is covered as far around as anything moved.
    var way = null, painted = new MessageChannel(), pace = new WeakMap();
    painted.port2.onmessage = function () { if (way && way.on) sample(way); };
    function sample(w) {
        var t = performance.now();
        if (w.n && w.cost > 12 && t - w.at < 3 * w.cost) { w.skipped = true; return; } // a huge page: at most a quarter of its time
        if (t - w.at > 120 + 5 * w.cost) w.gap = true;      // the page stood still, or isn't being drawn: nobody knows
        w.at = t; w.n++;
        w.x0 = Math.min(w.x0, scrollX); w.x1 = Math.max(w.x1, scrollX); w.y0 = Math.min(w.y0, scrollY); w.y1 = Math.max(w.y1, scrollY);
        hidden(function (el, x, y, W, H) {
            var o = w.m.get(el);
            if (!o) { w.m.set(el, { n: 1, x: x, y: y, x0: x, y0: y, x1: x + W, y1: y + H, sx: 0, sy: 0 }); return; }
            o.n++; o.sx = Math.max(o.sx, Math.abs(x - o.x)); o.sy = Math.max(o.sy, Math.abs(y - o.y)); o.x = x; o.y = y;
            o.x0 = Math.min(o.x0, x); o.y0 = Math.min(o.y0, y); o.x1 = Math.max(o.x1, x + W); o.y1 = Math.max(o.y1, y + H);
        });
        w.cost = performance.now() - t;
    }
    function follow() {
        if (way) way.on = false;
        var t = performance.now(), w = way = { on: true, at: t, n: 0, cost: 0, gap: false, skipped: false, m: new Map(), x0: 1e9, x1: -1e9, y0: 1e9, y1: -1e9 };
        sample(w);
        (function next() {
            requestAnimationFrame(function () {
                if (!w.on) return;
                if (performance.now() - t > 5000) { w.on = false; return; }
                sample(w); painted.port1.postMessage(0); next();
            });
        })();
    }
    function followed() {
        var w = way, u = [];
        if (!w || !w.on) return null;
        w.cost = Math.min(w.cost, 12); sample(w); w.on = false;
        if (w.gap || w.skipped) return null;
        w.m.forEach(function (o, el) {
            var was = pace.get(el) || [0, 0], whole = o.n === w.n, mx = Math.max(o.sx, was[0] / 2), my = Math.max(o.sy, was[1] / 2);
            pace.set(el, [mx, my]);
            mx = whole ? mx / 2 : 2 * mx + w.x1 - w.x0 + 16; my = whole ? my / 2 : 2 * my + w.y1 - w.y0 + 16;
            var x = o.x0 - mx, y = o.y0 - my, r = o.x1 + mx, b = o.y1 + my;
            if (x < innerWidth && y < innerHeight && r > 0 && b > 0) u.push([x, y, r - x, b - y]);
        });
        return u;
    }

    function shown(el) { var r = el.getBoundingClientRect(); return r.width > 1 && r.height > 1 && getComputedStyle(el).visibility !== 'hidden'; }

    function zoomed() { var v = window.visualViewport; return !!v && v.scale > 1.01; }
    // turn: 1 right before a picture is made, 2 right after it, then s says that nothing changed in between; 3 and 4 the same, and the private
    // places are followed in between: then u is every place to cover (null: not known)
    function look(turn) {
        var u = turn === 4 ? followed() : null, f = active(), n = hidden(), s = (turn === 2 || turn === 4) && same(n);
        if (turn === 1 || turn === 3) watch(n);
        if (turn === 3) follow();
        return {
            d: doc, w: innerWidth, h: innerHeight, p: zoomed(), n: n, u: u, s: s, ti: document.title.slice(0, 200), card: cardSeen,
            ed: !!f && editable(f), se: !!f && editable(f) && secret(f),
        };
    }

    // ---------------- what is at a point ----------------

    function active() {
        var el = document.activeElement;
        for (var i = 0; el && i < 200; i++) {
            var in_ = null;
            try { in_ = inside(el) ? inside(el).activeElement : (el.localName === 'iframe' && el.contentDocument ? el.contentDocument.activeElement : null); } catch (e) { }
            if (!in_) break;
            el = in_;
        }
        return el && el !== el.ownerDocument.body && el !== el.ownerDocument.documentElement ? el : null;
    }
    function at(x, y) {
        var from = document, el = null;
        for (var i = 0; i < 200; i++) {
            var hit = from.elementFromPoint(x, y);
            if (!hit || hit === el) break;
            el = hit;
            var d = null;
            try { d = el.localName === 'iframe' ? el.contentDocument : null; } catch (e) { }
            if (d) { var r = el.getBoundingClientRect(), s = r.width / (el.offsetWidth || r.width); x = (x - r.left) / s - el.clientLeft; y = (y - r.top) / s - el.clientTop; from = d; }
            else if (inside(el) && el.id !== '__brain-chrome-host') from = inside(el);
            else break;
        }
        return el;
    }
    function within(boxes, x, y) { return boxes.some(function (r) { return x >= r[0] - 2 && y >= r[1] - 2 && x <= r[0] + r[2] + 2 && y <= r[1] + r[3] + 2; }); }

    function up(el, sel) { // closest(), also out of shadow roots
        while (el) {
            var c = el.closest && el.closest(sel);
            if (c) return c;
            var r = el.getRootNode && el.getRootNode();
            el = r && r.host;
        }
        return null;
    }
    function parentOf(el) { return el.assignedSlot || el.parentElement || (el.getRootNode && el.getRootNode().host) || null; }

    // The text an element shows, as it is put together on the screen: through shadow roots and what is slotted into them.
    function textOf(el) {
        var out = '', n = 0;
        (function walk(x) {
            if (out.length > 260 || n++ > 400) return;
            if (x.nodeType === 3) { out += x.data; return; }
            if (x.nodeType !== 1 && x.nodeType !== 11) return;
            var kids = x.childNodes, block = false;
            if (x.nodeType === 1) {
                var t = x.localName, s = getComputedStyle(x);
                if (t === 'script' || t === 'style' || t === 'noscript' || s.display === 'none') return;
                block = !/^inline$|^contents$/.test(s.display);
                var name = attr(x, 'aria-label') || attr(x, 'alt') || (t === 'input' && /^(submit|button|reset)$/.test(typeOf(x)) ? x.value : '');
                if (name) out += ' ' + name + ' ';
                if (t === 'slot' && x.assignedNodes) kids = x.assignedNodes({ flatten: true });
                else if (inside(x) && x.id !== '__brain-chrome-host') {
                    var was = out; walk(inside(x));
                    if (out !== was && out.slice(was.length).trim()) return;
                }
            }
            if (block) out += ' ';
            for (var i = 0; i < kids.length; i++) walk(kids[i]);
            if (block) out += ' ';
        })(el);
        return out;
    }
    function words(el) {
        var t = tag(el), box = t === 'input' && /^(checkbox|radio)$/.test(typeOf(el));
        var s = [byIds(el, 'aria-labelledby'), attr(el, 'aria-label'), textOf(el), attr(el, 'title')].filter(Boolean).join(' ') + labels(el);
        if (box && !/\S/.test(s)) s = near(el);
        return s.replace(/\s+/g, ' ').trim().slice(0, 100);
    }

    // What a button without any words is drawn as, from what the page's own code calls it.
    function drawn(el, btn) {
        var t = [], add = function (x) { t.push(attr(x, 'class'), x.id, attr(x, 'data-icon'), attr(x, 'data-testid'), attr(x, 'name'), attr(x, 'href'), attr(x, 'xlink:href'), attr(x, 'src').slice(0, 300).split(/[?#]/)[0].split('/').pop()); };
        for (var p = el, i = 0; p && i < 6; i++, p = parentOf(p)) { add(p); if (p === btn) break; }
        try { btn.querySelectorAll('svg,use,img,i,span').forEach(function (x, i) { if (i < 8) add(x); }); } catch (e) { }
        t = plain(t.filter(Boolean).join(' '));
        if (/trash|delete|\bbin\b|garbage|remove|\bdel\b/.test(t)) return 'delete';
        if (/send|paper ?plane|submit|publish/.test(t)) return 'send';
        if (/\bpay|\bbuy|checkout|purchase|transfer/.test(t)) return 'pay';
        return /menu|burger|close|dismiss|search|arrow|chevron|caret|next|prev|play|pause|expand|collapse|more|back|home|slid|carousel|zoom|plus|minus|down|left|right|info|help|filter|sort|refresh|reload|mute|volume|fullscreen|toggle|edit|calendar|cart|basket|user|profile|lang|settings|gear|star|heart/.test(t) ? 'ok' : '';
    }

    var CTRL = 'button,input,a,area,summary,label,select,option,[role=button],[role=link],[role=menuitem],[role=menuitemcheckbox],[role=menuitemradio],[role=checkbox],[role=radio],[role=switch],[role=option],[role=tab],[role=treeitem],[onclick],[onmousedown],[onmouseup],[onpointerdown]';

    // What pressing here would do, in the terms Seatbelt.Classify judges an AI agent's clicks by. A press goes to everything around the point,
    // so each of those is named in "all", from the inside out: the button, a row that is itself a button, and plain text that may be one
    // (a page can listen for clicks on anything).
    function facts(el) {
        if (!el) return null;
        var btn = null, hand = null, round = [], p, stopAt = el.ownerDocument.body;
        for (p = el; p && p !== stopAt && p !== el.ownerDocument.documentElement; p = parentOf(p)) {
            var ctl = p.matches(CTRL), h = ctl || getComputedStyle(p).cursor === 'pointer';
            if (ctl && !btn) btn = p;
            if (h) { hand = p; round.push(p); }
        }
        var acts = !!(btn || hand);
        btn = btn || hand || el;
        if (tag(btn) === 'label' && btn.control) btn = btn.control;
        var t = tag(btn), type = attr(btn, 'type').toLowerCase(), form = btn.form || (btn.closest && btn.closest('form')) || null, all = [], blank = false;
        var put = function (n) { if (/[\p{L}\p{N}]/u.test(n) && all.indexOf(n) < 0 && all.length < 10) all.push(n); };
        if (!editable(btn) && !editable(el)) {
            var inner = words(el);
            if (inner.length <= 40) put(inner);
            if (acts) put(words(btn));
            round.forEach(function (x) { if (x !== btn) { var w = words(x); if (w.length <= 60) put(w); } });
            if (acts && !all.length && !/^(select|option)$/.test(t) && !(t === 'input' && !/^(button|submit|image|reset)$/.test(typeOf(btn)))) {
                var b = btn.getBoundingClientRect(), as = drawn(el, btn), goes = up(el, 'a[href]');
                if (as && as !== 'ok') put(as);
                // a picture that links somewhere, or something large (a map, a film), may have no name; a small button without one may do anything
                else if (!as && b.width < 160 && b.height < 160 && !(goes && /^https?:/i.test(goes.href) && !/^#/.test(attr(goes, 'href')))) blank = true;
            }
        }
        var submit = !!form && ((t === 'button' && (type === '' || type === 'submit')) || (t === 'input' && (type === 'submit' || type === 'image')));
        var r = btn.getBoundingClientRect(), a = up(el, 'a[href],area[href]');
        return {
            tag: t, role: attr(btn, 'role') || (acts ? 'button' : ''), type: type, name: all[0] || '', all: all, blank: blank,
            submit: submit, post: !!form && String(form.method).toLowerCase() === 'post', card: !!form && submit && [].some.call(form.querySelectorAll('input'), cardField),
            host: location.hostname, box: [r.left, r.top, r.width, r.height], href: a ? String(a.href) : '', save: !!a && a.hasAttribute('download'),
            el: btn,                                        // stays here: JSON gets nothing of it, see out()
        };
    }
    function out(f) { var o = {}; for (var k in f) if (k !== 'el') o[k] = f[k]; return o; }
    function sign(f) { return JSON.stringify([f.tag, f.type, f.all, f.blank, f.href, f.save, f.submit, f.card]); }

    // Reasons that don't depend on what is pressed.
    function shut() { var h = hidden(); return { no: zoomed() ? 'zoom' : cardSeen ? 'money' : '', h: h }; }
    // Things no helper presses, whatever they are called.
    function never(el, f) {
        var field = up(el, 'input,select,label');
        if (field && tag(field) === 'label') field = field.control;
        if (field && tag(field) === 'input' && typeOf(field) === 'file') return 'file';
        if (f.save) return 'save';
        if (f.href && !/^(https?|javascript|about|blob):/i.test(f.href)) return 'app';
        return field && secret(field) ? 'hidden' : '';
    }

    // ---------------- pressing: asked about, allowed once, and compared again at the moment it happens ----------------
    //
    // BrAIn judges what spot() found outside the page, which takes a moment, and a page can change in a moment. So the yes is for one
    // element with the words it had: go() lets exactly that press through, and guard() stops any other. The second press of a double click
    // is asked about again, as the first may have put something else there. Nothing the page can see happens before the press itself.

    var ask = null, armed = null, last = {}, watched = new WeakSet();
    function wait(f) { ask = { k: Math.random().toString(36).slice(2), b: f.el, s: sign(f), w: f.el.ownerDocument.defaultView }; return ask.k; }

    function spot(x, y, d) {
        ask = null;
        if (d !== doc) return { no: 'changed' };            // the helper was looking at another page when they clicked
        var sh = shut(), el = at(x, y);
        if (sh.no) return { no: sh.no };
        if (!el) return { no: 'none' };
        if (el.id === '__brain-chrome-host') return { no: 'own' };
        if (within(sh.h, x, y) || /^(iframe|frame|object|embed)$/.test(el.localName)) return { no: 'hidden' };
        var f = facts(el), no = never(el, f), field = up(el, 'select,label');
        if (no) return { no: no };
        if (field && tag(field) === 'label') field = field.control;
        if (field && tag(field) === 'select' && !field.disabled) return { pick: options(field), f: out(f) };
        return { f: out(f), k: wait(f) };
    }
    function go(k) {
        if (!ask || ask.k !== k) return { no: 'changed' };
        armed = { k: k, b: ask.b, s: ask.s, at: Date.now(), began: false, bad: false };
        ask = null;
        [window, armed.b.ownerDocument.defaultView].forEach(function (w) {
            if (watched.has(w)) return;
            watched.add(w);
            ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click'].forEach(function (n) { w.addEventListener(n, guard, true); });
        });
        return { ok: 1 };
    }
    function over(g, how) { if (armed === g) { armed = null; last = { k: g.k, s: how }; } }
    function guard(e) {
        var g = armed;
        if (!g || !e.isTrusted || e.button > 0) return;
        if (Date.now() - g.at > 8000) { over(g, 'done'); return; }   // it never came; this is somebody else's press
        var el = (e.composedPath && e.composedPath()[0]) || e.target;
        if (el && el.nodeType !== 1) el = el.parentElement || document.documentElement;
        if (!g.began && !g.bad) {                                     // the press: the same element, still saying the same
            var f = facts(el);
            g.bad = /up$|click/.test(e.type) || f.el !== g.b || sign(f) !== g.s;
            if (!g.bad) { g.began = true; here(f.el, el); }
        }
        else if (!g.bad && /^(mouseup|click)$/.test(e.type) && facts(el).el !== g.b) g.bad = true; // something else came under it meanwhile
        if (g.bad) { e.preventDefault(); e.stopImmediatePropagation(); }
        if (e.type === 'click') over(g, !g.bad ? 'done' : g.began ? 'half' : 'changed');
        else if (e.type === 'mouseup') setTimeout(function () { over(g, g.began ? 'half' : 'changed'); }, 0); // after the click, if one follows
    }
    function tell(k) { return { s: armed && armed.k === k ? 'wait' : last.k === k ? last.s : 'done' }; }
    function off(k) { if (armed && armed.k === k) over(armed, 'done'); return {}; }

    // The helper has one tab: a link or form that would open another opens here instead (the page's own setting is put back right after).
    function here(btn, el) {
        var base = btn.ownerDocument.querySelector('base[target]');
        [up(el, 'a,area'), btn.form || null, btn.hasAttribute('formtarget') ? btn : null].forEach(function (x) {
            if (!x) return;
            var n = x === btn && btn.form ? 'formtarget' : 'target', had = x.hasAttribute(n), was = attr(x, n);
            if ((!had && !base) || /^_(self|top|parent)$/i.test(was)) return;
            x.setAttribute(n, '_self');
            setTimeout(function () { if (attr(x, n) === '_self') { if (had) x.setAttribute(n, was); else x.removeAttribute(n); } }, 900);
        });
    }

    // ---------------- lists ----------------

    var list = null;                                        // the <select> the helper is choosing from: BrAIn shows its options to them
    function options(el) {
        list = el;
        el.focus();
        var o = [];
        for (var i = 0; i < el.options.length && i < 300; i++) o.push([el.options[i].text.trim().slice(0, 80), el.options[i].disabled ? 1 : 0]);
        var r = el.getBoundingClientRect();
        return { o: o, s: el.selectedIndex, b: [r.left, r.top, r.width, r.height] };
    }
    function pick(i, d) {
        var el = list, no = d !== doc ? 'changed' : shut().no; list = null;
        if (no) return { no: no };
        if (!el || !el.isConnected || el.disabled || !el.options[i] || el.options[i].disabled) return false;
        if (el.multiple) el.options[i].selected = !el.options[i].selected; else el.selectedIndex = i;
        el.dispatchEvent(new Event('input', { bubbles: true }));
        el.dispatchEvent(new Event('change', { bubbles: true }));
        return true;
    }

    // ---------------- typing, keys, scrolling ----------------

    function type(text, d) {
        if (d !== doc) return { no: 'changed' };
        var el = active();
        if (!el || !editable(el)) return { no: 'nofield' };
        var no = secret(el) ? 'hidden' : shut().no;
        if (no) return { no: no };
        var od = el.ownerDocument;
        if (!od.execCommand('insertText', false, text) && 'value' in el) {
            var s = el.selectionStart, e = el.selectionEnd;
            if (s == null) el.value += text; else el.setRangeText(text, s, e, 'end');
            el.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: text }));
        }
        return {};
    }

    var CODES = { Enter: 13, Tab: 9, Escape: 27, Backspace: 8, Delete: 46, ArrowUp: 38, ArrowDown: 40, ArrowLeft: 37, ArrowRight: 39, Home: 36, End: 35, PageUp: 33, PageDown: 34 };
    var SEARCH = /search|find|query|\bq\b|lookup|ძებნ|ძიებ|поиск|найти|suche|buscar|recherch|cerca|pesquis/i;

    // What Enter would set off: null when that is nothing but text, "no" when no helper may, otherwise what to judge and the yes to ask for.
    function keyFacts() {
        var el = active(), f;
        ask = null;
        if (!el) return null;
        if (!editable(el)) {
            f = facts(el);
            var no = never(el, f);
            if (no) return { no: no };
        } else {
            if (tag(el) !== 'input') return null;                  // in a text area Enter is sent as a new line, never as "send"
            var b = el.form && el.form.querySelector('button[type=submit],input[type=submit],input[type=image],button:not([type])');
            if (b) f = facts(b);
            else {
                var r = el.getBoundingClientRect();
                var search = typeOf(el) === 'search' || /search|combobox/.test(attr(el, 'role')) || SEARCH.test([el.name, el.id, attr(el, 'placeholder'), attr(el, 'aria-label')].join(' '));
                // a lone box where Enter does whatever the page likes (a chat, for one): the person presses it, unless it is for searching
                if (search) return null;
                f = { tag: 'button', role: 'button', name: 'Send', all: ['Send'], submit: false, box: [r.left, r.top, r.width, r.height], el: el };
            }
        }
        var k = wait(f);
        ask.at = el;
        return { f: out(f), k: k };
    }

    function key(k, shift, yes, d) {
        if (d !== doc) return { no: 'changed' };
        var el = active() || document.body, ed = editable(el), od = el.ownerDocument, win = od.defaultView, many = ed && tag(el) !== 'input';
        if (!(k in CODES)) return { no: 'key' };
        if (ed && secret(el) && k !== 'Tab' && k !== 'Escape') return { no: 'hidden' };
        var shutNow = shut().no, may = ask, still = function () { return !may || (active() === may.at && sign(facts(may.b)) === may.s); };
        if (shutNow) return { no: shutNow };
        if (k === 'Enter' && (yes ? !may || may.k !== yes || !still() : keyFacts() !== null)) return { no: 'changed' };
        ask = null;
        if (k === 'Enter' && many) shift = true;                   // a new line in chats and editors alike; plain Enter would send
        var o = { key: k, code: k, keyCode: CODES[k], which: CODES[k], shiftKey: !!shift, bubbles: true, cancelable: true, composed: true };
        var go = el.dispatchEvent(new win.KeyboardEvent('keydown', o));
        if (go && k === 'Enter') go = el.dispatchEvent(new win.KeyboardEvent('keypress', o));
        if (go) {
            var sel = win.getSelection(), how = shift ? 'extend' : 'move';
            if (k === 'Enter') {
                if (yes && !still()) return { no: 'changed' };     // the page did something else with the key
                if (many) od.execCommand(tag(el) === 'textarea' ? 'insertText' : 'insertLineBreak', false, '\n');
                else if (ed) { if (el.form) el.form.requestSubmit ? el.form.requestSubmit() : el.form.submit(); }
                else if (el !== document.body) el.click();
            }
            else if (k === 'Backspace') { if (ed) od.execCommand('delete'); }
            else if (k === 'Delete') { if (ed) od.execCommand('forwardDelete'); }
            else if (k === 'Tab') step(el, shift ? -1 : 1);
            else if (k === 'Escape') { }
            else if (ed && k.indexOf('Page') < 0) {
                var m = { ArrowLeft: ['left', 'character'], ArrowRight: ['right', 'character'], ArrowUp: ['backward', 'line'], ArrowDown: ['forward', 'line'], Home: ['backward', 'lineboundary'], End: ['forward', 'lineboundary'] }[k];
                sel.modify(how, m[0], m[1]);
            }
            else {
                var v = innerHeight * .88, by = { ArrowUp: -60, ArrowDown: 60, PageUp: -v, PageDown: v, Home: -1e7, End: 1e7 }[k];
                if (by) wheel(innerWidth / 2, innerHeight / 2, 0, by);
            }
        }
        el.dispatchEvent(new win.KeyboardEvent('keyup', o));
        return {};
    }
    function step(from, by) {
        var all = [].filter.call(document.querySelectorAll('a[href],button,input,select,textarea,[tabindex],[contenteditable]'), function (e) {
            if (e.disabled || e.tabIndex < 0 || typeOf(e) === 'hidden') return false;
            var r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden';
        });
        var i = all.indexOf(from), to = all[i < 0 ? (by > 0 ? 0 : all.length - 1) : i + by];
        if (to) to.focus();
    }

    function wheel(x, y, dx, dy, d) {
        if (zoomed() || (d && d !== doc)) return;
        var el = at(x, y) || document.documentElement;
        if (!el.dispatchEvent(new WheelEvent('wheel', { clientX: x, clientY: y, deltaX: dx, deltaY: dy, bubbles: true, cancelable: true, composed: true }))) return; // the page (a map) took it
        for (var n = el; n && n !== document.body && n !== document.documentElement; n = n.parentElement || (n.getRootNode() && n.getRootNode().host)) {
            var s = getComputedStyle(n), can = function (o, size, room, at_, by) { return /(auto|scroll|overlay)/.test(o) && size > room + 1 && (by < 0 ? at_ > 0 : at_ + room < size - 1); };
            if ((dy && can(s.overflowY, n.scrollHeight, n.clientHeight, n.scrollTop, dy)) || (dx && can(s.overflowX, n.scrollWidth, n.clientWidth, n.scrollLeft, dx))) {
                n.scrollBy({ left: dx, top: dy, behavior: 'instant' });
                return;
            }
        }
        var w = el.ownerDocument.defaultView || window, sc = w.document.scrollingElement;
        if (w !== window && sc && sc.scrollHeight <= w.innerHeight) w = window;
        w.scrollBy({ left: dx, top: dy, behavior: 'instant' });
    }

    function json(f) { return function () { try { var r = f.apply(null, arguments); return JSON.stringify(r === undefined ? {} : r); } catch (e) { return JSON.stringify({ err: String(e && e.message || e) }); } }; }
    window.__bh = { look: json(look), spot: json(spot), go: json(go), tell: json(tell), off: json(off), pick: json(pick), type: json(type), key: json(key), keyFacts: json(keyFacts), wheel: json(wheel) };
})();
