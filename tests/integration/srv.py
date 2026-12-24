#!/usr/bin/env python3
# Range-capable static server with fault modes, for the plugin review rig.
#   /f/<name>            plain file (Range supported)
#   /stall/<bytes>/<name> serves up to <bytes> total offset, then holds the socket open silently
#   /slow/<kbps>/<name>  rate-limited
import http.server, os, sys, time, socketserver, re
ROOT = sys.argv[1]; PORT = int(sys.argv[2]); BIND = sys.argv[3] if len(sys.argv) > 3 else '0.0.0.0'
class H(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    def log_message(self, f, *a):
        sys.stderr.write("%s %s %s\n" % (time.strftime('%H:%M:%S'), self.headers.get('Range','-'), f % a)); sys.stderr.flush()
    def do_HEAD(self): self.do_GET(head=True)
    def do_GET(self, head=False):
        parts = self.path.split('?')[0].strip('/').split('/')
        mode = parts[0]; stall_at = None; kbps = None
        if mode == 'f': name = parts[1]
        elif mode == 'stall': stall_at = int(parts[1]); name = parts[2]
        elif mode == 'slow': kbps = int(parts[1]); name = parts[2]
        else: self.send_error(404); return
        p = os.path.join(ROOT, os.path.basename(name))
        if not os.path.isfile(p): self.send_error(404); return
        size = os.path.getsize(p); start, end = 0, size - 1
        rng = self.headers.get('Range'); m = re.match(r'bytes=(\d+)-(\d*)', rng or '')
        if m:
            start = int(m.group(1)); end = int(m.group(2)) if m.group(2) else size - 1; end = min(end, size - 1)
            if start >= size: self.send_response(416); self.send_header('Content-Range', 'bytes */%d' % size); self.send_header('Content-Length','0'); self.end_headers(); return
            self.send_response(206); self.send_header('Content-Range', 'bytes %d-%d/%d' % (start, end, size))
        else: self.send_response(200)
        self.send_header('Accept-Ranges', 'bytes'); self.send_header('Content-Type', 'video/mp4')
        self.send_header('Content-Length', str(end - start + 1)); self.end_headers()
        if head: return
        with open(p, 'rb') as f:
            f.seek(start); pos = start
            while pos <= end:
                if stall_at is not None and pos >= stall_at:
                    time.sleep(3600); return
                n = min(16384, end - pos + 1)
                if stall_at is not None: n = min(n, max(1, stall_at - pos))
                b = f.read(n)
                if not b: break
                try: self.wfile.write(b); self.wfile.flush()
                except Exception: return
                pos += len(b)
                if kbps: time.sleep(len(b) / (kbps * 125.0))
class S(socketserver.ThreadingMixIn, http.server.HTTPServer): daemon_threads = True
S((BIND, PORT), H).serve_forever()
