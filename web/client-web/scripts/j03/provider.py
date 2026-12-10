"""Loopback model service for the J03 browser acceptance. No auth headers are retained."""
import base64
import hashlib
import json
import ssl
import threading
from email import policy
from email.parser import BytesParser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


def digest(blob):
    return hashlib.sha256(blob).hexdigest()


def completion(text, model, audio=False):
    usage = {"prompt_tokens": 15, "completion_tokens": 9, "total_tokens": 24}
    if audio:
        usage["prompt_tokens_details"] = {"audio_tokens": 8}
    return {"id": "j03-completion", "object": "chat.completion", "created": 1796169600,
            "model": model, "usage": usage, "choices": [{"index": 0, "finish_reason": "stop",
            "message": {"role": "assistant", "content": text}}]}


class ModelFixture(BaseHTTPRequestHandler):
    batch = {}
    images = []
    audio = []
    control = []

    def log_message(self, *args):
        pass

    def respond(self, body, status=200, kind="application/json"):
        raw = body if isinstance(body, bytes) else json.dumps(body, ensure_ascii=False).encode()
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def incoming(self):
        if self.headers.get("Transfer-Encoding", "").lower() != "chunked":
            return self.rfile.read(int(self.headers["Content-Length"]))
        parts = []
        while True:
            size = int(self.rfile.readline().split(b";")[0], 16)
            if size == 0:
                self.rfile.readline()
                return b"".join(parts)
            parts.append(self.rfile.read(size))
            self.rfile.readline()

    def batch_status(self, finished):
        return {"id": "j03-remote-batch", "status": "completed" if finished else "in_progress",
                "input_file_id": "j03-input", "output_file_id": "j03-output" if finished else None,
                "error_file_id": "j03-errors" if finished else None,
                "request_counts": {"total": len(self.batch), "completed": 2 if finished else 0,
                                   "failed": 1 if finished else 0}}

    def do_POST(self):
        raw = self.incoming()
        if self.path == "/v1/files":
            form = BytesParser(policy=policy.default).parsebytes(
                b"Content-Type: " + self.headers["Content-Type"].encode() + b"\r\n\r\n" + raw)
            file = next(part for part in form.iter_parts()
                        if part.get_param("name", header="Content-Disposition") == "file")
            for line in file.get_payload(decode=True).splitlines():
                req = json.loads(line)
                item = req["custom_id"]
                assert item not in self.batch and (req["method"], req["url"]) == ("POST", "/v1/chat/completions")
                body = req["body"]
                parts = body["messages"][0]["content"]
                audio = base64.b64decode(parts[0]["input_audio"]["data"].split(",", 1)[1], validate=True)
                self.batch[item] = {"reference": digest(audio), "bytes": len(audio),
                                    "format": parts[0]["input_audio"]["format"], "prompt": parts[1]["text"],
                                    "model": body["model"], "limit": body["max_completion_tokens"]}
            self.control.append("upload")
            return self.respond({"id": "j03-input", "purpose": "batch"})
        if self.path == "/v1/batches":
            assert json.loads(raw)["input_file_id"] == "j03-input"
            self.control.append("create")
            return self.respond(self.batch_status(False))
        if self.path == "/v1/chat/completions":
            body = json.loads(raw)
            parts = body["messages"][-1]["content"]
            for part in parts:
                if part["type"] == "image_url":
                    self.images.append(digest(base64.b64decode(part["image_url"]["url"].split(",", 1)[1])))
                if part["type"] == "input_audio":
                    self.audio.append(digest(base64.b64decode(part["input_audio"]["data"].split(",", 1)[1])))
            is_audio = any(part["type"] == "input_audio" for part in parts)
            return self.respond(completion("0-1 | A: 合成试听结果" if is_audio else "J03 合成双图回复",
                                           body["model"], is_audio))
        self.respond({}, 404)

    def do_GET(self):
        if self.path == "/v1/batches/j03-remote-batch":
            self.control.append("poll")
            return self.respond(self.batch_status(True))
        if self.path == "/v1/files/j03-output/content":
            # The provider returns two successful lines in reverse order. seg-3 has no result line.
            lines = []
            for item in ("seg-1", "seg-0"):
                sent = self.batch[item]
                body = completion("0-1 | A: 合成分片 " + sent["reference"][:12], sent["model"], True)
                lines.append({"custom_id": item, "response": {"status_code": 200, "body": body}})
            return self.respond(("\n".join(json.dumps(line, ensure_ascii=False) for line in lines) + "\n").encode(),
                                kind="application/jsonl")
        if self.path == "/v1/files/j03-errors/content":
            return self.respond(b'{"custom_id":"seg-2","response":{"status_code":429}}\n', kind="application/jsonl")
        self.respond({}, 404)


def start(directory):
    http = ThreadingHTTPServer(("127.0.0.1", 55990), ModelFixture)
    https = ThreadingHTTPServer(("127.0.0.1", 55991), ModelFixture)
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.load_cert_chain(directory / "provider.crt", directory / "provider.key")
    https.socket = tls.wrap_socket(https.socket, server_side=True)
    for server in (http, https):
        threading.Thread(target=server.serve_forever, daemon=True).start()
