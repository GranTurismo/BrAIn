"""Watch this: right-click a value for real -> Watch this for changes -> the value changes -> the change card in the toolbar -> Open page
rings the value on the page with what it was. Also: the hidden check view (no tab, no history, no download, no popup), the browser_watch
tool, and that neither an agent's synthetic right-click nor a web page's own script can add a watch.
"""
from mcp import *
import http.server, socketserver, threading
from urllib.parse import urlparse

ROOT = os.path.expanduser('~/.local/share/BrAIn')
PORT = 8779
URL = f'http://127.0.0.1:{PORT}'
ST = {'price': '$129.00', 'hits': {}}


class H(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    def log_message(self, *a): pass
    def _send(self, body, ctype='text/html; charset=utf-8', extra=()):
        b = body.encode() if isinstance(body, str) else body
        self.send_response(200); self.send_header('Content-Type', ctype); self.send_header('Content-Length', str(len(b)))
        self.send_header('Cache-Control', 'no-store')
        for k, v in extra: self.send_header(k, v)
        self.end_headers(); self.wfile.write(b)
    def do_GET(self):
        p = urlparse(self.path).path; ST['hits'][p] = ST['hits'].get(p, 0) + 1
        if self.path != p: ST['hits'][self.path] = ST['hits'].get(self.path, 0) + 1
        if p == '/item':
            self._send('<!doctype html><title>Desk lamp</title><style>body{font:16px sans-serif;margin:40px}#price{font:700 34px sans-serif;color:#b12704}</style>'
                       f'<h1>Desk lamp</h1><p>Price: <span id="price">{ST["price"]}</span></p><p style="height:900px">Ships in 2 days.</p>')
        elif p == '/dl':
            self._send(b'a,b\n1,2\n', 'text/csv', [('Content-Disposition', 'attachment; filename="r.csv"')])
        elif p == '/popup':
            self._send(f'<!doctype html><title>pop</title><span id="v">steady</span><script>window.open("{URL}/item?popup")</script>')
        else:
            self._send('nope')


class S(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True; allow_reuse_address = True


threading.Thread(target=S(('127.0.0.1', PORT), H).serve_forever, daemon=True).start()


def watches():
    try: return json.load(open(ROOT + '/watches.json'))
    except Exception: return []


SH = "document.getElementById('__brain-chrome-host').shadowRoot"


def page_origin():
    """Screen position of the page's (0,0): a magenta square is put there and looked for on screen."""
    c.js("(function(){var d=document.createElement('div');d.id='__mk';d.style.cssText='position:fixed;left:0;top:0;width:14px;height:14px;background:#ff00ff;z-index:2147483647';document.documentElement.appendChild(d);return 1})()")
    time.sleep(0.5)
    out = sh("import -window root png:- | convert png:- -depth 8 txt:- | grep -E 'srgb\\(25[0-5],0,25[0-5]\\)|#FF00FF' | head -200")
    pts = [tuple(int(v) for v in m.groups()) for m in re.finditer(r'^(\d+),(\d+):', out, re.M)]
    c.js("(function(){var d=document.getElementById('__mk');if(d)d.remove();return 1})()")
    return (min(p[0] for p in pts), min(p[1] for p in pts)) if pts else None


def rect(js_el):
    r = c.js("JSON.stringify((function(){var e=" + js_el + ";if(!e)return null;var b=e.getBoundingClientRect();return {x:b.left+b.width/2,y:b.top+b.height/2}})())")
    try: return json.loads(r)
    except Exception: return None


c = MCP(['--no-fullscreen'])
time.sleep(4)
c.call('navigate', url=URL + '/item'); time.sleep(1.5)

# 1. an agent cannot add a watch through the page menu: its events are not a person's
syn = c.js("""(function(){var p=document.getElementById('price'),r=p.getBoundingClientRect();
  p.dispatchEvent(new MouseEvent('contextmenu',{clientX:r.left+5,clientY:r.top+5,bubbles:true,cancelable:true}));
  var it=""" + SH + """.querySelector('#pmenu .mi[data-c="wtadd"]'); if(!it) return 'no item';
  it.dispatchEvent(new MouseEvent('mousedown',{bubbles:true,cancelable:true})); return 'picked'})()""")
time.sleep(2)
check('the page menu offers "Watch this for changes" on a value', syn == 'picked', syn)
check('...but an agent picking it adds nothing (not a person)', watches() == [], watches())
c.js("(function(){try{window.webkit.messageHandlers.photinointerop.postMessage('brain:wtadd:{\"sel\":\"#price\",\"text\":\"x\"}')}catch(e){}return 1})()")
time.sleep(1.5)
check('a web page\'s own script cannot add one either', watches() == [])
time.sleep(4)   # let the "recent real input" window of anything earlier pass

# 2. the person right-clicks the price and picks the item, with real X events
org = page_origin()
check('the page is found on screen', org is not None)
pr = rect("document.getElementById('price')")
if org and pr:
    sx, sy = org[0] + int(pr['x']), org[1] + int(pr['y'])
    sh(f'xdotool mousemove {sx} {sy} click 3'); time.sleep(0.8)
    it = rect(SH + ".querySelector('#pmenu .mi[data-c=\"wtadd\"]')")
    check('a real right-click on the price opens the menu with the item', it is not None)
    if it:
        sh(f"xdotool mousemove {org[0] + int(it['x'])} {org[1] + int(it['y'])} click 1")
        w = wait_until(lambda: watches(), 25)
        check('picking it adds a watch on the page, reading the price', w and w[0]['url'] == URL + '/item' and w[0]['sel'] and w[0]['by'] == 'you', w)
        fx = c.js(f"(function(){{var r={SH}.getElementById('wtfx');return r?r.className:'none'}})()")
        check('...with the "watching" ring around the value', 'wt-on' in fx, fx)
        desk('29_1_added')
        # the first look loads the page once more in the hidden view (the tab's load was the first request)
        looked = wait_until(lambda: ST['hits'].get('/item', 0) >= 2, 30); time.sleep(4)
        w = [x for x in watches() if x['status'] == 'ok' and x['text'] == '$129.00']
        check('the first background look reads the same value', looked and w, (ST['hits'], watches()))

# 3. the price drops: the card in the toolbar
WID = (watches() or [{}])[0].get('id', '')
ST['price'] = '$99.00'
sh(f'xdotool mousemove 5 5')
r = c.call('watch', action='check', id=WID)
check('browser_watch check reports the change', 'Changed: "$129.00" → "$99.00"' in r, r[:120])
for t in (0.15, 0.6, 1.2, 2.2, 3.5):
    time.sleep(t if t < 1 else 0.6 if t < 2 else 1.0)
    desk(f'29_2_card_{int(t * 1000)}')
x, y, ww, hh = window_geometry()


def card_green():
    """Pixels of the card's green "Open page" button (a price drop is green), searched for in the top right of the window."""
    out = sh(f"import -window root png:- | convert png:- -crop {ww // 2}x330+{x + ww // 2}+{y + 40} +repage -depth 8 txt:- | grep -E 'srgb\\((9[0-9]|1[0-2][0-9]),(2[0-2][0-9]|19[0-9]),(1[4-8][0-9])\\)' | head -800")
    pts = [tuple(int(v) for v in m.groups()) for m in re.finditer(r'^(\d+),(\d+):', out, re.M)]
    return pts


g = wait_until(lambda: len(card_green()) > 150 and card_green(), 6)
check('the change card is on screen in the toolbar (green: the price went down)', g, len(card_green()))
if g:
    # the Open page button: the tallest run of rows that are mostly green (the countdown line under it is green too, but 2 px tall)
    rows = {}
    for p in g: rows.setdefault(p[1], []).append(p[0])
    best, run = [], []
    for yy in sorted(rows):
        if len(rows[yy]) >= 40 and (not run or yy == run[-1] + 1): run.append(yy)
        elif len(rows[yy]) >= 40: run = [yy]
        else: run = []
        if len(run) > len(best): best = list(run)
    xs = [xx for yy in best for xx in rows[yy]]
    bx = x + ww // 2 + (min(xs) + max(xs)) // 2 if xs else 0; by = y + 40 + (best[0] + best[-1]) // 2 if best else 0
    c.call('navigate', url='about:blank'); time.sleep(0.8)
    desk('29_3_before_open')
    sh(f'xdotool mousemove {bx} {by} click 1')
    ok = wait_until(lambda: c.js('location.href') == URL + '/item', 10)
    check('Open page on the card opens the page', ok, c.js('location.href'))
    fx = wait_until(lambda: (lambda s: s if 'wt-on' in s else None)(c.js(f"(function(){{var r={SH}.getElementById('wtfx');return r?r.className+'|'+r.textContent:'none'}})()")), 10)
    check('...and rings the price with what it was', fx and '$129.00' in fx, fx)
    time.sleep(0.6); desk('29_3_pointer')
    check('...and the change counts as seen', not watches()[0]['unseen'])

# 4. the hidden check view
hist0 = open(ROOT + '/history.json').read() if os.path.exists(ROOT + '/history.json') else ''
tabs0 = len(c.tabs())
r = c.call('watch', action='add', url=URL + '/popup', selector='#v')
check('a check of a page that opens a window reads it', '"steady"' in r, r[:120])
time.sleep(1.5)
check('...opens no window and no tab', len(c.tabs()) == tabs0 and '/item?popup' not in ST['hits'], (len(c.tabs()), ST['hits']))
r = c.call('watch', action='add', url=URL + '/dl', selector='body')
time.sleep(2)
check('a download address downloads nothing', not os.path.exists(os.path.expanduser('~/Downloads/r.csv')), r[:140])
time.sleep(2.5)
hist = open(ROOT + '/history.json').read() if os.path.exists(ROOT + '/history.json') else ''
check('checks leave nothing in history', '/popup' not in hist and '/dl' not in hist, len(hist))

# 5. about:watches
c.call('navigate', url='about:watches'); time.sleep(1.5)
d = json.loads(c.js("JSON.stringify({n:document.querySelectorAll('#list .w').length,first:(document.querySelector('#list .w .now .sr')||document.querySelector('#list .w .now')||{}).textContent})"))
check('about:watches lists them', d['n'] == len(watches()) == 3, d)
time.sleep(1.5); desk('29_4_page')
c.close()
bad = [l for l in open('/tmp/brain.err').read().splitlines() if ('Exception' in l or 'CRITICAL' in l) and 'McpException' not in l]
check('no exceptions or GTK criticals in the log', not bad, bad[:4])
finish()
