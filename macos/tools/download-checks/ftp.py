# For FTPProxyTests: a small read-only FTP server, and a SOCKS5 proxy that alone knows only-by-proxy.test.
import socket, socketserver, sys, threading, hashlib
DATA = b"".join(hashlib.sha256(str(i).encode()).digest() for i in range(9375))
class FTP(socketserver.StreamRequestHandler):
    def say(self, t): self.wfile.write((t + "\r\n").encode())
    def data(self, body):
        c, _ = self.p.accept(); self.say("150 ok"); c.sendall(body); c.close(); self.p.close(); self.say("226 done")
    def handle(self):
        rest = 0; self.say("220 hi")
        for line in self.rfile:
            c, _, a = line.decode().strip().partition(" "); c = c.upper()
            if c == "USER": self.say("230 in")
            elif c == "PWD": self.say('257 "/"')
            elif c in ("TYPE", "CWD", "OPTS"): self.say("200 ok")
            elif c == "FEAT": self.wfile.write(b"211-F\r\n MLST type*;size*;\r\n SIZE\r\n REST STREAM\r\n211 End\r\n")
            elif c in ("EPSV", "PASV"):
                self.p = socket.create_server(("127.0.0.1", 0)); n = self.p.getsockname()[1]
                self.say(f"229 ok (|||{n}|)" if c == "EPSV" else f"227 ok (127,0,0,1,{n>>8},{n&255})")
            elif c == "SIZE": self.say(f"213 {len(DATA)}")
            elif c == "MDTM": self.say("213 20260101000000")
            elif c == "REST": rest = int(a); self.say("350 ok")
            elif c == "MLSD": self.data(b"type=file;size=300000; f.bin\r\n")
            elif c == "LIST": self.data(b"-rw-r--r-- 1 a a 300000 Jan 01 2026 f.bin\r\n")
            elif c == "RETR": self.data(DATA[rest:]); rest = 0
            elif c == "QUIT": self.say("221 bye"); return
            else: self.say("502 no")
class Socks(socketserver.BaseRequestHandler):
    def handle(self):
        s = self.request; n = s.recv(2)[1]; s.recv(n); s.sendall(b"\5\0")
        t = s.recv(4)[3]
        host = s.recv(s.recv(1)[0]).decode() if t == 3 else socket.inet_ntoa(s.recv(4)) if t == 1 else socket.inet_ntop(socket.AF_INET6, s.recv(16))
        port = int.from_bytes(s.recv(2), "big"); print("socks", host, flush=True)
        o = socket.create_connection(("127.0.0.1", port)); s.sendall(b"\5\0\0\1\0\0\0\0\0\0")
        def pipe(a, b):
            try:
                while d := a.recv(65536): b.sendall(d)
                b.shutdown(1)
            except OSError: pass
        t = threading.Thread(target=pipe, args=(o, s)); t.start(); pipe(s, o); t.join()
class S(socketserver.ThreadingTCPServer): allow_reuse_address = True; daemon_threads = True
threading.Thread(target=S(("127.0.0.1", int(sys.argv[1])), FTP).serve_forever, daemon=True).start()
S(("127.0.0.1", int(sys.argv[2])), Socks).serve_forever()
