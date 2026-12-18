"""Connect your AI: the new tab page's one-click button adds BrAIn's MCP server to every AI app found, and Choose turns one on or off.

With no AI app the pill only says the MCP server is ready. With Claude Desktop (~/.config/Claude, the layout of the community Linux
builds) and Claude Code (a stand-in `claude` command in ~/.local/bin) it offers "Connect to Claude"; with Codex (~/.codex) and Devin
Desktop (~/.config/devin) as well, "Connect your AI". One click writes each app's settings (Claude Code through
`claude mcp add --scope user brain -- /app/BrAIn mcp`; Codex's config.toml keeping what was there). Choose lists the apps with a switch
each: switching Devin off takes out only BrAIn's entry; Antigravity CLI (~/.gemini/config, not the Gemini CLI's ~/.gemini) keeps its other servers and keys. The entry written is then used the way the apps would: `/app/BrAIn mcp`
attaches to the BrAIn that is open and sees its tabs. A settings file that is not JSON is left alone, and a web page cannot make BrAIn
change anything.
"""
import json, stat

from mcp import *

HOME = os.path.expanduser('~')
DCFG = f'{HOME}/.config/Claude/claude_desktop_config.json'
CODEX = f'{HOME}/.codex/config.toml'
DEVIN = f'{HOME}/.config/devin/mcp_config.json'
AGY = f'{HOME}/.gemini/config/mcp_config.json'
CLI = f'{HOME}/.local/bin/claude'
CALLS = f'{HOME}/claude-calls.log'

CODEX0 = 'model = "o3"\n\n[mcp_servers.other]\ncommand = "/bin/echo"\nargs = ["hi"]\n'
CODEX1 = CODEX0 + '\n[mcp_servers.brain]\ncommand = "/app/BrAIn"\nargs = ["mcp"]\nstartup_timeout_sec = 30\n'

FAKE_CLI = """#!/usr/bin/env python3
import json, os, sys
home = os.path.expanduser('~')
open(os.path.join(home, 'claude-calls.log'), 'a').write(json.dumps(sys.argv[1:]) + '\\n')
p = os.path.join(home, '.claude.json')
d = json.load(open(p)) if os.path.exists(p) else {}
a = sys.argv[1:]
if a[:2] == ['mcp', 'add']:
    i = a.index('--')
    d.setdefault('mcpServers', {})[a[4]] = {'type': 'stdio', 'command': a[i + 1], 'args': a[i + 2:], 'env': {}}
json.dump(d, open(p, 'w'), indent=2)
print('Added stdio MCP server')
"""


def pill(c):
    return c.js("(function(){var $=function(i){return document.getElementById(i)};return $('mcp').className+'|'+$('mcpt').textContent+'|'"
                "+($('mcpc').hidden?'':$('mcpc').textContent)+'|'+($('mcpb').hidden?'nobtn':'btn:'+$('mcpb').textContent)})()")


def rows(c):
    return json.loads(c.js("JSON.stringify([].map.call(document.querySelectorAll('#ail .sw'),function(s){"
                           "return [s.getAttribute('data-id'),s.getAttribute('aria-checked'),s.closest('.ar').querySelector('.an span').textContent]}))"))


def home(c):
    c.call('navigate', url='about:newtab')
    time.sleep(1.5)
    return pill(c)


def settle(c):
    return wait_until(lambda: (lambda s: s if 'Connecting' not in s and 'Working' not in c.js("document.getElementById('ail').textContent") else '')(pill(c)), 15) or pill(c)


def jload(p):
    return json.load(open(p)) if os.path.exists(p) else {}


c = MCP(['--no-fullscreen'])
time.sleep(4)

s = home(c)
check('no AI app: the pill only says the MCP server is ready', s == 'hn|MCP server ready · connect any client over stdio||nobtn', s)

os.makedirs(os.path.dirname(DCFG), exist_ok=True)
os.makedirs(os.path.dirname(CLI), exist_ok=True)
open(CLI, 'w').write(FAKE_CLI)
os.chmod(CLI, 0o755)
s = home(c)
check('Claude Desktop and Claude Code found: Connect to Claude', s == 'hn off|Let Claude Desktop and Claude Code use this browser|Choose|btn:Connect to Claude', s)

os.makedirs(os.path.dirname(CODEX), exist_ok=True)
open(CODEX, 'w').write(CODEX0)
os.makedirs(os.path.dirname(DEVIN), exist_ok=True)
s = home(c)
check('with Codex and Devin Desktop too: Connect your AI', s == 'hn off|Let Claude Desktop, Claude Code and 2 more use this browser|Choose|btn:Connect your AI', s)
c.call('click', element='#mcpc')
time.sleep(0.6)
r = rows(c)
check('Choose lists the 4 apps found, all off', [x[0] for x in r] == ['claude-desktop', 'claude-code', 'codex', 'devin'] and all(x[1] == 'false' for x in r), r)
desk('27-choose')
c.call('press_key', key='Escape')
time.sleep(0.3)

c.call('click', element='#mcpb')
s = settle(c)
desk('27-connected')
check('one click connects all 4', s.startswith('hn|Connected to Claude Desktop, Claude Code and 2 more · reopen'), s)
d = jload(DCFG)
check("Claude Desktop's settings run `/app/BrAIn mcp`", d == {'mcpServers': {'brain': {'command': '/app/BrAIn', 'args': ['mcp']}}}, d)
check('...in a file only the user can read', os.path.exists(DCFG) and stat.S_IMODE(os.stat(DCFG).st_mode) == 0o600)
calls = [json.loads(l) for l in open(CALLS)] if os.path.exists(CALLS) else []
check('Claude Code: `claude mcp add --scope user brain -- /app/BrAIn mcp`', calls == [['mcp', 'add', '--scope', 'user', 'brain', '--', '/app/BrAIn', 'mcp']], calls)
t = open(CODEX).read()
check("Codex's config.toml: a [mcp_servers.brain] table added, the rest kept as it was", t == CODEX1, repr(t))
d = jload(DEVIN)
check("Devin Desktop's mcp_config.json", d == {'mcpServers': {'brain': {'command': '/app/BrAIn', 'args': ['mcp']}}}, d)

s = home(c)
check('the next new tab shows them connected, with Manage', s == 'hn|Connected to Claude Desktop, Claude Code and 2 more|Manage|nobtn', s)
c.call('click', element='#mcpc')
time.sleep(0.5)
c.call('click', element='#ail .sw[data-id="devin"]')
s = settle(c)
d = jload(DEVIN)
check("switching Devin Desktop off takes BrAIn out of its settings", d == {'mcpServers': {}}, d)
c.call('click', element='#ail .sw[data-id="codex"]')
s = settle(c)
check("switching Codex off puts its config.toml back as it was", open(CODEX).read() == CODEX0, repr(open(CODEX).read()))
check('apps switched off are not offered again', s == 'hn|Connected to Claude Desktop and Claude Code|Manage|nobtn', s)

# the entry as the apps would use it: it attaches to this BrAIn and sees the same tabs
mine = c.call('tabs')
other = MCP(['mcp'], err='/tmp/brain-bridge.err')
seen = other.call('tabs')
check('`/app/BrAIn mcp` attaches to the open BrAIn (same tabs)', seen == mine, seen[:160])
other.close()

# a settings file that is not JSON is left alone
open(DEVIN, 'w').write('{ "mcpServers": ')
before = open(DEVIN).read()
home(c)
c.call('click', element='#mcpc')
time.sleep(0.5)
c.call('click', element='#ail .sw[data-id="devin"]')
s = settle(c)
r = {x[0]: x for x in rows(c)}
check("a settings file that isn't JSON is left alone, and the app's row says so", "isn't plain JSON" in r['devin'][2] and open(DEVIN).read() == before, r['devin'])
check('...and so does the pill', 'left it alone' in s and s.endswith('btn:Try again'), s)
c.call('press_key', key='Escape')
time.sleep(0.3)
c.call('click', element='#mcpb')
settle(c)
check('Try again leaves Codex alone: it was switched off', open(CODEX).read() == CODEX0, repr(open(CODEX).read()))

# Antigravity CLI (Google's successor to the Gemini CLI): ~/.gemini alone is the Gemini CLI's folder, ~/.gemini/config is Antigravity's.
# Its mcp_config.json keeps its other servers and its top-level keys (permissions) when BrAIn goes in and out.
AGY0 = {'mcpServers': {'other': {'serverUrl': 'https://example.com/mcp'}}, 'permissions': {'allow': ['x'], 'ask': [], 'deny': []}}
os.makedirs(f'{HOME}/.gemini', exist_ok=True)
open(f'{HOME}/.gemini/settings.json', 'w').write('{}\n')
home(c)
c.call('click', element='#mcpc')
time.sleep(0.5)
ids = [x[0] for x in rows(c)]
check("~/.gemini alone is the Gemini CLI: listed as that, not as Antigravity", 'gemini' in ids and 'antigravity' not in ids, ids)
os.makedirs(os.path.dirname(AGY), exist_ok=True)
json.dump(AGY0, open(AGY, 'w'), indent=2)
home(c)
c.call('click', element='#mcpc')
time.sleep(0.5)
r = {x[0]: x for x in rows(c)}
check('with ~/.gemini/config: Antigravity CLI is listed, off', r.get('antigravity', [None, None])[1] == 'false', r.get('antigravity'))
c.call('click', element='#ail .sw[data-id="antigravity"]')
settle(c)
d = jload(AGY)
check("switching it on adds BrAIn; the other server and the permissions block stay",
      d == {'mcpServers': {**AGY0['mcpServers'], 'brain': {'command': '/app/BrAIn', 'args': ['mcp']}}, 'permissions': AGY0['permissions']}, d)
c.call('click', element='#ail .sw[data-id="antigravity"]')
settle(c)
check("switching it off takes only BrAIn's entry out", jload(AGY) == AGY0, jload(AGY))

# a web page cannot make BrAIn change anything
os.remove(DEVIN)
os.remove(DCFG)
start_site()
c.call('navigate', url=SITE + '/index.html')
time.sleep(1)
c.js("['aiadd','aiset:devin:1','aiset:codex:1','aiset:antigravity:1'].forEach(function(m){try{window.external.sendMessage('brain:'+m)}catch(e){}"
     " try{window.webkit.messageHandlers.photinointerop.postMessage('brain:'+m)}catch(e){}}); 1")
time.sleep(3)
check('a web page sending the connect commands changes nothing', not os.path.exists(DEVIN) and not os.path.exists(DCFG) and open(CODEX).read() == CODEX0 and jload(AGY) == AGY0)
c.close()
finish()
