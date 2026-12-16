"""A stand-in for brain.gtgroup.dev in the "Get help" test: the helper's page (website/help, as it is in the repository) and a small
relay that joins two WebSockets with the messages of relay/Relay.cs. The real relay has tests of its own (relay/tests).

It keeps every byte it passes on in `SEEN`, so a test can look for things that must never be readable on the way.
"""
import base64, hashlib, http.server, json, os, socketserver, struct, threading

SEEN = bytearray()
ROOMS = {}
LOCK = threading.Lock()
TYPES = {'.html': 'text/html', '.js': 'application/javascript', '.css': 'text/css', '.png': 'image/png'}


class Socket:
    def __init__(self, handler):
        self.r, self.w, self.lock, self.peer, self.locked = handler.rfile, handler.wfile, threading.Lock(), None, False

    def read(self):
        """(opcode, payload) of the next whole message, or None when it is over."""
        data, kind = b'', 0
        while True:
            h = self.r.read(2)
            if len(h) < 2: return None
            fin, op, n = h[0] & 128, h[0] & 15, h[1] & 127
            if n == 126: n = struct.unpack('>H', self.r.read(2))[0]
            elif n == 127: n = struct.unpack('>Q', self.r.read(8))[0]
            mask = self.r.read(4) if h[1] & 128 else b''
            body = self.r.read(n)
            if mask:
                key = int.from_bytes((mask * (n // 4 + 1))[:n], 'big')
                body = (int.from_bytes(body, 'big') ^ key).to_bytes(n, 'big') if n else b''
            if op == 8: return None
            if op == 9: self.send(body, 10); continue
            if op == 10: continue
            data += body; kind = op or kind
            if fin: return kind, data

    def send(self, body, op=1):
        n = len(body)
        head = bytes([128 | op]) + (bytes([n]) if n < 126 else b'\x7e' + struct.pack('>H', n) if n < 65536 else b'\x7f' + struct.pack('>Q', n))
        try:
            with self.lock: self.w.write(head + body); self.w.flush()
        except OSError: pass

    def say(self, **m): self.send(json.dumps(m).encode())


def impostor():
    """What a dishonest relay would try: tell the host that a new guest is there, in the place of the one it let in."""
    with LOCK: hosts = list(ROOMS.values())
    for host in hosts: host.say(t='peer')


class H(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, *a): pass

    def do_GET(self):
        path = self.path.split('?')[0]
        if path == '/help/ws': return self.ws()
        if path == '/help/': path = '/help/index.html'
        f = os.path.normpath('/website' + path)
        if not f.startswith(('/website/help/', '/website/assets/')) or not os.path.isfile(f): return self.send_error(404)
        body = open(f, 'rb').read()
        self.send_response(200); self.send_header('Content-Type', TYPES.get(os.path.splitext(f)[1], 'text/plain')); self.send_header('Content-Length', str(len(body)))
        self.end_headers(); self.wfile.write(body)

    def ws(self):
        key = base64.b64encode(hashlib.sha1((self.headers['Sec-WebSocket-Key'] + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').encode()).digest()).decode()
        self.send_response(101); self.send_header('Upgrade', 'websocket'); self.send_header('Connection', 'Upgrade'); self.send_header('Sec-WebSocket-Accept', key); self.end_headers()
        self.close_connection = True
        me = Socket(self); hello = me.read()
        if not hello: return
        hello = json.loads(hello[1]); room = hello['room']
        with LOCK:
            host = ROOMS.get(room)
            if hello['r'] == 'host': ROOMS[room] = me
            elif host is None: return me.say(t='no', why='none')
            elif host.peer or host.locked: return me.say(t='no', why='taken')
            else: host.peer, me.peer = me, host
        if hello['r'] == 'host': me.say(t='ok')
        else: me.say(t='peer'); host.say(t='peer')
        while (m := me.read()):
            if m[0] == 1 and hello['r'] == 'host':
                t = json.loads(m[1]).get('t')
                if t == 'lock': me.locked = True
                if t == 'drop' and me.peer: me.peer.say(t='drop'); me.peer.peer = None; me.peer = None
            elif m[0] == 2 and me.peer:
                SEEN.extend(m[1]); me.peer.send(m[1], 2)
        with LOCK:
            if hello['r'] == 'host': ROOMS.pop(room, None)
            if me.peer: me.peer.say(t='gone'); me.peer.peer = None


class S(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True; allow_reuse_address = True


def start(port=8790):
    threading.Thread(target=S(('127.0.0.1', port), H).serve_forever, daemon=True).start()
    return f'http://127.0.0.1:{port}/help/'
