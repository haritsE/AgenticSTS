"""Play a whole Slay the Spire 2 run in the live game with AlphaDefect's network.

The AlphaBridge mod (in the game) builds each decision and encodes it with
AlphaDefect's own encoder; this script runs the network and sends the pick back.

    ~/Games/AlphaDefect/.venv/bin/python alpha_play.py            # play until the run ends
    ~/Games/AlphaDefect/.venv/bin/python alpha_play.py --once     # one decision, print only

Start a run first (any character the checkpoint fits; the default is the Ironclad).
"""
from __future__ import annotations

import argparse
import json
import sys
import time
import urllib.parse
import urllib.request
from pathlib import Path

import os  # noqa: E402

ALPHADEFECT = Path(os.environ.get("ALPHADEFECT_DIR", Path.home() / "Games/AlphaDefect"))
AD = ALPHADEFECT / "game-v0.114.0"
sys.path.insert(0, str(AD / "python"))

import numpy as np  # noqa: E402
import torch  # noqa: E402
from sts2env.protocol import parse  # noqa: E402
from sts2rl.catalog import Catalog  # noqa: E402
from sts2rl.features import Ragged, collate_ragged  # noqa: E402
from sts2rl.greedy import merged_argmax  # noqa: E402
from sts2rl.model import ModelConfig, PolicyValueNet, load_state, zero_new_vocab  # noqa: E402

BRIDGE = "http://127.0.0.1:8129"
CKPT = ALPHADEFECT / "weights/files_v6/ironclad_ema_v24782.pt"
MODE_RUN = 1
VOCAB_N_LEGACY = 1873  # sts2rl.train.VOCAB_N_LEGACY
LOG = Path(__file__).with_name("alpha_play.log")


def load_net(path: Path):
    # As tools/ability_test.py: align content columns, zero embeddings of vocab IDs added after training.
    blob = torch.load(path, map_location="cpu", weights_only=False)  # official release, SHA-256 checked
    net = PolicyValueNet(ModelConfig(**blob["config"]["model"])).eval()
    load_state(net, blob["state"], blob.get("content_names"))
    old_n, vocab_n = blob.get("vocab_n") or VOCAB_N_LEGACY, Catalog().vocab_size
    if old_n < vocab_n:
        with torch.no_grad():
            zero_new_vocab(net, old_n, vocab_n)
    fmt = blob.get("obs_format") or blob.get("config", {}).get("obs_format")
    return net, (int(fmt) if fmt else None), blob.get("config", {}).get("character")


FORMAT: int | None = None


def obs():
    url = BRIDGE + "/obs" + (f"?format={FORMAT}" if FORMAT else "")
    with urllib.request.urlopen(url, timeout=60) as r:
        return r.headers.get("X-Step", ""), urllib.parse.unquote(r.headers.get("X-Note", "")), r.read()


def last():
    return json.loads(urllib.request.urlopen(BRIDGE + "/last.json", timeout=30).read())


def act(i: int):
    req = urllib.request.Request(f"{BRIDGE}/act?i={i}", data=b"", method="POST")
    return json.loads(urllib.request.urlopen(req, timeout=60).read())


def pick(net, frame: bytes):
    o = parse(frame)
    with torch.no_grad():
        logits, _ = net(collate_ragged(Ragged.from_obs([o], np.array([MODE_RUN]))).to("cpu"))
    probs = torch.softmax(logits.float(), -1)[0].numpy()[: o.cand_ints.shape[0]]
    return merged_argmax(o, probs), probs


def log(line: str):
    print(line, flush=True)
    with LOG.open("a") as f:
        f.write(time.strftime("%H:%M:%S ") + line + "\n")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--once", action="store_true")
    ap.add_argument("--ckpt", default=str(CKPT))
    ap.add_argument("--format", type=int, default=None, help="observation format (default: the checkpoint's)")
    a = ap.parse_args()
    global FORMAT
    net, fmt, character = load_net(Path(a.ckpt))
    FORMAT = a.format or fmt
    log(f"--- start, checkpoint {Path(a.ckpt).name} ({character}), obs format {FORMAT}")
    waits, last_note = 0, ""
    recent: list[str] = []
    while True:
        try:
            kind, note, body = obs()
        except Exception as e:  # game busy or loading
            log(f"bridge error: {e}")
            time.sleep(2)
            continue
        if kind == "Done":
            log(f"done: {note}")
            break
        if kind in ("Auto", "Wait"):
            if kind == "Auto" or (note != last_note and "resolving" not in note):
                log(f"[{kind.lower()}] {note}")
            last_note = note
            waits = 0 if kind == "Auto" else waits + 1
            if waits and waits % 60 == 0:
                log(f"still waiting ({waits}): {note}")
            time.sleep(1.0 if kind == "Auto" else 0.6)
            continue
        waits, last_note = 0, ""
        i, probs = pick(net, body)
        info = last()
        labels = info["labels"]
        # Loop guard: the same decision 3 times in the last 12 means the pick is not changing the game.
        sig = f"{info['kind']}|{info['context']}|{labels}|{i}"
        recent = (recent + [sig])[-12:]
        if recent.count(sig) >= 3 and len(labels) > 1 and info["kind"] != "Combat":
            order = [k for k in np.argsort(-probs) if k != i]
            log(f"  loop guard: '{labels[i]}' repeated, trying '{labels[order[0]]}'")
            i = int(order[0])
            recent = []
        top = " | ".join(f"{probs[k]:.0%} {labels[k]}" for k in np.argsort(-probs)[:3])
        log(f"{info['kind']} {info['context']}: {top}" + (f"  unknown={info['unknown_vocab']}" if info["unknown_vocab"] else ""))
        if a.once:
            break
        res = act(int(i))
        if not res.get("ok"):
            log(f"  act failed: {res}")
            time.sleep(1.5)
        time.sleep(0.35)


if __name__ == "__main__":
    main()
