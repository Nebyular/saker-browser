# Files for DownloadServerTests, SavedDownloadsTests and PDFHelperTests: redirects, a slow file that can be resumed, a PDF and one without end.
import sys, time, re, hashlib
from http.server import ThreadingHTTPServer, BaseHTTPRequestHandler
BIG = hashlib.sha256(b"x").digest() * (41943040 // 32)
def pdf():
    parts = [b"<</Type/Catalog/Pages 2 0 R>>", b"<</Type/Pages/Kids[3 0 R]/Count 1>>", b"<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]>>"]
    out, places = b"%PDF-1.4\n", []
    for n, part in enumerate(parts, 1): places.append(len(out)); out += b"%d 0 obj%s endobj\n" % (n, part)
    start = len(out)
    out += b"xref\n0 4\n0000000000 65535 f \n" + b"".join(b"%010d 00000 n \n" % p for p in places)
    return out + b"trailer<</Size 4/Root 1 0 R>>\nstartxref\n%d\n%%%%EOF\n" % start
class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *a): print(self.command, self.path, self.headers.get("Range"), flush=True)
    def send(self, code, body, **h):
        self.send_response(code)
        for k, v in h.items(): self.send_header(k.replace("_", "-"), v)
        self.send_header("Content-Length", str(len(body))); self.end_headers()
        for i in range(0, len(body), 65536):
            self.wfile.write(body[i:i+65536])
            if len(body) > 1 << 20: time.sleep(0.005)
    def do_GET(self):
        p = self.path
        try:
            if p == "/redirect": self.send(302, b"", Location="/final.txt")
            elif p == "/to-http": self.send(302, b"", Location="http://plain.invalid/secret")
            elif p == "/final.txt": self.send(200, b"hello\n", Content_Type="application/octet-stream")
            elif p == "/empty.txt": self.send(200, b"", Content_Type="application/octet-stream")
            elif p == "/slow":
                r = re.match(r"bytes=(\d+)-", self.headers.get("Range") or "")
                h = dict(Content_Type="application/octet-stream", ETag='"v1"', Accept_Ranges="bytes", Content_Disposition='attachment; filename="slow.bin"')
                if r:
                    o = int(r[1]); self.send(206, BIG[o:], Content_Range=f"bytes {o}-{len(BIG)-1}/{len(BIG)}", **h)
                else: self.send(200, BIG, **h)
            elif p == "/a.pdf": self.send(200, pdf(), Content_Type="application/pdf")
            elif p == "/endless.pdf":
                self.send_response(200); self.send_header("Content-Type", "application/pdf"); self.send_header("Cache-Control", "no-store")
                self.send_header("Transfer-Encoding", "chunked"); self.end_headers()
                for _ in range(3000):
                    self.wfile.write(b"10000\r\n" + b"%" * 65536 + b"\r\n"); time.sleep(0.005)
            else: self.send(404, b"")
        except (BrokenPipeError, ConnectionResetError): self.close_connection = True
if __name__ == "__main__":
    print(hashlib.sha256(BIG).hexdigest(), flush=True)
    ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), H).serve_forever()
