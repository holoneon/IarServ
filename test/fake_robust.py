"""Minimal Robust asset service: GET /assets/{id} -> AssetBase XML, /assets/{id}/metadata. Reads the iartest DB via mysql CLI."""
import base64, http.server, subprocess, sys, re

def lookup(aid):
    if not re.fullmatch(r"[0-9a-f-]{36}", aid): return None
    out = subprocess.run(["mysql", "-uroot", "iartest", "-N", "-B", "-e",
                          f"select assetType, hex(data) from assets where id='{aid}'"], capture_output=True, text=True).stdout.strip()
    if not out: return None
    t, h = out.split("\t")
    return int(t), bytes.fromhex(h)

class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        m = re.fullmatch(r"/assets/([0-9a-f-]{36})(/metadata)?", self.path)
        a = lookup(m.group(1)) if m else None
        if a is None:
            self.send_response(404); self.send_header("Content-Length", "0"); self.end_headers(); return
        t, data = a
        body = (f'<?xml version="1.0" encoding="utf-8"?><AssetBase xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">'
                + ("" if m.group(2) else f"<Data>{base64.b64encode(data).decode()}</Data>")
                + f"<FullID><Guid>{m.group(1)}</Guid></FullID><ID>{m.group(1)}</ID><Name>n</Name><Description />"
                f"<Type>{t}</Type><Local>false</Local><Temporary>false</Temporary></AssetBase>").encode()
        self.send_response(200); self.send_header("Content-Type", "text/xml"); self.send_header("Content-Length", str(len(body)))
        self.end_headers(); self.wfile.write(body)

http.server.ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), H).serve_forever()
