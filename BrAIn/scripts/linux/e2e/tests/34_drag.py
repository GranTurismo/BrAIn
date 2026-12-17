"""browser_drag with real input: a box dragged with pointer events lands where it was taken, element to element lands on
the target's centre, a range slider follows, every event is trusted and the button is held during the moves; an HTML5
draggable is dropped on its target. A page whose window nobody can see (covered, on another desktop) keeps running, as the
README says (macOS needs BrowserController.Awake.cs for that, Linux does not).
"""
from mcp import *
import http.server, socketserver, threading, json

PORT = 8782
URL = f'http://127.0.0.1:{PORT}/'
PAGE = b'''<!doctype html><title>drag test</title><style>body{margin:0;font:15px sans-serif;background:#f4f1ee;height:1200px}
#knob{position:absolute;left:100px;top:100px;width:60px;height:60px;background:#36c;touch-action:none}
#knob2{position:absolute;left:100px;top:220px;width:50px;height:50px;background:#c63;touch-action:none}
#target{position:absolute;left:500px;top:220px;width:80px;height:80px;border:2px dashed #333}
#r{position:absolute;left:100px;top:340px;width:300px;margin:0}
#d1{position:absolute;left:100px;top:420px;width:120px;height:40px;background:#9c6}
#zone{position:absolute;left:500px;top:400px;width:160px;height:80px;border:2px dashed #393}
</style><div id=knob></div><div id=knob2></div><div id=target></div><input type=range id=r min=0 max=100 value=0>
<div id=d1 draggable=true>drag me</div><div id=zone>drop here</div>
<script>window.ev=[];window.dropped=0;window.frames=0;(function f(){frames++;requestAnimationFrame(f)})();
function draggable(el){var sx,sy,ox,oy,on=false;
 el.addEventListener('pointerdown',function(e){on=true;sx=e.clientX;sy=e.clientY;ox=el.offsetLeft;oy=el.offsetTop;el.setPointerCapture(e.pointerId);ev.push(['down',el.id,e.isTrusted,e.buttons]);});
 el.addEventListener('pointermove',function(e){if(!on)return;ev.push(['move',el.id,e.isTrusted,e.buttons]);el.style.left=(ox+e.clientX-sx)+'px';el.style.top=(oy+e.clientY-sy)+'px';});
 el.addEventListener('pointerup',function(e){on=false;ev.push(['up',el.id,e.isTrusted,e.buttons]);});}
draggable(knob);draggable(knob2);
d1.addEventListener('dragstart',function(e){e.dataTransfer.setData('text/plain','d1');ev.push(['dragstart','d1',e.isTrusted,0]);});
zone.addEventListener('dragover',function(e){e.preventDefault();});
zone.addEventListener('drop',function(e){e.preventDefault();dropped++;ev.push(['drop',e.dataTransfer.getData('text/plain'),e.isTrusted,0]);});
</script>'''


class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass

    def do_GET(self):
        self.send_response(200); self.send_header('Content-Type', 'text/html'); self.send_header('Content-Length', str(len(PAGE)))
        self.end_headers(); self.wfile.write(PAGE)


class S(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True; allow_reuse_address = True


threading.Thread(target=S(('127.0.0.1', PORT), H).serve_forever, daemon=True).start()


def J(script):
    r = c.js(script)
    try:
        return json.loads(r)
    except ValueError:
        return r


def events(el):
    return [e for e in J('JSON.stringify(ev)') if e[1] == el]


c = MCP()
c.call('navigate', url=URL)
wait_until(lambda: J('document.readyState') == 'complete', 10)

# 1. a box dragged by coordinates moves by exactly the drag
r = c.call('drag', fromX=130, fromY=130, toX=430, toY=180)
check('the drag tool answers', r.startswith('dragged from (130,130) to (430,180)') and 'real input' in r, r)
box = J('JSON.stringify([knob.offsetLeft, knob.offsetTop])')
check('the box moved by the drag (300, 50)', abs(box[0] - 400) <= 2 and abs(box[1] - 150) <= 2, box)
ev = events('knob')
check('the page saw press, moves and release, in that order', len(ev) >= 7 and ev[0][0] == 'down' and ev[-1][0] == 'up'
      and all(e[0] == 'move' for e in ev[1:-1]), [e[0] for e in ev])
check('every event was real (trusted) input', all(e[2] is True for e in ev), ev)
check('the left button was held during every move', all(e[3] == 1 for e in ev if e[0] == 'move'), ev)

# 2. element to element: the start element's centre ends on the target's centre
r = c.call('drag', **{'from': '#knob2', 'to': '#target'})
k2 = J('JSON.stringify((function(r){return [r.x+r.width/2, r.y+r.height/2]})(knob2.getBoundingClientRect()))')
tg = J('JSON.stringify((function(r){return [r.x+r.width/2, r.y+r.height/2]})(target.getBoundingClientRect()))')
check('element to element lands on the target centre', abs(k2[0] - tg[0]) <= 2 and abs(k2[1] - tg[1]) <= 2, (r, k2, tg))

# 3. a range slider follows the drag to its end
rr = J('JSON.stringify((function(b){return [b.x,b.y,b.width,b.height]})(r.getBoundingClientRect()))')
c.call('drag', fromX=rr[0] + 6, fromY=rr[1] + rr[3] / 2, toX=rr[0] + rr[2] + 30, toY=rr[1] + rr[3] / 2)
check('a range slider follows the drag to its end', J('r.value') in ('100', 100), J('r.value'))

# 4. bad input is answered, not guessed
check('a missing end is refused', c.call('drag', fromX=10, fromY=10).startswith('drag: give'))
check('an unknown element is refused', 'not found' in c.call('drag', **{'from': '#nope', 'toX': 10, 'toY': 10}))

# 5. HTML5 drag and drop (draggable=true): input events cannot finish it, the page gets the drag-and-drop events
r = c.call('drag', **{'from': '#d1', 'to': '#zone'})
time.sleep(0.3)
dnd = [e for e in J('JSON.stringify(ev)') if e[0] in ('dragstart', 'drop')]
check('an HTML5 draggable is dropped on its target, with its data', J('dropped') == 1 and ['drop', 'd1', False, 0] in dnd
      and 'HTML5 drag and drop' in r, (r, dnd))

# 6. a page nobody can see keeps running (frames go on, the page says it is visible)
wid = window_id()
x, y, w, h = window_geometry(wid)
def state():
    f0 = J('frames'); time.sleep(1.0)
    return J('document.visibilityState'), J('frames') - f0
shown = state()
check('shown: the page runs', shown[0] == 'visible' and shown[1] > 20, shown)
cover = subprocess.Popen(['python3', '-c', f'''
import gi; gi.require_version("Gtk", "3.0"); from gi.repository import Gtk
win = Gtk.Window(title="cover"); win.set_decorated(False); win.move({x - 20}, {y - 20}); win.resize({w + 40}, {h + 40}); win.show_all(); Gtk.main()'''])
time.sleep(2)
cid = sh("xdotool search --name '^cover$' | tail -1")
if cid: sh(f'xdotool windowmove {cid} {x - 20} {y - 20} windowsize {cid} {w + 40} {h + 40} windowraise {cid}')
time.sleep(1.5)
covered = state()
check('covered by another window: the page still runs', covered[0] == 'visible' and covered[1] > 20, covered)
cover.kill(); time.sleep(1.5)
print('  info uncovered:', state())
print('  info desktops:', sh('xdotool get_num_desktops'))
sh(f'xdotool set_desktop_for_window {wid} 1'); time.sleep(1.5)
away = state()
check('on another desktop: the page still runs', away[0] == 'visible' and away[1] > 20, away)
sh(f'xdotool set_desktop_for_window {wid} 0'); sh(f'xdotool windowactivate {wid}'); time.sleep(1.5)
sh(f'xdotool windowminimize {wid}'); time.sleep(1.5)
print('  info minimized:', state())
sh(f'xdotool windowactivate {wid}'); time.sleep(1.5)
print('  info back:', state())

c.close()
finish()
