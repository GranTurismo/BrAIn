"""`brain mcp` as AI apps start it, with every session: it does not open BrAIn. The handshake and the tool list (saved flows included) are answered without it; the first tool call opens BrAIn, on a desktop and on a server without a display"""
import json, os, subprocess, time

from mcp import *

BRAIN = '/app/BrAIn'
STORE = os.path.expanduser('~/.local/share/BrAIn')
SERVER_ENV = {k: v for k, v in os.environ.items() if k not in ('DISPLAY', 'WAYLAND_DISPLAY')}


def status():
    r = subprocess.run([BRAIN, 'status'], capture_output=True, text=True, timeout=30, stdin=subprocess.DEVNULL)
    return r.returncode, r.stdout


def browser_processes():
    """Every BrAIn process that is not a `brain mcp` bridge."""
    return [l for l in sh('ps -eo args').split('\n') if l.startswith(BRAIN) and not l.endswith(' mcp')]


def closed():
    return status()[0] == 3 and not browser_processes()


def stop():
    subprocess.run([BRAIN, 'stop'], capture_output=True, timeout=40, stdin=subprocess.DEVNULL)
    wait_until(closed, 15)


class Bridge(MCP):
    """MCP() that also keeps the notifications."""
    def __init__(self, env=None):
        self.notes = []
        super().__init__(['mcp'], env=env, err='/tmp/brain.err')

    def _read(self):
        for line in self.p.stdout:
            try:
                m = json.loads(line)
            except Exception:
                continue
            if 'id' in m and ('result' in m or 'error' in m):
                with self.cv:
                    self.q[m['id']] = m
                    self.cv.notify_all()
            else:
                self.notes.append(m)

    def tool_list(self):
        return sorted(self.request('tools/list')['tools'], key=lambda t: t['name'])


start_site()
os.makedirs(STORE + '/flows', exist_ok=True)
json.dump({'name': 'say', 'description': 'Opens a page that says a word', 'created': 1,
           'parameters': [{'name': 'word', 'description': 'the word', 'type': 'string'}],
           'steps': [{'tool': 'browser_navigate', 'args': {'url': 'data:text/html,<title>{{word}}</title>'}}]}, open(STORE + '/flows/say.json', 'w'))

# ------------------------------------------------------------------ a session starts
check('nothing is running to start with', closed(), browser_processes())
b = Bridge()
listed = b.tool_list()
names = [t['name'] for t in listed]
check('every tool is listed while BrAIn is closed, the saved flow included', len(names) >= 72 and 'browser_navigate' in names and 'flow_say' in names, len(names))
check('ping is answered', b.request('ping') == {})
time.sleep(6)
check('six seconds later BrAIn has not opened', closed() and not window_id(), browser_processes())

idle = Bridge()
idle.tool_list()
t = time.time()
idle.close()
check('a session that never browses ends at once and leaves BrAIn closed', time.time() - t < 3 and idle.p.returncode == 0 and closed(), idle.p.returncode)

# ------------------------------------------------------------------ the first tool call
r = b.call('state', timeout=120)
check('the first tool call opens BrAIn and is answered', r.startswith('URL: '), r[:120])
check('...with a window on the desktop', wait_until(window_id, 10) != '')
check('the client is told to ask for the tools again',
      wait_until(lambda: any(n.get('method') == 'notifications/tools/list_changed' for n in b.notes), 5), [n.get('method') for n in b.notes])
check('the list from the open BrAIn is exactly the one given while it was closed', b.tool_list() == listed,
      [n for n in set(x['name'] for x in b.tool_list()) ^ set(names)])
b.call('navigate', url=SITE + '/two.html')
check('later calls drive the same browser', 'two.html' in b.call('state'))
r = b.call('flow_say', word='Pineapple')
check('the saved flow runs', not r.startswith('ERROR') and wait_until(lambda: 'Pineapple' in b.call('evaluate', script='document.title'), 5), r[:120])
b.close()
check('the session ends and BrAIn stays open', b.p.returncode == 0 and status()[0] == 0, b.p.returncode)

again = Bridge()
check('a new session joins the open BrAIn', 'Pineapple' in again.call('evaluate', script='document.title'))
stop()
again.p.wait(10)
check('closing BrAIn ends that session, as before', again.p.returncode == 0 and closed(), again.p.returncode)

# ------------------------------------------------------------------ everything written at once, then stdin closed
lines = [{'jsonrpc': '2.0', 'id': 1, 'method': 'initialize', 'params': {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 't', 'version': '1'}}},
         {'jsonrpc': '2.0', 'method': 'notifications/initialized'},
         {'jsonrpc': '2.0', 'id': 2, 'method': 'tools/call', 'params': {'name': 'browser_state', 'arguments': {}}}]
r = subprocess.run([BRAIN, 'mcp'], input=''.join(json.dumps(x) + '\n' for x in lines), capture_output=True, text=True, timeout=120)
got = {m.get('id'): m for m in (json.loads(l) for l in r.stdout.splitlines() if l.startswith('{'))}
check('a piped one-shot still gets its answer', r.returncode == 0 and 'URL: ' in json.dumps(got.get(2, {})) and got.get(1, {}).get('result') and 'brain-mcp-init' not in got,
      (r.returncode, r.stdout[-300:], r.stderr[-300:]))
stop()

# ------------------------------------------------------------------ a server without a display
s = Bridge(env={'DISPLAY': '', 'WAYLAND_DISPLAY': ''})
s.tool_list()
time.sleep(3)
check('on a server too, a session alone starts nothing', closed() and 'Xvfb :99' in sh('ps -eo args') and sh('pgrep -c Xvfb') == '1', sh('pgrep -a Xvfb'))
r = s.call('state', timeout=120)
rc, out = status()
check('the first call starts it on an invisible screen of its own', r.startswith('URL: ') and 'invisible screen' in out, out[:120])
s.close()
stop()
check('nothing is left behind', closed(), browser_processes())
finish()
