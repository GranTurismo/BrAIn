"""The agent's visible cursor: it is on screen where the agent acts (click, type, hover, also at another page zoom and when
one move interrupts the last), it fades when the agent is idle and then costs nothing, it takes no events (a real click goes
through it), and neither the page nor the agent's own screenshot sees it. Also: agent clicks land right at any page zoom.
"""
from mcp import *
import http.server, socketserver, threading

PORT = 8781
URL = f'http://127.0.0.1:{PORT}/'
PAGE = b'''<!doctype html><title>cursor test</title><style>body{margin:0;font:15px sans-serif;background:#f4f1ee;height:1400px}
#a{position:absolute;left:300px;top:200px;width:130px;height:44px}#b{position:absolute;left:120px;top:320px;width:240px;height:30px}
</style><button id=a>Show more</button><input id=b placeholder="Your name">
<script>window.hits=[];window.muts=0;addEventListener('mousedown',e=>hits.push([e.target.id,Math.round(e.clientX),Math.round(e.clientY),e.isTrusted]),true);
new MutationObserver(m=>muts+=m.length).observe(document.documentElement,{childList:true,subtree:true});</script>'''


class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass

    def do_GET(self):
        self.send_response(200); self.send_header('Content-Type', 'text/html'); self.send_header('Content-Length', str(len(PAGE)))
        self.end_headers(); self.wfile.write(PAGE)


class S(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True; allow_reuse_address = True


threading.Thread(target=S(('127.0.0.1', PORT), H).serve_forever, daemon=True).start()


def orange(png, x, y, w=90, h=90):
    """How many pixels of the cursor's orange are in a rectangle of a picture."""
    out = sh(f"convert {png} -crop {w}x{h}+{int(x)}+{int(y)} +repage -depth 8 txt:-")
    n = 0
    for m in re.finditer(r'\((\d+),(\d+),(\d+)', out):
        r, g, b = (int(v) for v in m.groups())
        n += r > 235 and 95 < g < 175 and 45 < b < 130
    return n


def screen(name):
    desk(name)
    return f'/shots/{name}.png'


def near(name, cx, cy, zoom=1.0):
    """The cursor's orange around a point of the page, as it is on screen now; the page around it must be painted."""
    wx, wy, _, _ = window_geometry()
    path = screen(name)
    if name != 'cur-idle':
        check(f'{name}: the page stays painted', blank(name) < 40, blank(name))  # typed text is a few dark samples
    return orange(path, wx + 8 + cx * zoom - 12, wy + 46 + cy * zoom - 12)


def blank(name):
    """Dark samples on the (light) test page: a part of it that was not repainted shows the window's dark background."""
    wx, wy, _, _ = window_geometry()
    out = sh(f"convert /shots/{name}.png -crop 800x560+{wx + 12}+{wy + 60} +repage -sample 100x70! -depth 8 txt:-")
    return sum(1 for m in re.finditer(r'\((\d+),(\d+),(\d+)', out) if sum(int(v) for v in m.groups()) < 90)


def cpu_ticks(pid):
    f = open(f'/proc/{pid}/stat').read().rsplit(')', 1)[1].split()
    return int(f[11]) + int(f[12])


c = MCP()
c.call('navigate', url=URL)
time.sleep(1.5)


def busy():
    """CPU ticks BrAIn spends in three seconds of doing nothing."""
    before = cpu_ticks(c.p.pid)
    time.sleep(3)
    return cpu_ticks(c.p.pid) - before


time.sleep(3)
at_rest = busy()
hits = lambda: json.loads(c.js('JSON.stringify(hits)'))
clear = lambda: c.js('hits.length=0')

idle = near('cur-idle', 365, 222)
muts = c.js('muts')
r = c.call('click', element='#a')
on = near('cur-click', 365, 222)
check('click: the button got one trusted press where the agent meant it', hits() == [['a', 365, 222, True]], (r[:80], hits()))
check('click: the cursor is on screen at that spot', on - idle > 150, (on, idle))
check('the page sees no new elements', c.js('muts') == muts, (muts, c.js('muts')))

shot = c.call('screenshot')
path = re.search(r'\[image saved (.*?)\]', shot).group(1)
check("the agent's own screenshot has no cursor in it", orange(path, 340, 200, 120, 120) < 40, orange(path, 340, 200, 120, 120))

c.call('click', element='#a')
check('a second click while it is still there shows it too', near('cur-again', 365, 222) - idle > 150)

wx, wy, _, _ = window_geometry()
clear()
sh(f'xdotool mousemove {wx + 8 + 370} {wy + 46 + 226} click 1')
time.sleep(0.5)
check("the person's own click goes through the cursor to the page", [h[0] for h in hits()] == ['a'], hits())
clear()
sh(f'xdotool mousemove {wx + 8 + 700} {wy + 46 + 500} click 1')
time.sleep(0.5)
check("and so does one elsewhere on the page", [h[1:3] for h in hits()] == [[700, 500]], hits())

c.call('hover', element='#b')
check('hover: the cursor moved to the field', near('cur-hover', 240, 335) > 150)
c.call('type', element='#b', text='Giorgi')
check('type: the field has the text', c.js("document.getElementById('b').value") == 'Giorgi')
time.sleep(0.15)
check('type: the cursor rests at the right end of the field', near('cur-type', 330, 335) > 150)

time.sleep(3.5)
check('idle: the cursor has faded', near('cur-faded', 330, 335) < 40)
spent = busy()
check('idle: nothing keeps drawing (no busier than before the agent did anything)', spent <= at_rest + 8,
      f'{spent} ticks in 3 s, {at_rest} before')

for zoom in (1.5, 0.75):
    c.call('zoom', percent=int(zoom * 100))
    time.sleep(1.0)
    clear()
    r = c.call('click', element='#a')
    on = near(f'cur-zoom{int(zoom * 100)}', 365, 222, zoom)
    check(f'zoom {int(zoom * 100)}%: the click lands on the button', hits()[-1:] == [['a', 365, 222, True]], (r[:80], hits()))
    check(f'zoom {int(zoom * 100)}%: the cursor is there too', on > 150, on)
    time.sleep(3.2)
c.call('zoom', percent=100)
time.sleep(0.8)

first = c.tabs()[0][1]
c.call('new_tab', url=URL)
time.sleep(1.5)
r = c.call('click', element='#a', tab=first)
check('a click in a background tab works and draws nothing over the tab in front',
      not r.startswith('ERROR') and near('cur-background', 365, 222) < 40, r[:80])

c.close()
finish()
