"""Profiles: each one is a separate person with its own sign-ins, passwords, history, scripts, settings and colour, in a window of its own.

about:profiles makes "Work" with real clicks and typing; it opens as a second BrAIn window (its own process, control socket and
folder ~/.local/share/BrAIn/profiles/<id>, its own WebKitGTK data). A cookie set in one profile is never sent from the other, and
Work's survives Work being closed and opened again. Work's toolbar and pages take its colour, and its window title names it. Renaming
Work in the main window reaches Work's open window at once. `brain profiles` lists them and `brain --profile <name> …` talks to the
right one. A profile can't be deleted while it is open; deleting it takes its folders away. A web page can do none of this.
"""
import json, shutil

from mcp import *

ROOT = os.path.expanduser('~/.local/share/BrAIn')
CACHE = os.path.expanduser('~/.cache/BrAIn')
os.makedirs(ROOT, exist_ok=True)
open(ROOT + '/belt.json', 'w').write('{"mode":"auto"}')  # the agent's click on Delete below must not wait for an answer


def plist():
    try:
        return json.load(open(ROOT + '/profiles.json'))['profiles']
    except Exception:
        return []


def brain(*a):
    r = subprocess.run(['/app/BrAIn', *a], capture_output=True, text=True, timeout=90)
    return (r.stdout + r.stderr).strip()


def titles():
    return sh("for w in $(xdotool search --onlyvisible --class BrAIn); do xdotool getwindowname $w; done").splitlines()


def echo(c):
    c.call('navigate', url=SITE + '/echo-cookies')
    time.sleep(0.6)
    return c.js("document.getElementById('c').textContent")


def state(c):
    return json.loads(c.js("JSON.stringify({ph:__brainState.ph,n:__brainState.pf&&__brainState.pf.n,c:(__brainState.pfs||[]).length})"))


start_site()
c = MCP(['--no-fullscreen'])
time.sleep(4)
c.call('navigate', url='about:profiles')
time.sleep(1.5)
L = json.loads(c.js("JSON.stringify(window.__brainProfData.list)"))
check('about:profiles: only the main profile, named Personal', [(p['name'], p['main'], p['cur']) for p in L] == [('Personal', True, True)], L)

c.call('click', element='#nn')
c.call('type', element='#nn', text='Work')
c.call('click', element='#nb')
pl = wait_until(lambda: len(plist()) == 2 and plist(), 15)
check('Create and open: profiles.json lists Work', bool(pl) and pl[1]['name'] == 'Work', pl)
wid = pl[1]['id'] if pl else 'none'
WDIR = f'{ROOT}/profiles/{wid}'
check('...with a folder of its own, private to the user', os.path.isdir(WDIR) and (os.stat(WDIR).st_mode & 0o777) == 0o700,
      oct(os.stat(WDIR).st_mode & 0o777) if os.path.isdir(WDIR) else 'missing')
up = wait_until(lambda: 'Work  — open' in brain('profiles'), 40)
check('Work opens as a second BrAIn (`brain profiles`: both open)', up, brain('profiles'))
two = wait_until(lambda: len(titles()) == 2 and titles(), 20) or titles()
desk('28-two-windows')
check('two windows on screen, each titled with its profile', any(t.endswith('BrAIn · Work') for t in two) and any(t.endswith('BrAIn · Personal') for t in two), two)
time.sleep(2)
W = MCP(['--profile', 'Work', 'mcp'], err='/tmp/brain-work.err')

# cookies
c.call('navigate', url=SITE + '/cookie')
W.call('navigate', url=SITE + '/two.html')
time.sleep(0.6)
W.js("document.cookie='w=1; max-age=3600; path=/'; 1")
cm, cw = echo(c), echo(W)
check('the main profile sends its own cookies and not Work\'s', 'vis=2' in cm and 'w=1' not in cm, cm)
check('Work sends its own and not the main profile\'s', cw.strip() == 'w=1', cw)
check("Work's web data is in its own folder", os.path.isdir(WDIR + '/webkit') and os.path.isdir(ROOT + '/webkit'))

# history and site scripts
W.request('tools/call', {'name': 'userscript_create', 'arguments': {'name': 'Work only', 'matches': ['127.0.0.1'], 'js': 'document.title += " [w]";'}})
time.sleep(3)
uw = open(WDIR + '/userscripts.json').read() if os.path.exists(WDIR + '/userscripts.json') else ''
um = open(ROOT + '/userscripts.json').read() if os.path.exists(ROOT + '/userscripts.json') else ''
check("a site script made in Work is Work's", 'Work only' in uw and 'Work only' not in um)
hm = open(ROOT + '/history.json').read() if os.path.exists(ROOT + '/history.json') else ''
hw = open(WDIR + '/history.json').read() if os.path.exists(WDIR + '/history.json') else ''
check('history is per profile', '/cookie' in hm and '/two.html' not in hm and '/two.html' in hw and '/cookie"' not in hw, (len(hm), len(hw)))

# colour
W.call('navigate', url='about:newtab')
time.sleep(1.2)
s = state(W)
check("Work's toolbar knows it is Work, in its colour (blue)", s == {'ph': 212, 'n': 'Work', 'c': 2}, s)
check("...and its new tab page is blue", W.js("getComputedStyle(document.documentElement).getPropertyValue('--h').trim()") == '212')
sh(f"xdotool windowactivate --sync $(xdotool search --onlyvisible --name 'BrAIn · Work' | head -1)")
time.sleep(1.5)
desk('28-work-newtab')
check("Work's new tab says AI apps connect to the main profile (no Connect button)",
      W.js("document.getElementById('mcpt').textContent+'|'+document.getElementById('mcpb').hidden") == 'AI apps connect to Personal, your main profile|true',
      W.js("document.getElementById('mcpt').textContent"))
c.call('navigate', url='about:newtab')
time.sleep(1)
check('the main profile keeps its own colour', c.js("getComputedStyle(document.documentElement).getPropertyValue('--h').trim()") == '24')

# rename Work from the main window while Work is open
c.call('navigate', url='about:profiles')
time.sleep(1.5)
c.call('click', element=f'[data-a="ren"][data-i="{wid}"]')
time.sleep(0.4)
c.call('type', element='#ren', text='Client work')
c.call('press_key', key='Enter')
check('renamed from the main window', wait_until(lambda: [p for p in plist() if p['name'] == 'Client work'], 8), plist())
s = wait_until(lambda: (lambda v: v if v['n'] == 'Client work' else None)(state(W)), 8) or state(W)
check("...and Work's open window follows at once", s['n'] == 'Client work', s)
t = wait_until(lambda: [x for x in titles() if x.endswith('BrAIn · Client work')], 8)
check('...its window title too', t, titles())
check('`brain --profile "client work"` (any case) talks to Work', '/two.html' in brain('--profile', 'client work', 'tabs') or 'New Tab' in brain('--profile', 'client work', 'tabs'),
      brain('--profile', 'client work', 'tabs')[:200])
check('an unknown profile is refused', 'no profile named' in brain('--profile', 'Nope', 'status'))

# Work's cookie survives closing and opening it again
W.close()
c.call('navigate', url='about:profiles')
time.sleep(1.5)
check("Delete is disabled while Work is open", c.js(f"String(document.querySelector('[data-a=\"del\"][data-i=\"{wid}\"]').disabled)") == 'true')
brain('--profile', wid, 'stop')
check('`brain --profile <id> stop` closes Work', wait_until(lambda: len(titles()) == 1, 20), titles())
brain('--profile', wid, 'start')
check('...`brain --profile <id> start` opens it again', wait_until(lambda: len(titles()) == 2, 30), titles())
W = MCP(['--profile', wid, 'mcp'], err='/tmp/brain-work2.err')
cw = echo(W)
check("Work's cookie is still there after closing and reopening it", 'w=1' in cw and 'vis' not in cw, cw)
W.close()
brain('--profile', wid, 'stop')
wait_until(lambda: len(titles()) == 1, 20)

# delete
had_cache = os.path.isdir(f'{CACHE}/profiles/{wid}')
c.call('navigate', url='about:profiles')
time.sleep(1.5)
c.call('click', element=f'[data-a="del"][data-i="{wid}"]')
time.sleep(0.4)
desk('28-delete-confirm')
c.call('click', element='[data-a="yesdel"]')
check('deleted: gone from the list', wait_until(lambda: len(plist()) == 1, 10), plist())
check('...its folder is gone', wait_until(lambda: not os.path.exists(WDIR), 10))
check('...and its cache', not os.path.exists(f'{CACHE}/profiles/{wid}'), f'had a cache: {had_cache}')
check("the main profile's cookies are untouched", 'vis=2' in echo(c))

# a web page can't
c.call('navigate', url=SITE + '/index.html')
time.sleep(1)
c.js("""['profadd:{"n":"Evil"}','profopen:main','profdel:main','profset:{"i":"main","n":"Hacked"}'].forEach(function(m){
  try{window.external.sendMessage('brain:'+m)}catch(e){}
  try{window.webkit.messageHandlers.photinointerop.postMessage('brain:'+m)}catch(e){}}); 1""")
time.sleep(3)
pl = plist()
check('a web page sending the profile commands changes nothing', len(pl) == 1 and pl[0]['name'] == 'Personal', pl)
check('...and opens no window', len(titles()) == 1, titles())

c.close()
belt_default()
finish()
