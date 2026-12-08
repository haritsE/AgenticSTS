"""Probe kiro-cli acp: initialize, new session, one prompt; print messages + timing."""
import json
import subprocess
import sys
import tempfile
import time

model = sys.argv[1] if len(sys.argv) > 1 else "claude-haiku-5.5"
cwd = tempfile.mkdtemp()
p = subprocess.Popen(["kiro-cli", "acp", "--model", model, "--trust-tools="],
                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                     text=True, bufsize=1, cwd=cwd)
nid = 0


def send(method, params):
    global nid
    nid += 1
    p.stdin.write(json.dumps({"jsonrpc": "2.0", "id": nid, "method": method, "params": params}) + "\n")
    p.stdin.flush()
    return nid


def wait(i, show=True):
    text = []
    while True:
        line = p.stdout.readline()
        if not line:
            raise SystemExit("acp exited")
        m = json.loads(line)
        if m.get("id") == i and "method" not in m:
            return m, "".join(text)
        if m.get("method") == "session/update":
            u = m["params"]["update"]
            if u.get("sessionUpdate") == "agent_message_chunk":
                text.append(u["content"].get("text", ""))
            elif show:
                print("  update:", u.get("sessionUpdate"), str(u)[:160])
        elif show:
            print("  other:", line[:300])
        if "method" in m and "id" in m:  # request from agent, e.g. permission
            p.stdin.write(json.dumps({"jsonrpc": "2.0", "id": m["id"],
                                      "result": {"outcome": {"outcome": "cancelled"}}}) + "\n")
            p.stdin.flush()


t = time.time()
r, _ = wait(send("initialize", {"protocolVersion": 1, "clientCapabilities": {}}), True)
print("init", round(time.time() - t, 2), json.dumps(r)[:600])
for k in range(3):
    t = time.time()
    r, _ = wait(send("session/new", {"cwd": cwd, "mcpServers": []}), k == 0)
    print("new", round(time.time() - t, 2), json.dumps(r)[:800 if k == 0 else 200])
    sid = r["result"]["sessionId"]
    t = time.time()
    r, txt = wait(send("session/prompt", {"sessionId": sid,
                                         "prompt": [{"type": "text", "text": 'Reply with exactly {"ok":%d}' % k}]}), k == 0)
    print("prompt", round(time.time() - t, 2), r.get("result"), repr(txt))
p.terminate()
