"""Find in page with a real keyboard: every letter reaches the find bar, the match is marked, Enter goes on to the next one and
Shift+Enter back, and the word survives being typed slowly. Esc closes the find bar and the right-click menus (page and tab).
"""
from mcp import *
import http.server, socketserver, threading

PORT = 8783
PAGE = (b'<!doctype html><title>find test</title><body style="margin:0;font:15px sans-serif;background:#fff;height:3000px">'
        b'<p style="position:absolute;left:60px;top:140px">a needle one, nothing, needle two</p><p style="position:absolute;left:60px;top:2400px">needle three</p>'
        b'<a id=l href="/two" style="position:absolute;left:60px;top:220px">a link</a>')


class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass

    def do_GET(self):
        self.send_response(200); self.send_header('Content-Type', 'text/html'); self.send_header('Content-Length', str(len(PAGE)))
        self.end_headers(); self.wfile.write(PAGE)


class S(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True; allow_reuse_address = True


threading.Thread(target=S(('127.0.0.1', PORT), H).serve_forever, daemon=True).start()


c = MCP()
c.call('navigate', url=f'http://127.0.0.1:{PORT}/one')
time.sleep(1.5)
wx, wy, ww, wh = window_geometry()
SH = "document.getElementById('__brain-chrome-host').shadowRoot"
word = lambda: c.js(f"{SH}.getElementById('fin').value")
count = lambda: c.js(f"{SH}.getElementById('fcnt').textContent")
bar = lambda: c.js(f"String({SH}.getElementById('fbar').classList.contains('on'))") == 'true'
menu = lambda: c.js(f"getComputedStyle({SH}.getElementById('pmenu')).display") != 'none'
key = lambda *k: (sh('xdotool key --delay 60 ' + ' '.join(k)), time.sleep(0.5))


def marks(name):
    """Where the current match is marked on the screen, in points of the page: the left edge and the middle height of its orange mark."""
    desk(name)
    out = sh(f"convert /shots/{name}.png -crop {ww - 120}x{wh - 60}+{wx + 8}+{wy + 46} +repage -depth 8 txt:-")
    at = [(int(m[1]), int(m[2])) for m in re.finditer(r'(\d+),(\d+): \((\d+),(\d+),(\d+)', out) if int(m[3]) > 240 and 130 < int(m[4]) < 200 and int(m[5]) < 110]
    return (min(p[0] for p in at), sorted(p[1] for p in at)[len(at) // 2], len(at)) if len(at) > 60 else None


sh(f'xdotool mousemove {wx + 500} {wy + 400} click 1'); time.sleep(0.4)
key('ctrl+f')
check('Ctrl+F opens the find bar', bar())
sh('xdotool type --delay 160 needle'); time.sleep(0.6)
check('every letter typed reaches it', word() == 'needle', word())
check('it counts the matches', count() == '3', count())
one = marks('find-1')
check('the first match is marked on the page', bool(one) and 60 <= one[0] <= 90 and 140 <= one[1] <= 170, one)
key('Return')
two = marks('find-2')
check('Enter goes to the next one', bool(two) and two[0] > one[0] + 60 and abs(two[1] - one[1]) < 6 if one and two else False, (one, two))
key('Return')
check('...and to one further down', int(float(c.js('scrollY'))) > 1000, c.js('scrollY'))
key('shift+Return')
check('Shift+Enter goes back', int(float(c.js('scrollY'))) < 300 and marks('find-3') is not None, c.js('scrollY'))
sh('xdotool type s'); time.sleep(0.4)
check('the keyboard is still in the find bar', word() == 'needles' and count() == 'No results', (word(), count()))
key('BackSpace')
key('Escape')
check('Esc closes it and takes the mark away', not bar() and marks('find-4') is None, bar())

sh(f'xdotool mousemove {wx + 8 + 75} {wy + 46 + 228} click 3'); time.sleep(0.6)
check("right-click opens BrAIn's menu", menu())
key('Escape')
check('Esc closes it', not menu())
check('...without doing anything else', c.js('location.pathname') == '/one', c.js('location.pathname'))

finish()
