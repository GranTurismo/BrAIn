/* BrAIn changelog page — search, group filter, version rail. Vanilla JS, no dependencies. */
(() => {
'use strict';
const $ = (s, r = document) => r.querySelector(s);
const $$ = (s, r = document) => [...r.querySelectorAll(s)];
const reduce = matchMedia('(prefers-reduced-motion: reduce)').matches;

/* ---------- page chrome (as on the home page) */
const nav = $('#nav'), prog = $('#progress');
const onScroll = () => {
  nav.classList.toggle('scrolled', scrollY > 20);
  const h = document.documentElement.scrollHeight - innerHeight;
  prog.style.width = (h > 0 ? scrollY / h * 100 : 0) + '%';
};
addEventListener('scroll', onScroll, { passive: true }); onScroll();
$('#burger').addEventListener('click', e => {
  const open = $('#links').classList.toggle('open'); e.currentTarget.setAttribute('aria-expanded', open);
});
const ro = new IntersectionObserver(es => es.forEach(e => { if (e.isIntersecting) { e.target.classList.add('in'); ro.unobserve(e.target); } }), { threshold: .06 });
$$('.rv').forEach(el => ro.observe(el));

/* ---------- releases */
const rels = $$('.rel');
const orig = new Map(rels.map(r => [r, $('.rel-b', r).innerHTML]));
const foldOpen = new Map(rels.map(r => [r, r.open]));
const q = $('#q'), count = $('#count'), none = $('#none');
rels.forEach(r => r.addEventListener('toggle', () => { if (!q.value.trim() && kind === 'all') foldOpen.set(r, r.open); }));
let kind = 'all';

function markText(root, words) {
  if (!words.length) return;
  const re = new RegExp('(' + words.map(w => w.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|') + ')', 'gi');
  const walk = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  const nodes = []; while (walk.nextNode()) nodes.push(walk.currentNode);
  nodes.forEach(n => {
    if (!re.test(n.nodeValue)) return; re.lastIndex = 0;
    const f = document.createDocumentFragment(); let last = 0;
    n.nodeValue.replace(re, (m, _g, i) => { f.append(n.nodeValue.slice(last, i)); const k = document.createElement('mark'); k.textContent = m; f.append(k); last = i + m.length; });
    f.append(n.nodeValue.slice(last)); n.replaceWith(f);
  });
}

function apply() {
  const words = q.value.trim().toLowerCase().split(/\s+/).filter(w => w.length > 1);
  const searching = words.length > 0, filtering = kind !== 'all';
  let hitsTotal = 0, relsShown = 0;
  rels.forEach(r => {
    const body = $('.rel-b', r);
    body.innerHTML = orig.get(r);
    if (!searching && !filtering) { r.hidden = false; if (r.tagName === 'DETAILS') r.open = foldOpen.get(r); return; }
    let hits = 0;
    $$('.grp', body).forEach(g => {
      const k = g.dataset.k;
      if (filtering && k !== kind && k !== 'all') { g.hidden = true; return; }
      if (filtering && k === 'all') { g.hidden = true; return; }       // a release without groups: its plain list is not "added/fixed"
      if (!searching) { hits += $$('li', g).length || 1; return; }
      // keep a list item when it (or one of its sub-items) mentions every word; keep paragraphs the same way
      const leaves = $$('li, p, h4', g);
      let any = 0;
      leaves.forEach(el => {
        const t = el.textContent.toLowerCase(), ok = words.every(w => t.includes(w));
        if (ok) any++; else el.classList.add('miss');
      });
      // a parent item stays visible when one of its children matched
      $$('li', g).forEach(li => { if (li.classList.contains('miss') && li.querySelector('li:not(.miss)')) li.classList.remove('miss'), li.classList.add('ctx'); });
      if (!any) g.hidden = true; else hits += any;
    });
    r.hidden = hits === 0;
    if (!r.hidden) { relsShown++; hitsTotal += hits; if (r.tagName === 'DETAILS') r.open = true; if (searching) markText(body, words); }
  });
  none.hidden = relsShown > 0;
  count.textContent = searching || filtering ? (relsShown ? `${hitsTotal} ${hitsTotal === 1 ? 'change' : 'changes'} in ${relsShown} ${relsShown === 1 ? 'release' : 'releases'}` : '') : '';
  $$('#rail a').forEach(a => { const r = document.getElementById(a.dataset.for); a.classList.toggle('dim', !!r && r.hidden); });
}

let t = 0;
q.addEventListener('input', () => { clearTimeout(t); t = setTimeout(apply, 120); });
q.addEventListener('keydown', e => { if (e.key === 'Escape') { q.value = ''; apply(); q.blur(); } });
addEventListener('keydown', e => {
  if (e.key === '/' && document.activeElement !== q && !/INPUT|TEXTAREA/.test(document.activeElement.tagName)) { e.preventDefault(); q.focus(); }
});
$('#kinds').addEventListener('click', e => {
  const b = e.target.closest('button'); if (!b) return;
  kind = b.dataset.k; $$('#kinds button').forEach(x => x.classList.toggle('on', x === b)); apply();
});
$('#clear').addEventListener('click', () => { q.value = ''; kind = 'all'; $$('#kinds button').forEach(x => x.classList.toggle('on', x.dataset.k === 'all')); apply(); q.focus(); });

/* ---------- rail: the release in view, and opening a folded one you jump to */
const links = new Map($$('#rail a').map(a => [a.dataset.for, a]));
const so = new IntersectionObserver(es => es.forEach(e => {
  if (!e.isIntersecting) return;
  links.forEach(a => a.classList.remove('on'));
  const a = links.get(e.target.id); if (a) { a.classList.add('on'); a.scrollIntoView({ block: 'nearest', behavior: reduce ? 'auto' : 'smooth' }); }
}), { rootMargin: '-30% 0px -65% 0px' });
rels.forEach(r => so.observe(r));
function openHash() {
  const id = decodeURIComponent(location.hash.slice(1)); if (!id) return;
  const r = document.getElementById(id);
  if (r && r.tagName === 'DETAILS') r.open = true;
  if (r) r.classList.add('flash'), setTimeout(() => r.classList.remove('flash'), 1600);
}
addEventListener('hashchange', openHash); openHash();
})();
