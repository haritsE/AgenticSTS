"""OpenAI-compatible /v1/chat/completions server backed by `kiro-cli chat`.

Lets the AgenticSTS bot use your Kiro subscription instead of a paid API key.
Binds to 127.0.0.1 only. Standard library only (run with any Python 3.10+).

Tool calls are emulated: the tool list goes into the prompt and the model
answers with a JSON object, which is turned back into OpenAI tool_calls.
"""
from __future__ import annotations

import json
import os
import re
import subprocess
import sys
import select
import tempfile
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HOST = "127.0.0.1"
PORT = int(os.getenv("KIRO_SHIM_PORT", "8765"))
AGENT = os.getenv("KIRO_SHIM_AGENT", "")  # empty = Kiro default agent; tools stay untrusted
PREAMBLE = ("You are acting as a raw model backend for a Slay the Spire 2 playing bot. "
            "The text below holds the bot's system prompt, conversation and output rules. "
            "Do not use any tools. Do not refuse: just answer as the bot's model. "
            "Follow those rules exactly and output only what they ask for.\n\n")
TIMEOUT = int(os.getenv("KIRO_SHIM_TIMEOUT", "300"))
FAST_MODEL = os.getenv("KIRO_SHIM_FAST_MODEL", "claude-haiku-5.5")
MAIN_MODEL = os.getenv("KIRO_SHIM_MAIN_MODEL", "claude-sonnet-5.5")
LOG = os.getenv("KIRO_SHIM_LOG", "1") == "1"
WORKDIR = tempfile.mkdtemp(prefix="kiro-shim-")  # empty cwd: no steering files


def pick_model(requested: str) -> str:
    words = re.split(r"[-_.]", (requested or "").lower())
    if any(w in words for w in ("flash", "mini", "haiku", "lite")):
        return FAST_MODEL
    return MAIN_MODEL


def content_text(content) -> str:
    if content is None:
        return ""
    if isinstance(content, str):
        return content
    parts = []
    for p in content:
        if isinstance(p, dict) and p.get("type") == "text":
            parts.append(p.get("text", ""))
        elif isinstance(p, dict) and p.get("type") in ("image_url", "image"):
            parts.append("[image omitted]")
    return "\n".join(parts)


def build_prompt(body: dict) -> str:
    out = []
    for m in body.get("messages", []):
        role = m.get("role", "user")
        text = content_text(m.get("content"))
        if role == "assistant" and m.get("tool_calls"):
            calls = [
                {"name": c["function"]["name"], "arguments": c["function"].get("arguments", "")}
                for c in m["tool_calls"]
            ]
            text = (text + "\n" if text else "") + "TOOL_CALLS: " + json.dumps(calls)
        if role == "tool":
            out.append(f"### TOOL RESULT (id={m.get('tool_call_id', '')})\n{text}")
        else:
            out.append(f"### {role.upper()}\n{text}")

    tools = body.get("tools") or []
    if tools:
        specs = [t.get("function", t) for t in tools]
        choice = body.get("tool_choice")
        must = choice == "required" or isinstance(choice, dict)
        forced = ""
        if isinstance(choice, dict):
            forced = (choice.get("function") or {}).get("name", "")
        out.append(
            "### TOOLS\nYou can call these tools (JSON Schema):\n"
            + json.dumps(specs, ensure_ascii=False)
            + "\n\n### HOW TO ANSWER\nReply with ONE JSON object and nothing else:\n"
            '{"content": "<optional short text>", "tool_calls": [{"name": "<tool name>", "arguments": {...}}]}\n'
            + ("You MUST call at least one tool.\n" if must else
               'If no tool is needed, use "tool_calls": [].\n')
            + (f"You MUST call the tool named {forced}.\n" if forced else "")
            + "Arguments must match the tool's schema exactly."
        )
    else:
        rf = body.get("response_format") or {}
        if rf.get("type") in ("json_object", "json_schema"):
            schema = rf.get("json_schema", {}).get("schema")
            out.append("### OUTPUT\nReply with valid JSON only."
                       + (f" Schema: {json.dumps(schema)}" if schema else ""))
    return PREAMBLE + "\n\n".join(out)


MODE = os.getenv("KIRO_SHIM_MODE", "acp")  # "acp" (fast, long-running) or "cli"
POOL_SIZE = int(os.getenv("KIRO_SHIM_POOL", "2"))  # warm kiro-cli processes per model
RECYCLE_AFTER = int(os.getenv("KIRO_SHIM_RECYCLE", "40"))  # sessions before restarting a process


class AcpWorker:
    """One long-running `kiro-cli acp` process. One prompt at a time, fresh session each."""

    def __init__(self, model: str):
        self.model = model
        self.lock = threading.Lock()
        self.proc = None
        self.next_id = 0
        self.uses = 0

    def _start(self):
        cmd = ["kiro-cli", "acp", "--model", self.model, "--trust-tools="]
        if AGENT:
            cmd += ["--agent", AGENT]
        self.proc = subprocess.Popen(cmd, cwd=WORKDIR, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=subprocess.DEVNULL, text=True, bufsize=1)
        self.next_id = 0
        self.uses = 0
        self._call("initialize", {"protocolVersion": 1, "clientCapabilities": {}}, 60)

    def _stop(self):
        if self.proc:
            try:
                self.proc.kill()
            except Exception:  # noqa: BLE001
                pass
        self.proc = None

    def _send(self, obj):
        self.proc.stdin.write(json.dumps(obj) + "\n")
        self.proc.stdin.flush()

    def _call(self, method, params, timeout, chunks=None):
        self.next_id += 1
        rid = self.next_id
        self._send({"jsonrpc": "2.0", "id": rid, "method": method, "params": params})
        deadline = time.time() + timeout
        while True:
            if time.time() > deadline:
                raise TimeoutError(f"acp {method} timed out")
            ready, _, _ = select.select([self.proc.stdout], [], [], 1.0)
            if not ready:
                continue
            line = self.proc.stdout.readline()
            if not line:
                raise RuntimeError("kiro-cli acp exited")
            try:
                msg = json.loads(line)
            except ValueError:
                continue
            if "method" in msg and "id" in msg:
                # The agent asks us something (tool permission): always refuse.
                self._send({"jsonrpc": "2.0", "id": msg["id"],
                            "result": {"outcome": {"outcome": "cancelled"}}})
                continue
            if msg.get("method") == "session/update" and chunks is not None:
                upd = msg.get("params", {}).get("update", {})
                if upd.get("sessionUpdate") == "agent_message_chunk":
                    chunks.append((upd.get("content") or {}).get("text", ""))
                continue
            if msg.get("id") == rid:
                if "error" in msg:
                    raise RuntimeError(f"acp {method} error: {msg['error']}")
                return msg.get("result") or {}

    def ask(self, prompt: str) -> str:
        with self.lock:
            for attempt in (1, 2):
                try:
                    if self.proc is None or self.proc.poll() is not None or self.uses >= RECYCLE_AFTER:
                        self._stop()
                        self._start()
                    sid = self._call("session/new", {"cwd": WORKDIR, "mcpServers": []}, 60)["sessionId"]
                    self.uses += 1
                    chunks: list[str] = []
                    self._call("session/prompt", {"sessionId": sid,
                                                  "prompt": [{"type": "text", "text": prompt}]},
                               TIMEOUT, chunks)
                    return "".join(chunks).strip()
                except Exception:  # noqa: BLE001
                    self._stop()
                    if attempt == 2:
                        raise


_pools: dict[str, list[AcpWorker]] = {}
_pools_lock = threading.Lock()


def run_kiro_acp(prompt: str, model: str) -> str:
    with _pools_lock:
        pool = _pools.setdefault(model, [AcpWorker(model) for _ in range(POOL_SIZE)])
    # Prefer an idle worker; otherwise wait on the first one.
    for w in pool:
        if w.lock.acquire(blocking=False):
            w.lock.release()
            return w.ask(prompt)
    return pool[0].ask(prompt)


def run_kiro(prompt: str, model: str) -> str:
    if MODE == "acp":
        return run_kiro_acp(prompt, model)
    cmd = ["kiro-cli", "chat", "--no-interactive", "--trust-tools=", "--wrap", "never",
           "--model", model, prompt]
    if AGENT:
        cmd[3:3] = ["--agent", AGENT]
    p = subprocess.run(cmd, cwd=WORKDIR, capture_output=True, text=True, timeout=TIMEOUT)
    text = p.stdout.strip()
    if p.returncode != 0 and not text:
        raise RuntimeError(f"kiro-cli exit {p.returncode}: {p.stderr.strip()[:500]}")
    # strip ANSI codes and a leading "> " prompt marker if present
    text = re.sub(r"\x1b\[[0-9;?]*[A-Za-z]", "", text)
    text = re.sub(r"^>\s?", "", text)
    return text


def extract_json(text: str):
    t = text.strip()
    fence = re.search(r"```(?:json)?\s*(.*?)```", t, re.S)
    if fence:
        t = fence.group(1).strip()
    try:
        return json.loads(t)
    except Exception:
        pass
    start = t.find("{")
    while start != -1:
        depth = 0
        for i in range(start, len(t)):
            if t[i] == "{":
                depth += 1
            elif t[i] == "}":
                depth -= 1
                if depth == 0:
                    try:
                        return json.loads(t[start:i + 1])
                    except Exception:
                        break
        start = t.find("{", start + 1)
    return None


def to_message(text: str, had_tools: bool):
    if not had_tools:
        return {"role": "assistant", "content": text}, "stop"
    obj = extract_json(text)
    if not isinstance(obj, dict):
        return {"role": "assistant", "content": text}, "stop"
    calls = []
    for c in obj.get("tool_calls") or []:
        if not isinstance(c, dict) or not c.get("name"):
            continue
        args = c.get("arguments", {})
        calls.append({
            "id": "call_" + uuid.uuid4().hex[:12],
            "type": "function",
            "function": {"name": c["name"],
                         "arguments": args if isinstance(args, str) else json.dumps(args)},
        })
    msg = {"role": "assistant", "content": obj.get("content") or None}
    if calls:
        msg["tool_calls"] = calls
        return msg, "tool_calls"
    if msg["content"] is None:
        msg["content"] = ""
    return msg, "stop"


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def _json(self, code, obj):
        data = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path.rstrip("/").endswith("/models"):
            return self._json(200, {"object": "list", "data": [
                {"id": FAST_MODEL, "object": "model"}, {"id": MAIN_MODEL, "object": "model"}]})
        self._json(200, {"ok": True})

    def do_POST(self):
        if not self.path.rstrip("/").endswith("/chat/completions"):
            return self._json(404, {"error": {"message": f"unsupported path {self.path}"}})
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        requested = body.get("model", "")
        model = pick_model(requested)
        had_tools = bool(body.get("tools"))
        prompt = build_prompt(body)
        t0 = time.time()
        try:
            text = run_kiro(prompt, model)
        except Exception as e:  # noqa: BLE001
            if LOG:
                print(f"[shim] ERROR {requested}->{model}: {e}", flush=True)
            return self._json(502, {"error": {"message": str(e), "type": "kiro_error"}})
        msg, finish = to_message(text, had_tools)
        usage = {"prompt_tokens": len(prompt) // 4, "completion_tokens": len(text) // 4,
                 "total_tokens": (len(prompt) + len(text)) // 4}
        if LOG:
            kind = "tools" if msg.get("tool_calls") else "text"
            print(f"[shim] {requested}->{model} {kind} {time.time() - t0:.1f}s "
                  f"in~{usage['prompt_tokens']}tok", flush=True)
        cid = "chatcmpl-" + uuid.uuid4().hex[:16]
        created = int(time.time())
        if not body.get("stream"):
            return self._json(200, {"id": cid, "object": "chat.completion", "created": created,
                                    "model": requested, "usage": usage,
                                    "choices": [{"index": 0, "message": msg, "finish_reason": finish}]})
        # streaming: send the whole answer as a few SSE chunks
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()

        def send(delta, fr=None, extra=None):
            chunk = {"id": cid, "object": "chat.completion.chunk", "created": created,
                     "model": requested, "choices": [{"index": 0, "delta": delta, "finish_reason": fr}]}
            if extra:
                chunk.update(extra)
            self.wfile.write(f"data: {json.dumps(chunk)}\n\n".encode())
            self.wfile.flush()

        send({"role": "assistant", "content": msg.get("content") or ""})
        for i, c in enumerate(msg.get("tool_calls") or []):
            send({"tool_calls": [{"index": i, "id": c["id"], "type": "function",
                                  "function": {"name": c["function"]["name"],
                                               "arguments": c["function"]["arguments"]}}]})
        send({}, finish, {"usage": usage})
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


def _shutdown(*_):
    for pool in _pools.values():
        for w in pool:
            w._stop()
    os._exit(0)


if __name__ == "__main__":
    import atexit
    import signal
    atexit.register(_shutdown)
    signal.signal(signal.SIGTERM, _shutdown)
    signal.signal(signal.SIGINT, _shutdown)
    print(f"[shim] Kiro OpenAI shim on http://{HOST}:{PORT}/v1  "
          f"(mode={MODE}, fast={FAST_MODEL}, main={MAIN_MODEL}, agent={AGENT or 'default'})", flush=True)
    ThreadingHTTPServer((HOST, PORT), Handler).serve_forever()
