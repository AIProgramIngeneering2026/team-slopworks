#!/usr/bin/env python3
"""Lightweight fake OCR HTTP service implementing the P6 OCR contract for Compose."""

from __future__ import annotations

import json
import os
import signal
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


class FakeOcrHandler(BaseHTTPRequestHandler):
    def do_GET(self) -> None:
        if self.path == "/health":
            self._send_json(200, {"status": "ok"})
            return
        self._send_json(404, {"error": "not_found"})

    def do_POST(self) -> None:
        if self.path != "/v1/ocr/recognize":
            self._send_json(404, {"error": "not_found"})
            return

        content_length = int(self.headers.get("Content-Length", "0"))
        if content_length > 0:
            _ = self.rfile.read(content_length)

        language = (self.headers.get("X-Ocr-Language") or "").strip()
        if not language:
            self._send_json(400, {"error": "missing_language"})
            return

        mode = os.environ.get("FAKE_OCR_MODE", "ok").strip().lower()
        if mode == "delay":
            delay_sec = float(os.environ.get("FAKE_OCR_DELAY_SEC", "2"))
            if delay_sec > 0:
                time.sleep(delay_sec)
        elif mode == "timeout":
            self._send_json(504, {"status": "error", "error": "ocr_timeout"})
            return
        elif mode == "error":
            self._send_json(500, {"status": "error", "error": "ocr_unavailable"})
            return

        self._send_json(
            200,
            {
                "status": "ok",
                "language": language,
                "text": "Recognized document text",
                "pageCount": 1,
            },
            extra_headers={"X-Ocr-Contract-Version": "1"},
        )

    def log_message(self, format: str, *args: object) -> None:
        correlation_id = self.headers.get("X-Correlation-Id", "-")
        print(
            f"[fake-ocr] method={self.command} path={self.path} correlation_id={correlation_id}",
            flush=True,
        )

    def _send_json(
        self,
        status_code: int,
        payload: dict[str, object],
        extra_headers: dict[str, str] | None = None,
    ) -> None:
        body = json.dumps(payload).encode("utf-8")
        self.send_response(status_code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        if extra_headers:
            for key, value in extra_headers.items():
                self.send_header(key, value)
        self.end_headers()
        self.wfile.write(body)


def main() -> None:
    port = int(os.environ.get("PORT", "8089"))
    server = ThreadingHTTPServer(("0.0.0.0", port), FakeOcrHandler)

    def handle_sigterm(_signum: int, _frame: object) -> None:
        sys.exit(0)

    signal.signal(signal.SIGTERM, handle_sigterm)
    print(f"[fake-ocr] listening on 0.0.0.0:{port}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
