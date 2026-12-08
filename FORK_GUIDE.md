# AlphaDefect in the live game: setup and play, start to end

This branch ([haritsE/AgenticSTS](https://github.com/haritsE/AgenticSTS), `alphadefect-live-bridge`)
lets a trained [AlphaDefect](https://github.com/hmty-CHEN/AlphaDefect-Public) network play a whole
Slay the Spire 2 run in the real game. No LLM is involved, so it's free and fast (under 1 s per choice).
AlphaDefect's paper reports about 66–71% wins at Ascension 10.

AlphaDefect's release has the trained networks, its observation encoder and a headless engine. It does not
include the in-game mod and driver it used on its livestream. This branch adds them:

```
game -> STS2 AI Agent mod (reads screens, clicks)      port 8128
     -> AlphaBridge mod   (AlphaDefect's encoder)      port 8129
     -> alpha_play.py     (the network picks a move)
```

| Change | Where |
|---|---|
| Game mod rebuilt for **game v0.114.0** (the upstream prebuilt DLL is for v0.103 and crashes on load) | `AgenticSTS-Mod/STS2AIAgent/Game/*.cs` |
| Lets the bridge reuse the game mod's screen helpers | `AgenticSTS-Mod/STS2AIAgent/ModEntry.cs` (`InternalsVisibleTo`) |
| The bridge mod, the driver, a restart script | `alpha-bridge/` ([how it works](alpha-bridge/README.md)) |

Tested on macOS (Apple Silicon) with the Steam game on the `public-beta` branch, v0.114.0.

---

## 1. Install the tools (once)

```bash
brew install uv gh git
gh auth login                              # to download AlphaDefect weights
# .NET 9 SDK in your home folder (no admin needed)
curl -sSL -o /tmp/dotnet-install.sh https://dot.net/v1/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 9.0 --install-dir ~/.dotnet
~/.dotnet/dotnet --version                 # 9.0.x
```

## 2. Get the code

```bash
mkdir -p ~/Games && cd ~/Games
git clone https://github.com/haritsE/AgenticSTS.git
cd AgenticSTS && git switch alphadefect-live-bridge

git clone --filter=blob:none --depth 1 https://github.com/hmty-CHEN/AlphaDefect-Public.git ~/Games/AlphaDefect
cd ~/Games/AlphaDefect
uv venv --python 3.12 .venv && uv pip install --python .venv/bin/python numpy torch
```

AlphaDefect must be at `~/Games/AlphaDefect`. Otherwise, build the bridge with `-p:AlphaDefectDir=...`,
run the driver with `ALPHADEFECT_DIR=...`, and set `ALPHABRIDGE_VOCAB` before launching the game.

## 3. Download a network

Each character has its own network. Download the ones you want and check their SHA-256:

```bash
cd ~/Games/AlphaDefect
# Ironclad
gh release download weights-v6 -R hmty-CHEN/AlphaDefect-Public -D weights/files_v6 --pattern ironclad_ema_v24782.pt
(cd weights/files_v6 && grep ironclad_ema_v24782.pt ../SHA256SUMS_v6.txt | shasum -a 256 -c -)
# Silent
gh release download weights-v4 -R hmty-CHEN/AlphaDefect-Public -D weights/files_v4 --pattern silent_ema_v26428.pt
(cd weights/files_v4 && grep silent_ema_v26428.pt ../SHA256SUMS_v4.txt | shasum -a 256 -c -)
```

| Character | Release | File | Obs format | Tested here |
|---|---|---|---|---|
| Ironclad | `weights-v6` | `ironclad_ema_v24782.pt` | 28 | ✅ full Act 1–2 |
| Silent | `weights-v4` | `silent_ema_v26428.pt` | 23 | ✅ start of a run |
| Necrobinder | `weights-v6` | `necrobinder_raw_v25875.pt` | 28 | not yet |
| Fool | `weights-v5` | `fool_ema_v24181.pt` | 27 | not yet |
| Regent | `weights-v2` | `regent_student_e8.pt` | 20 | not yet |
| Defect | `weights-v1` | `student_e_v165018.pt` | 19 | not yet |

The driver reads the observation format from the checkpoint, so you only pass `--ckpt`.
The checkpoints are pickles (`torch.load(weights_only=False)`), so use only the official release files.

## 4. Build and install both mods

```bash
MODS="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/MacOS/mods"
DATA="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64"

# Game mod (build it first: the bridge links against it)
cd ~/Games/AgenticSTS/AgenticSTS-Mod/STS2AIAgent
printf '<Project><PropertyGroup><Sts2DataDir>%s</Sts2DataDir></PropertyGroup></Project>\n' "$DATA" > local.props
~/.dotnet/dotnet build -c Release          # expect: 0 Error(s)
mkdir -p "$MODS/STS2AIAgent"
cp bin/Release/net9.0/STS2AIAgent.dll ../build/mods/STS2AIAgent/STS2AIAgent.pck mod_id.json "$MODS/STS2AIAgent/"

# Bridge mod
cd ~/Games/AgenticSTS/alpha-bridge
~/.dotnet/dotnet build -c Release          # expect: 0 Error(s)
mkdir -p "$MODS/AlphaBridge"
cp bin/Release/net9.0/AlphaBridge.dll mod_id.json "$MODS/AlphaBridge/"
```

Start the game from Steam. In **Mods** on the main menu, turn on **STS2 AI Agent** and **AlphaDefect Bridge**.
Turn off mods that don't support v0.114 (SpeedX froze the game on run start in testing). Then check both:

```bash
curl http://127.0.0.1:8128/state           # JSON with "screen": "MAIN_MENU"
curl http://127.0.0.1:8129/health          # {"ok":true,"vocab":2559,...}
```

If `vocab` is 2, the bridge didn't find AlphaDefect's `vocab.txt`, and the bot would play blind (see step 2).

## 5. Play

1. In the game, start a run as the character whose network you downloaded. The bot does not pick the character.
2. Run the driver from the opening event onward:

```bash
cd ~/Games/AgenticSTS/alpha-bridge
PY=~/Games/AlphaDefect/.venv/bin/python
$PY alpha_play.py                                                                # Ironclad (default)
$PY alpha_play.py --ckpt ~/Games/AlphaDefect/weights/files_v4/silent_ema_v26428.pt   # Silent
$PY alpha_play.py --once                                                         # print one choice, play nothing
```

It plays until the run ends. Each choice and the network's top 3 picks go to `alpha_play.log`.
Stop it with Ctrl+C at any time and run it again later. It picks up from whatever screen is open.

**What the network decides:** fights, potions (in and out of fights), card picks, card rewards, rewards, map
paths, events, rest sites, shops, treasure, card packs and Crystal Sphere.

**What runs automatically**, as in AlphaDefect's own engine: taking gold, taking relics with no downside,
forced picks ("take all", or nothing to pick), confirming once enough cards are picked, opening chests and
the shop, leaving finished events, and closing overlays.

## 6. After changing bridge code

```bash
cd ~/Games/AgenticSTS/alpha-bridge
~/.dotnet/dotnet build -c Release && ./restart_game.sh
```

`restart_game.sh` saves and quits, installs both mods, relaunches the game, and continues the run.
The game only loads mods at start, so every change needs this restart.

## 7. Troubleshooting

| Symptom | Check |
|---|---|
| Port 8128 doesn't answer | `grep -i "STS2AIAgent\|Exception" ~/Library/Application\ Support/SlayTheSpire2/logs/godot.log`. A `TypeLoadException` means the DLL was built for another game version: rebuild (step 4). |
| Port 8129 doesn't answer | AlphaBridge not in `mods/`, turned off, or built before the game mod. |
| Mod changes don't show up | Restart the game fully (Cmd+Q). |
| Black screen after "Embark" | Another mod failing on this game version (SpeedX). Turn it off in Mods. |
| Bridge returns HTTP 500 | `curl http://127.0.0.1:8129/obs.json` shows the C# stack trace. |
| The same choice repeats | `alpha_play.py` steps out of a loop after 3 repeats (outside fights) and logs `loop guard`. Report the screen it happened on. |

## 8. Ports

| Port | Who | Endpoints |
|---|---|---|
| 8128 | STS2 AI Agent mod | `/state`, `/action` |
| 8129 | AlphaBridge mod | `/health`, `/obs` (`?format=N`), `/obs.json`, `/last.json`, `/act?i=N` |

Both listen on `127.0.0.1` only.

## Credits

AlphaDefect (networks, encoder, decision rules): Copyright (c) 2026 Qiyue Chen, MIT license.
STS2 AI Agent mod: AGPL-3.0, fork of [CharTyr/STS2-Agent](https://github.com/CharTyr/STS2-Agent).
