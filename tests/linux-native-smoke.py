#!/usr/bin/env python3
"""Exercise the Linux desktop and helper using Chromium's native-message framing."""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import threading
import time
import uuid


BODY = b"VESPER native handoff fixture\n" * 2048


class Fixture(BaseHTTPRequestHandler):
    def respond(self, with_body):
        self.send_response(200)
        self.send_header("Content-Length", str(len(BODY)))
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("ETag", '"vesper-native-smoke"')
        self.end_headers()
        if with_body:
            self.wfile.write(BODY)

    def do_GET(self):
        self.respond(True)

    def do_HEAD(self):
        self.respond(False)

    def log_message(self, *args):
        pass


def request(helper, env, command, **fields):
    message = json.dumps({"v": 2, "id": uuid.uuid4().hex, "type": command, **fields}).encode()
    frame = struct.pack("<I", len(message)) + message
    response = subprocess.run([helper], input=frame, capture_output=True, env=env, timeout=30, check=True)
    size, = struct.unpack_from("<I", response.stdout)
    assert size == len(response.stdout) - 4, response.stdout
    reply = json.loads(response.stdout[4:])
    assert reply["ok"], reply
    return reply


def main():
    package = Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix="vesper-native-smoke-") as scratch:
        root = Path(scratch)
        data = root / "data"
        data.mkdir()
        output = root / "downloads"
        output.mkdir()
        settings = {
            "DefaultFolder": str(output),
            "AllowPrivateNetworks": True,
            "BrowserAction": "Download",
            "NotifyOnFinish": False,
            "PlayCompletionSound": False,
        }
        (data / "settings.json").write_text(json.dumps(settings))
        env = {**os.environ, "VESPER_TEST_DATA_DIRECTORY": str(data)}
        with ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as server:
            worker = threading.Thread(target=server.serve_forever, daemon=True)
            worker.start()
            app = subprocess.Popen([package / "VESPER", "--background"], env=env)
            try:
                helper = package / "vesper-host"
                hello = request(helper, env, "hello")
                assert hello["data"]["app"] == "VESPER" and hello["data"]["handoff"] == "download", hello
                ready = request(helper, env, "capture-preflight")
                assert ready["data"]["ready"], ready
                item = {"url": f"http://127.0.0.1:{server.server_port}/fixture.bin", "fileName": "fixture.bin", "kind": "http"}
                response = request(helper, env, "submit", mode="download", items=[item])
                job_id = response["results"][0]["jobId"]
                deadline = time.monotonic() + 20
                file = output / "fixture.bin"
                while not file.exists() and time.monotonic() < deadline:
                    assert app.poll() is None, f"desktop exited: {app.returncode}"
                    time.sleep(0.05)
                assert file.read_bytes() == BODY, "published file differs from fixture"
                print(f"Native messaging hello, preflight and byte-exact download passed ({job_id})")
            finally:
                server.shutdown()
                if app.poll() is None:
                    app.terminate()
                    app.wait(timeout=10)


if __name__ == "__main__":
    main()
