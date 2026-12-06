import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import subprocess
import sys
import tempfile
from threading import Thread


driver = Path(sys.argv[1]).resolve()
calls = []
text = "A synthetic reply for the Mac test."
expected_payload = {"model": "kokoro", "voice": "af_heart", "input": text, "response_format": "pcm"}


class Provider(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        calls.append((self.path, self.headers.get("Authorization"), body))
        if self.path == "/redirect":
            self.send_response(307)
            self.send_header("Location", f"http://127.0.0.1:{self.server.server_port}/unexpected")
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        mime = "application/json" if self.path == "/json" else "audio/pcm"
        payload = b'{"status":"ok"}' if mime == "application/json" else bytes(3 if self.path == "/partial" else 4800)
        self.send_response(200)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)


with ThreadingHTTPServer(("127.0.0.1", 0), Provider) as server, tempfile.TemporaryDirectory() as work:
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        settings = Path(work) / ".env.local"
        base = (
            "OPENAI_API_KEY=sk-unused-synthetic-key\n"
            "REPLY_READER_SPEECH_MODEL=kokoro\n"
            "REPLY_READER_SPEECH_VOICE=af_heart\n"
        )
        for route, key in [("audio", ""), ("redirect", "synthetic-provider-key"), ("json", ""), ("partial", "")]:
            address = f"http://127.0.0.1:{server.server_port}/{route}"
            settings.write_text(base + f"REPLY_READER_SPEECH_URL={address}\nREPLY_READER_SPEECH_API_KEY={key}\n", encoding="utf-8")
            subprocess.run([driver, settings, route], timeout=12, check=True)
    finally:
        server.shutdown()
        thread.join()

assert calls == [
    ("/audio", None, expected_payload),
    ("/redirect", "Bearer synthetic-provider-key", expected_payload),
    ("/json", None, expected_payload),
    ("/partial", None, expected_payload),
], "The requests should include only the chosen provider credentials and synthetic text."
print("PASS: macOS contacted a loopback speech endpoint and decoded its PCM. Redirect, JSON and incomplete audio were rejected.")
