"""Get help: another person looks at one tab, points at things and, if allowed, clicks and types in it. Two BrAIn windows on two
screens meet at a stand-in relay (lib/relay.py): the person being helped uses real keys and clicks, the helper opens the link in
their own browser. Only a person's own press lets someone in or gives control (not a page, not an AI agent); private fields never
leave the machine, not even while the page moves; paying, deleting and sending stay with the person; nothing readable passes the relay.
"""
import http.server, socketserver, threading

import relay
from mcp import *

PORT, OTHER = 8782, 8783
URL, AWAY = f'http://127.0.0.1:{PORT}/', f'http://localhost:{OTHER}/'
M = 'background:#f0f;color:#f0f;border:0'   # private things are magenta: one such pixel on the helper's side is a leak
PAGE = f'''<!doctype html><meta charset=utf-8><title>Water bill</title><style>body{{margin:0;font:15px sans-serif;background:#eef1f4;height:2400px}}
.a{{position:absolute}}button,input,select,textarea{{font:15px sans-serif;box-sizing:border-box}}</style>
<div class=a style="left:20px;top:16px;width:80px;height:26px;background:#0c0"></div>
<button class=a id=more style="left:20px;top:60px;width:130px;height:36px">Show more</button>
<input class=a id=city name=city placeholder=City style="left:20px;top:110px;width:200px;height:28px">
<textarea class=a id=notes style="left:20px;top:150px;width:200px;height:60px"></textarea>
<select class=a id=plan style="left:20px;top:226px;width:200px;height:30px"><option>Basic<option>Family<option>Big</select>
<input type=password class=a id=pw value=hunter2 style="{M};left:260px;top:60px;width:200px;height:30px">
<input class=a id=otp name=otp_code value=123456 style="{M};left:260px;top:110px;width:200px;height:30px">
<iframe class=a src="{AWAY}frame" style="border:0;left:500px;top:60px;width:150px;height:80px"></iframe>
<div class=a id=mover style="left:300px;top:420px;width:220px;height:40px;display:none"><input type=password style="{M};width:200px;height:34px"></div>
<button class=a id=pay style="left:20px;top:280px;width:130px;height:36px">Pay $49.00</button>
<button class=a id=del style="left:170px;top:280px;width:150px;height:36px">Delete account</button>
<input type=file class=a id=file style="left:340px;top:280px"><a class=a id=dl href="/file.bin" style="left:20px;top:340px">Leaflet</a>
<a class=a id=away href="{AWAY}" style="left:120px;top:340px">Another site</a>
<a class=a id=late href="{AWAY}late.bin" style="left:20px;top:470px">Form</a><x-btn class=a id=xb style="left:120px;top:465px">Delete account</x-btn>
<style>.hov button{{display:none}}.hov:hover button{{display:block}}</style><div class="a hov" style="left:20px;top:510px;width:240px;height:34px;background:#ddd"><button id=hdel style="float:right;height:34px;width:80px">Delete</button>Invoice</div>
<input class=a name=appOtp value=445566 style="{M};left:500px;top:470px;width:150px;height:30px">
<script>customElements.define('x-btn',class extends HTMLElement{{constructor(){{super();this.attachShadow({{mode:'open'}}).innerHTML='<button style="height:30px"><slot></slot></button>'}}}});
window.hits=[];addEventListener('click',e=>{{if(e.target.id)hits.push(e.target.id+(e.isTrusted?'':'*'))}},true)</script>'''

LATE = []   # the slow file was asked for


class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass

    def do_GET(self):
        kind, extra = 'text/html', []
        if self.path == '/frame': body = '<body style="margin:0;background:#f0f">'
        elif self.path == '/card': body = PAGE.replace('id=city', 'id=city autocomplete=cc-number')
        elif self.path == '/bank': body = '<title>Log in | Acme Bank</title><h1>Welcome</h1>'
        elif self.path == '/file.bin': body, kind, extra = 'x' * 500, 'application/octet-stream', [('Content-Disposition', 'attachment; filename="file.bin"')]
        elif self.path == '/late.bin': time.sleep(1.1); LATE.append(1); body, kind, extra = 'x' * 500, 'application/zip', [('Content-Disposition', 'attachment; filename="late.zip"')]
        elif self.server.server_port == OTHER: body = '<title>Other</title><h1>Another site</h1><button id=more style="position:absolute;left:20px;top:60px;width:130px;height:36px" onclick="document.title=\'pressed\'">Show more</button>'
        else: body = PAGE
        self.send_response(200); self.send_header('Content-Type', kind); self.send_header('Content-Length', str(len(body.encode())))
        for k, v in extra: self.send_header(k, v)
        self.end_headers(); self.wfile.write(body.encode())


class S(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True; allow_reuse_address = True


for p in (PORT, OTHER): threading.Thread(target=S(('', p), H).serve_forever, daemon=True).start()
HELP = relay.start()

# the helper's computer: a screen and a home folder of its own
HOME2 = '/tmp/helper'
os.makedirs(HOME2 + '/.local/share/BrAIn')
open(HOME2 + '/.local/share/BrAIn/prefs.json', 'w').write('{"welcomed":true}')
subprocess.Popen('Xvfb :98 -screen 0 1300x900x24 -nolisten tcp', shell=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
time.sleep(1.5)
subprocess.Popen('DISPLAY=:98 openbox', shell=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

c = MCP(['--no-fullscreen'], env={'BRAIN_HELP_URL': HELP})
c.call('navigate', url=URL)
time.sleep(1.5)
wx, wy, ww, wh = window_geometry()


def find(rgb, x, y, w, h, off=10):
    """The middle of everything of one colour in a part of the screen, and how many pixels that is."""
    out = sh(f"import -window root png:- | convert png:- -crop {w}x{h}+{x}+{y} +repage -depth 8 txt:-")
    at = [(int(m[1]), int(m[2])) for m in re.finditer(r'(\d+),(\d+): \((\d+),(\d+),(\d+)', out)
          if all(abs(int(m[i + 3]) - rgb[i]) <= off for i in range(3))]
    if not at: return None, 0
    xs, ys = sorted(a[0] for a in at), sorted(a[1] for a in at)
    return (x + xs[len(xs) // 2], y + ys[len(ys) // 2]), len(at)


def yes():
    """The card's main button (Copy link, Allow, Give control): the solid teal one."""
    box = wx + ww - 400, wy + 56, 380, 300
    at, n = find((53, 208, 186), *box)
    if n < 300: at, n = find((95, 224, 205), *box)   # the mouse is on it
    return at if n > 300 else None


def press(at):
    sh(f'xdotool mousemove {at[0]} {at[1]} click 1')


def teal_frame():
    return find((53, 208, 186), wx + 4, wy + 300, 12, 200, 40)[1] > 60 or find((18, 165, 148), wx + 4, wy + 300, 12, 200, 40)[1] > 60


# ---------------------------------------------------------------- starting is a person's doing

c.js("try{window.external.sendMessage('brain:hpstart')}catch(e){};try{webkit.messageHandlers.brain.postMessage('brain:hpstart')}catch(e){};1")
time.sleep(0.8)
check('a page can not start a help session', yes() is None)

sh('xdotool key ctrl+k'); time.sleep(0.8)
sh('xdotool type --delay 40 "get help"'); time.sleep(0.8)
sh('xdotool key Down Return')
at = wait_until(yes, 8)
desk('help-1-link')
check('"Get help" in the palette opens the card with a link', bool(at))
press(at); time.sleep(0.8)
link = sh("python3 -c \"import gi;gi.require_version('Gtk','3.0');from gi.repository import Gtk,Gdk;print(Gtk.Clipboard.get(Gdk.SELECTION_CLIPBOARD).wait_for_text())\" 2>/dev/null")
check('Copy link puts the whole link on the clipboard', re.fullmatch(re.escape(HELP) + r'#[\w-]{22}', link) is not None, link[:40])

# ---------------------------------------------------------------- the helper comes in

h = MCP(['--no-fullscreen'], env={'DISPLAY': ':98', 'HOME': HOME2}, err='/tmp/helper.err')
h.call('navigate', url=link)
time.sleep(1.5)
h.js("""(function(){var d=CanvasRenderingContext2D.prototype.drawImage;window.__leak=0;window.__parts=0;CanvasRenderingContext2D.prototype.drawImage=function(i,x,y){d.apply(this,arguments);
if(this.canvas.id!=='page')return;__parts++;var p=this.getImageData(x,y,i.width,i.height).data,n=0;for(var k=0;k<p.length;k+=4)if(p[k]>190&&p[k+1]<90&&p[k+2]>190)n++;__leak+=n}})();1""")
h.call('type', element='#name', text='Nino')
h.call('click', element='#join button')
code = wait_until(lambda: re.sub(r'\D', '', h.js("document.getElementById('code').textContent")), 8)
check('the helper gets a number to read out', len(code or '') == 4, code)
time.sleep(1.0)
desk('help-2-allow')
at = yes()
check('a card asks the person to let them in', bool(at))
check('nothing is sent before that', h.js('__parts') == '0', h.js('__parts'))
press(at)
check('Allow: the helper sees the tab', bool(wait_until(lambda: int(h.js('__parts')) > 0, 8)))
time.sleep(1.2)
check('the shared tab has a coloured frame around it', teal_frame())

W, HH = (int(v) for v in c.js("innerWidth+' '+innerHeight").split())


def helper(cmd):
    return sh('DISPLAY=:98 ' + cmd)


hx, hy = (int(v) for v in re.search(r'Position: (-?\d+),(-?\d+)', helper("xdotool getwindowgeometry $(DISPLAY=:98 xdotool search --onlyvisible --class BrAIn | head -1)")).groups())


def there(x, y):
    """A point of the shared page, on the helper's screen."""
    r = json.loads(h.js("(function(){var r=document.getElementById('over').getBoundingClientRect();return JSON.stringify([r.left,r.top,r.width,r.height])})()"))
    return f'{round(hx + 8 + r[0] + x / W * r[2])} {round(hy + 46 + r[1] + y / HH * r[3])}'


def click(x, y, n=1):
    helper(f'xdotool mousemove {there(x, y)} sleep 0.15 click --repeat {n} --delay 90 1')
    time.sleep(0.7)


def seen(x, y):
    """A pixel of the picture that arrived at the helper."""
    return json.loads(h.js(f"JSON.stringify([].slice.call(document.getElementById('page').getContext('2d').getImageData(Math.round({x}/{W}*page.width),Math.round({y}/{HH}*page.height),1,1).data,0,3))"
                           .replace('page.width', "document.getElementById('page').width").replace('page.height', "document.getElementById('page').height")))


hits = lambda: json.loads(c.js('JSON.stringify(hits.splice(0))'))
note = lambda: h.js("document.getElementById('note').textContent")
control = lambda: h.js("String(document.getElementById('room').classList.contains('control'))") == 'true'
dark = lambda p: max(p) < 70

HIDDEN = (360, 75), (360, 125), (575, 100), (575, 485)   # password, two codes by their names, another site's frame
check('they see ordinary things', seen(60, 28)[1] > 150 and seen(60, 28)[0] < 80, seen(60, 28))
check('not a password, a one-time code or a frame of another site', all(dark(seen(*p)) for p in HIDDEN), [seen(*p) for p in HIDDEN])
c.js("mover.style.display='block';var t0=performance.now();(function f(t){mover.style.transform='translate('+Math.sin((t-t0)/170)*240+'px,'+Math.cos((t-t0)/230)*80+'px)';if(t-t0<6000)requestAnimationFrame(f)})(t0);1")
for i in range(10):
    time.sleep(0.5)
    c.js(f'scrollBy(0,{-240 if i % 2 else 240});1')
time.sleep(1.8)
c.js("scrollTo(0,0);mover.style.display='none';1")
time.sleep(0.8)
check('not one private pixel while it moved and scrolled', h.js('__leak') == '0', (h.js('__leak'), h.js('__parts')))
# A field that comes, goes, jumps and scrolls at random moments. Between measuring where it is and making the picture nothing may change:
# the first version of this feature let about one picture in 400 through here.
parts = int(h.js('__parts'))
c.js("""mover.style.display='block';window.__n=0;(function f(){var r=Math.random;__n++;switch(r()*6|0){case 0:mover.style.display=mover.style.display==='none'?'block':'none';break;
case 1:mover.style.transform='translate('+(r()*700|0)+'px,'+(r()*300|0)+'px)';break;case 2:scrollTo(0,r()*300|0);break;case 3:mover.style.marginLeft=(r()*300|0)+'px';break;
case 4:var m=mover,p=m.parentNode;m.remove();p.appendChild(m);break;case 5:mover.style.transform='translate('+(r()*700|0)+'px,0)';scrollTo(0,r()*300|0);mover.style.display='block'}
window.__j=setTimeout(f,1+r()*24)})();1""")
time.sleep(25)
c.js("clearTimeout(__j);scrollTo(0,0);mover.style.transform='';mover.style.marginLeft='';mover.style.display='none';1")
time.sleep(0.9)
check('not one private pixel while it came and went at random', h.js('__leak') == '0', (h.js('__leak'), int(h.js('__parts')) - parts, c.js('__n')))
check('...and they kept seeing the page', int(h.js('__parts')) - parts > 40, int(h.js('__parts')) - parts)

helper(f'xdotool mousemove {there(85, 78)}'); time.sleep(0.7)
desk('help-3-pointer')
at, n = find((18, 165, 148), wx + 8 + 60, wy + 46 + 50, 140, 80, 14)
check("the helper's pointer is on the person's screen, where they point", n > 60, n)
click(85, 78)
check('someone who may only look can not click', hits() == [], hits())
sh(f'DISPLAY=:98 import -window root /shots/help-4-helper.png')

# ---------------------------------------------------------------- control is a second yes

# the person happens to be clicking just where "Give control" is about to appear
blind = subprocess.Popen(f'xdotool mousemove {wx + ww - 83} {wy + 244} click --repeat 9 --delay 80 1', shell=True)
h.js("document.getElementById('ask').click();1")
blind.wait()
at = wait_until(yes, 6)
check('a click in the moment the question appears is not a yes', bool(at) and abs(at[0] - (wx + ww - 83)) < 40 and abs(at[1] - (wy + 244)) < 12 and not control(), at)
time.sleep(0.8); desk('help-5-control')
check('asking for control shows a card', bool(at))
check('and gives nothing yet', not control())
press(at)
check("the person's click gives it", bool(wait_until(control, 5)))
time.sleep(2.4)   # for two seconds after the person's own press, the helper waits
desk('help-6-given')

click(85, 78)
check('the helper presses an ordinary button', hits() == ['more'], note())
click(120, 124)
helper('xdotool type --delay 60 Tbilisi'); time.sleep(0.8)
check('types in a field', c.js('city.value') == 'Tbilisi', c.js('city.value'))
helper('xdotool key --delay 80 BackSpace Left'); helper('xdotool type X'); time.sleep(0.8)
check('Backspace and the arrows work', c.js('city.value') == 'TbiliXs', c.js('city.value'))
click(120, 180)
helper('xdotool type --delay 60 one'); helper('xdotool key Return'); helper('xdotool type --delay 60 two'); time.sleep(0.9)
check('writes two lines', c.js('JSON.stringify(notes.value)') == '"one\\ntwo"', c.js('JSON.stringify(notes.value)'))
click(120, 241)
check("a list opens on the helper's side", h.js("[].map.call(document.querySelectorAll('#list button'),function(b){return b.textContent}).join()") == 'Basic,Family,Big')
h.call('click', element='#list button:nth-child(3)'); time.sleep(0.8)
check('and the choice arrives', c.js('plan.value') == 'Big', c.js('plan.value'))
helper(f'xdotool mousemove {there(600, 500)} click --repeat 3 --delay 80 5'); time.sleep(1.0)
check('scrolls the page', int(float(c.js('scrollY'))) > 60, c.js('scrollY'))
c.js('scrollTo(0,0);1'); time.sleep(0.6); hits()

# ---------------------------------------------------------------- what stays with the person

for what, x, y, told in (('pay', 85, 298, 'Only they can press'), ('delete', 245, 298, 'Only they can press'), ('choose a file', 380, 294, 'file from their computer'),
                         ('read a private field', 360, 75, 'private'), ('read a one-time code', 360, 125, 'private'),
                         ('press a component that says delete', 170, 480, 'Only they can press'), ('press what only appears under the mouse', 220, 527, 'Only they can press')):
    click(x, y)
    if what == 'pay':
        time.sleep(0.5); desk('help-7-only-you')
        check('the person is shown which button it is about', bool(yes()))
    check(f'the helper can not {what}, and is told so', hits() == [] and told in note(), note())
    helper('xdotool type zz'); time.sleep(0.3)
check('the private fields are as they were', c.js("pw.value==='hunter2'&&otp.value==='123456'") == 'true')
time.sleep(0.6); click(45, 348); wait_until(lambda: 'Downloads are off' in note(), 6); time.sleep(0.8)
home = os.path.expanduser('~')
check('a download is stopped', 'Downloads are off' in note() and not [f for d in ('/Downloads', '') if os.path.isdir(home + d) for f in os.listdir(home + d) if 'file.bin' in f], note())
hits(); time.sleep(1.2)  # the card stays for 1.8 seconds at least
sh(f'xdotool mousemove {wx + 8 + 300} {wy + 46 + 230} sleep 0.3 mousemove {wx + 8 + 120} {wy + 46 + 100}'); time.sleep(0.8)
check('that card steps aside when the person moves to the page', not yes())
press((wx + 8 + 85, wy + 46 + 78)); time.sleep(0.2)
helper(f'xdotool mousemove {there(120, 180)} click 1'); time.sleep(0.5)
check("while the person clicks, the helper waits", hits() == ['more'], hits())
time.sleep(2.2)

click(38, 478); time.sleep(3.2)
check('a late file from another site is stopped, though control may be over by then', LATE and not [f for d in ('/Downloads', '') if os.path.isdir(home + d) for f in os.listdir(home + d) if 'late' in f], (LATE, note()))
if not control():
    c.call('navigate', url=URL); time.sleep(1.8)
    h.js("document.getElementById('ask').click();1")
    wait_until(yes, 6); time.sleep(1.2); press(yes()); wait_until(control, 5); time.sleep(2.4)

click(160, 348); time.sleep(1.8)
check('on another site control is over', 'localhost' in c.js('location.host') and not control(), c.js('location.host'))
click(85, 78)
check('and clicks do nothing there', c.js('document.title') == 'Other', c.js('document.title'))
c.call('navigate', url=URL + 'card'); time.sleep(1.8)
check('a page that asks for a card offers no control', h.js("String(document.getElementById('ask').disabled)") == 'true')
c.call('navigate', url=URL + 'bank'); time.sleep(1.8)
check('nor does one that calls itself a bank', h.js("String(document.getElementById('ask').disabled)") == 'true')
c.call('navigate', url='about:history'); time.sleep(1.5)
check("BrAIn's own pages are not shown", "isn't shared" in h.js("document.getElementById('pause').textContent"), h.js("document.getElementById('pause').textContent"))
c.call('navigate', url=URL); time.sleep(1.8)

# ---------------------------------------------------------------- the end

at, n = find((255, 154, 164), wx + ww // 2, wy + 4, ww // 2, 38, 30)
check('Stop is in the toolbar the whole time', n > 20, n)
press(at)
check('one press ends it for both', bool(wait_until(lambda: 'is over' in h.js("document.getElementById('overTitle').textContent"), 5)))
time.sleep(0.8); desk('help-8-over')
check('the frame is gone', not teal_frame())
h.call('navigate', url='about:blank'); h.call('navigate', url=link)
wait_until(lambda: h.js("document.querySelector('[data-step=name]')&&!document.querySelector('[data-step=name]').hidden") == 'true', 6)
h.call('type', element='#name', text='Nino'); h.call('click', element='#join button')
def shown(): return h.js("[...document.querySelectorAll('[data-step]')].filter(e=>!e.hidden).map(e=>e.dataset.step+': '+e.innerText.slice(0,120)).join()+' room:'+!document.getElementById('room').hidden")
check('the link works only once', bool(wait_until(lambda: any(w in h.js("document.getElementById('overTitle').textContent") for w in ('no longer works', 'has been used')), 8)), shown())
readable = [(w, relay.SEEN[max(0, relay.SEEN.find(w) - 12):][:40]) for w in (b'Tbilisi', b'Nino', b'JFIF', b'\xff\xd8\xff\xe0', b'"t":', b'127.0.0.1') if w in relay.SEEN]
check('nothing readable passed the relay', len(relay.SEEN) > 50000 and not readable, (len(relay.SEEN), readable))

# ---------------------------------------------------------------- a relay that puts someone else in the friend's place

press((wx + ww // 2, wy + 400)); time.sleep(0.5)
sh('xdotool key ctrl+k'); time.sleep(0.8); sh('xdotool type --delay 40 "get help"'); time.sleep(0.8); sh('xdotool key Down Return')
press(wait_until(yes, 8)); time.sleep(0.8)
link2 = sh("python3 -c \"import gi;gi.require_version('Gtk','3.0');from gi.repository import Gtk,Gdk;print(Gtk.Clipboard.get(Gdk.SELECTION_CLIPBOARD).wait_for_text())\" 2>/dev/null")
check('another session has another link', link2.startswith(HELP + '#') and link2 != link)
h.call('navigate', url='about:blank'); h.call('navigate', url=link2); time.sleep(1.2)
h.call('type', element='#name', text='Nino'); h.call('click', element='#join button')
wait_until(lambda: re.sub(r'\D', '', h.js("document.getElementById('code').textContent")), 8); time.sleep(1.2)
press(wait_until(yes, 6))
check('the friend is in again', bool(wait_until(lambda: h.js("String(document.getElementById('room').hidden)") == 'false', 6)))
time.sleep(1.5); relay.impostor(); time.sleep(1.2); desk('help-9-impostor')
check('a guest who appears in their place ends the session', not teal_frame() and bool(wait_until(lambda: h.js("String(document.querySelector('[data-step=over]').hidden)") == 'false', 5)))
h.close(); c.close()
finish()
