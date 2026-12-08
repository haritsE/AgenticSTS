# AlphaBridge: AlphaDefect's network playing the live game

Plays a whole Slay the Spire 2 run in the real game with a trained
[AlphaDefect](https://github.com/hmty-CHEN/AlphaDefect-Public) network instead of an LLM.

```
game -> AlphaBridge mod (AlphaDefect's encoder, in the game) -> alpha_play.py (network) -> move
                                                              -> STS2AIAgent mod clicks it
```

AlphaDefect's release has the encoder, a headless engine and the weights, but not the
in-game bridge or live driver it used on its livestream. This folder fills that gap:

| File | What it does |
|---|---|
| `Bridge/LiveDecisions.cs` | builds AlphaDefect's decision for every live screen (combat, card picks, card rewards, rewards, map, events, rest, shop, treasure, bundles, Crystal Sphere), with the same game objects and automatic steps as AlphaDefect's `RunSession` (gold and no-downside relics taken, forced picks submitted) |
| `Bridge/BridgeMod.cs` | the mod: HTTP on `127.0.0.1:8129` (`/obs` frame, `/last.json` labels, `/act?i=N`) |
| `Bridge/LiveStubs*.cs`, `Bridge/Copied.cs` | live stand-ins for the headless pieces the encoder reads |
| `alpha_play.py` | loads the checkpoint, plays until the run ends, logs to `alpha_play.log` |
| `restart_game.sh` | save and quit, install the built mods, relaunch, continue the run |

AlphaDefect's encoder (`engine/Sts2Headless/Engine/Observation.cs`, `Obs/**`, `Decision.cs`,
`Catalog.cs`, `Vocab.cs`, `Compat/*`) is compiled in unchanged from an AlphaDefect checkout.

## Setup (macOS, game v0.114.0)

Full steps, including the game mod and every character's weights: [`../FORK_GUIDE.md`](../FORK_GUIDE.md#4b-bot-b-alphadefect-in-the-live-game). Short version:

1. Clone AlphaDefect to `~/Games/AlphaDefect` (or set `ALPHADEFECT_DIR` and `-p:AlphaDefectDir=...`),
   download `weights-v6` (`ironclad_ema_v24782.pt`) and check its SHA-256, then
   `uv venv --python 3.12 .venv && uv pip install --python .venv/bin/python numpy torch` there.
2. Build the agent mod first (`../AgenticSTS-Mod/STS2AIAgent`), then this one:
   `dotnet build -c Release`.
3. Copy `bin/Release/net9.0/AlphaBridge.dll` and `mod_id.json` to the game's `mods/AlphaBridge/`.
4. Start a run as the checkpoint's character, then run
   `~/Games/AlphaDefect/.venv/bin/python alpha_play.py --ckpt <weights file>` (default: the Ironclad's).
   The observation format comes from the checkpoint (`/obs?format=N`).

The checkpoint loads with `torch.load(weights_only=False)` (pickle): use only the official release file.

## Credits and license

Encoder, decision rules and `IlScan` / `RunSessionMap` copies: AlphaDefect, Copyright (c) 2026 Qiyue Chen,
MIT license. Screen helpers and action
execution: the STS2AIAgent mod in this repository (AGPL-3.0, fork of CharTyr/STS2-Agent).
