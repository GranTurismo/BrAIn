#!/usr/bin/env python3
"""Builds website/changelog.html from the repository's CHANGELOG.md (run it after editing the changelog, e.g. at a release):

    python3 website/tools/changelog.py

Plain Python, no dependencies. The page chrome lives in changelog.template.html next to this file; this script fills in the
version rail and one <article> per release. Only the Markdown the changelog uses is understood: `## version — date`,
`### group`, paragraphs, a paragraph that is only **bold** (a sub-heading), `- ` lists nested by two spaces with wrapped
lines indented, and inline **bold**, *italic*, `code` and [links](url).
"""
import html, os, re, sys
from datetime import date

HERE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(HERE, '..', '..', 'CHANGELOG.md')
TPL = os.path.join(HERE, 'changelog.template.html')
OUT = os.path.join(HERE, '..', 'changelog.html')
REPO = 'https://github.com/GranTurismo/BrAIn'
OPEN = 4            # the newest releases are shown open; older ones fold into a summary row
GROUPS = {'added': 'add', 'changed': 'chg', 'fixed': 'fix', 'security': 'sec', 'known': 'kn', 'notes': 'kn', 'docs': 'kn'}


def esc(s):
    return html.escape(s, quote=True)


def inline(t):
    codes = []
    def keep(m):
        codes.append('<code>' + esc(m.group(1)) + '</code>')
        return f'\x00{len(codes) - 1}\x00'
    s = esc(re.sub(r'`([^`]+)`', keep, t))           # code spans are set aside first, so **`x`** and *`y`* still work
    s = re.sub(r'\[([^\]]+)\]\(([^)\s]+)\)', lambda m: f'<a href="{m.group(2)}" rel="noopener">{m.group(1)}</a>', s)
    s = re.sub(r'\*\*(.+?)\*\*', r'<b>\1</b>', s)
    s = re.sub(r'(?<![\w*])\*(?!\s)([^*]+?)(?<!\s)\*(?![\w*])', r'<i>\1</i>', s)
    return re.sub('\x00(\\d+)\x00', lambda m: codes[int(m.group(1))], s)


def slug(v):
    return 'v' + re.sub(r'[^0-9a-z]+', '-', v.split('/')[0].strip().lower()).strip('-')


def nice_date(d):
    try:
        y, m, dd = (int(x) for x in d.split('-'))
        return date(y, m, dd).strftime('%-d %b %Y')
    except Exception:
        return d


def parse(md):
    """[{v, date, body: [lines]}] in file order (newest first)."""
    rels, cur = [], None
    for line in md.splitlines():
        m = re.match(r'^## (.+?)(?:\s+[—-]\s+(\d{4}-\d{2}-\d{2}))?\s*$', line)
        if m:
            cur = {'v': m.group(1).strip(), 'date': m.group(2) or '', 'body': []}
            rels.append(cur)
        elif cur is not None:
            cur['body'].append(line.rstrip())
    return rels


def render_body(lines):
    """HTML for one release: groups (### …) holding paragraphs and nested lists."""
    groups, g = [], {'name': '', 'blocks': []}
    groups.append(g)
    para, items = [], None        # items: list of (depth, text) for the list being read

    def close_para():
        nonlocal para
        if para:
            text = ' '.join(x.strip() for x in para)
            only_bold = re.fullmatch(r'\*\*(.+?)\*\*:?', text)
            g['blocks'].append(('h4', only_bold.group(1)) if only_bold else ('p', text))
            para = []

    def close_list():
        nonlocal items
        if items:
            g['blocks'].append(('ul', items))
            items = None

    for line in lines:
        if not line.strip():
            close_para(); close_list(); continue
        h = re.match(r'^###\s+(.+)$', line)
        if h:
            close_para(); close_list()
            g = {'name': h.group(1).strip(), 'blocks': []}
            groups.append(g)
            continue
        li = re.match(r'^(\s*)[-*]\s+(.*)$', line)
        if li:
            close_para()
            if items is None: items = []
            items.append([len(li.group(1).expandtabs(2)) // 2, li.group(2).strip()])
            continue
        if items is not None and line.startswith(' '):
            items[-1][1] += ' ' + line.strip()       # a wrapped line of the last item
            continue
        close_list()
        para.append(line)
    close_para(); close_list()

    def ul(items):
        out, depth = [], -1
        for d, text in items:
            d = min(d, depth + 1)
            if d > depth:
                out.append('<ul>' * (d - depth)); depth = d
            else:
                out.append('</li>')
                while depth > d:
                    out.append('</ul></li>'); depth -= 1
            out.append('<li>' + inline(text))
        out.append('</li>')
        while depth > 0:
            out.append('</ul></li>'); depth -= 1
        out.append('</ul>')
        return ''.join(out)

    html_out, kinds = [], set()
    for grp in groups:
        if not grp['blocks']: continue
        inner = []
        for kind, val in grp['blocks']:
            if kind == 'ul': inner.append(ul(val))
            elif kind == 'h4': inner.append('<h4>' + inline(val) + '</h4>')
            elif re.match(r'\*\*Scope:\*\*', val): inner.append('<p class="scope">' + inline(val) + '</p>')
            else: inner.append('<p>' + inline(val) + '</p>')
        key = grp['name'].split()[0].lower() if grp['name'] else ''
        cls = GROUPS.get(key, 'kn' if key else 'add')
        if grp['name']:
            kinds.add(cls)
            html_out.append(f'<section class="grp g-{cls}" data-k="{cls}"><h3><i></i>{esc(grp["name"])}</h3>{"".join(inner)}</section>')
        else:
            html_out.append(f'<section class="grp g-intro" data-k="all">{"".join(inner)}</section>')
    return ''.join(html_out)


def highlights(lines, n=3):
    """Short summary for a folded release: the bold lead-ins of its first list items (or their first words)."""
    out = []
    for line in lines:
        m = re.match(r'^-\s+(.*)$', line)
        if not m: continue
        b = re.match(r'\*\*(.+?)\*\*', m.group(1))
        t = b.group(1) if b else re.sub(r'[`*]', '', m.group(1))
        t = re.sub(r'[`*]', '', t).rstrip('.:— ').strip()
        if len(t) > 60: t = t[:57].rsplit(' ', 1)[0] + '…'
        if t and t not in out: out.append(t)
        if len(out) == n: break
    return ' · '.join(out)


def main():
    rels = parse(open(SRC, encoding='utf-8').read())
    released = [r for r in rels if r['v'].lower() != 'unreleased']
    latest = released[0]['v'] if released else ''
    rail, arts, shown = [], [], 0
    for r in rels:
        unrel = r['v'].lower() == 'unreleased'
        sid = 'next' if unrel else slug(r['v'])
        first_v = r['v'].split('/')[0].strip()
        label = 'Coming next' if unrel else r['v']
        badge = '<span class="rel-badge next">Not released yet</span>' if unrel else ('<span class="rel-badge">Latest</span>' if r['v'] == latest else '')
        when = f'<time datetime="{r["date"]}">{nice_date(r["date"])}</time>' if r['date'] else ''
        gh = '' if unrel else f'<a class="rel-gh" href="{REPO}/releases/tag/v{esc(first_v)}" rel="noopener">Release page ↗</a>'
        body = render_body(r['body'])
        head = (f'<a class="rel-v" href="#{sid}">{esc(label)}</a>{badge}{when}{gh}')
        is_open = unrel or shown < OPEN
        if not unrel: shown += 1
        if is_open:
            arts.append(f'<article class="rel rv" id="{sid}" data-v="{esc(r["v"])}"><header class="rel-h">{head}</header><div class="rel-b">{body}</div></article>')
        else:
            arts.append(f'<details class="rel fold" id="{sid}" data-v="{esc(r["v"])}"><summary class="rel-h">{head}'
                        f'<span class="rel-sum">{esc(highlights(r["body"]))}</span><span class="chev" aria-hidden="true"></span></summary>'
                        f'<div class="rel-b">{body}</div></details>')
        rail.append(f'<a href="#{sid}" data-for="{sid}"><b>{esc(label)}</b><span>{esc(nice_date(r["date"])) if r["date"] else ""}</span></a>')
    tpl = open(TPL, encoding='utf-8').read()
    page = (tpl.replace('<!--@RAIL-->', ''.join(rail)).replace('<!--@RELEASES-->', '\n'.join(arts))
               .replace('<!--@LATEST-->', esc(latest)).replace('<!--@LATESTID-->', slug(latest) if latest else '')
               .replace('<!--@COUNT-->', str(len(released))))
    open(OUT, 'w', encoding='utf-8').write(page)
    print(f'changelog.html: {len(released)} releases (latest {latest}){", plus Unreleased" if len(released) < len(rels) else ""}')


if __name__ == '__main__':
    sys.exit(main())
