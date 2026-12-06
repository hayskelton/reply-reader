import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import plistlib
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from threading import Thread
import time

reader, fixture, trigger = (Path(value).resolve() for value in sys.argv[1:])
settings = Path.home() / "Library/Application Support/Reply Reader/.env.local"
assert not settings.exists(), "This check must run with clean app settings on a disposable Mac."
requests = []

class Server(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass
    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        requests.append((self.path, self.headers.get("Authorization"), request))
        sample = bytes(14_400)
        self.send_response(200)
        self.send_header("Content-Type", "audio/pcm")
        self.send_header("Content-Length", str(len(sample)))
        self.end_headers()
        self.wfile.write(sample)


def fixture_bundle(root, name, bundle_id):
    directory = root / f"{name}.app/Contents"
    binaries = directory / "MacOS"
    binaries.mkdir(parents=True)
    executable = binaries / "ChatFixture"
    shutil.copy2(fixture, executable)
    (directory / "Info.plist").write_bytes(plistlib.dumps({
        "CFBundleIdentifier": bundle_id, "CFBundleExecutable": "ChatFixture",
        "CFBundleName": name, "CFBundlePackageType": "APPL",
    }))
    subprocess.run(["codesign", "--force", "--sign", "-", directory.parent], check=True)
    return executable


def close(process):
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=3)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=3)


with tempfile.TemporaryDirectory(prefix="reply-reader-test-") as temporary, ThreadingHTTPServer(("127.0.0.1", 0), Server) as server:
    root = Path(temporary)
    codex = fixture_bundle(root, "Synthetic Codex", "com.openai.codex")
    claude = fixture_bundle(root, "Synthetic Claude", "com.anthropic.claudefordesktop")
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    settings.parent.mkdir(parents=True, exist_ok=True)
    with settings.open("x", encoding="utf-8") as file:
        file.write(
            "OPENAI_API_KEY=sk-unused-fixture\n"
            f"REPLY_READER_SPEECH_URL=http://127.0.0.1:{server.server_port}/v1/audio/speech\n"
            "REPLY_READER_SPEECH_MODEL=kokoro\nREPLY_READER_SPEECH_VOICE=af_heart\n"
        )
    process = subprocess.Popen([reader])
    try:
        for executable, pending, expected in [
            (codex, False, "Done · Codex"),
            (claude, False, "Done · Claude Code"),
            (claude, True, "Reply Reader could not verify the latest completed reply in this window."),
        ]:
            with_args = [executable, "--unfinished"] if pending else [executable]
            app = subprocess.Popen(with_args)
            try:
                time.sleep(2)
                subprocess.run([trigger, str(process.pid), str(app.pid), expected], timeout=25, check=True)
            finally:
                close(app)
    finally:
        close(process)
        settings.unlink()
        server.shutdown()
        thread.join()

expected_text = ["A finished Codex reply for testing.", "A finished Claude reply for testing."]
assert requests == [
    ("/v1/audio/speech", None, {"model": "kokoro", "voice": "af_heart", "input": text, "response_format": "pcm"})
    for text in expected_text
], requests
print("PASS: only the two completed replies were sent. The incomplete turn made no speech request.")
