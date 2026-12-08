# Fork guide: play Slay the Spire 2 with a bot, start to end

This fork ([haritsE/AgenticSTS](https://github.com/haritsE/AgenticSTS), branch `kiro-shim-sts2-v0.114`)
adds three things to [AlayaLab/AgenticSTS](https://github.com/AlayaLab/AgenticSTS):

1. The game mod rebuilt for **game v0.114.0** (the upstream prebuilt DLL is for v0.103 and crashes on load).
2. **`kiro-shim/`**: runs the AgenticSTS LLM bot on your Kiro account instead of a paid API key.
3. **`alpha-bridge/`**: lets a trained [AlphaDefect](https://github.com/hmty-CHEN/AlphaDefect-Public)
   network play the live game. It's free, fast and much stronger (about 66–71% wins at Ascension 10).

There are two ways to play. Both use the same game mod.

| | Bot A: AgenticSTS + Kiro | Bot B: AlphaDefect (AlphaBridge) |
|---|---|---|
| Brain | Claude Sonnet / Haiku through `kiro-cli` | trained network on your CPU |
| Cost | Kiro credits per call | free |
| Speed | 2–10 s per choice | under 1 s per choice |
| Strength | 6/10 wins at A0 (paper, with Gemini) | 66–71% wins at A10 (AlphaDefect paper) |
| Characters | any | one network per character (see the table below) |

Tested on macOS (Apple Silicon) with the Steam game on the `public-beta` branch, v0.114.0.

---

## 1. Install the tools (once)

```bash
brew install uv gh git
gh auth login                              # only needed to download AlphaDefect weights
# .NET 9 SDK in your home folder (no admin needed)
curl -sSL -o /tmp/dotnet-install.sh https://dot.net/v1/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 9.0 --install-dir ~/.dotnet
~/.dotnet/dotnet --version                 # 9.0.x
```

Bot A also needs [`kiro-cli`](https://kiro.dev) installed and logged in (`kiro-cli login`).

## 2. Get the code

```bash
mkdir -p ~/Games && cd ~/Games
git clone https://github.com/haritsE/AgenticSTS.git
cd AgenticSTS && git switch kiro-shim-sts2-v0.114
```

## 3. Build and install the game mod (both bots)

Point the build at your game's data folder, then build:

```bash
cd ~/Games/AgenticSTS/AgenticSTS-Mod/STS2AIAgent
cat > local.props <<EOF
<Project>
  <PropertyGroup>
    <Sts2DataDir>$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64</Sts2DataDir>
  </PropertyGroup>
</Project>
EOF
~/.dotnet/dotnet build -c Release          # expect: 0 Error(s)
```

Copy it into the game's `mods` folder (on macOS this is inside the app bundle):

```bash
MODS="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/MacOS/mods"
mkdir -p "$MODS/STS2AIAgent"
cp bin/Release/net9.0/STS2AIAgent.dll ../build/mods/STS2AIAgent/STS2AIAgent.pck mod_id.json "$MODS/STS2AIAgent/"
```

Start the game from Steam. Open **Mods** on the main menu and turn **STS2 AI Agent** on.
Turn off mods that don't support v0.114 (SpeedX froze the game on run start in testing).
Then check it:

```bash
curl http://127.0.0.1:8128/state          # prints JSON with "screen": "MAIN_MENU"
```

---

## 4a. Bot A: AgenticSTS on Kiro

### Set up (once)

```bash
cd ~/Games/AgenticSTS/AgenticSTS
uv sync --python 3.12                      # Python 3.15 has no wheels yet for some deps
cp .env.example .env
```

Edit `.env` so the bot's "Gemini" calls go to the local Kiro shim. No real key is needed:

```
STS2_MODEL_FAMILY=gemini
STS2_MODEL_FAMILY_FALLBACK=gemini
STS2_GEMINI_BASE_URL=http://127.0.0.1:8765/v1
STS2_GEMINI_API_KEY=kiro-local
```

Build the bot's game-knowledge files from your own game files (the repo does not ship them):

```bash
export DOTNET_ROOT=~/.dotnet PATH="$HOME/.dotnet:$PATH" DOTNET_ROLL_FORWARD=Major
DLL="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64/sts2.dll"
dotnet tool install --tool-path ~/.dotnet/tools ilspycmd --version 9.1.0.7988
~/.dotnet/tools/ilspycmd -p -o /tmp/sts2src "$DLL"
.venv/bin/python -m scripts.sync_upstream_data
.venv/bin/python -m scripts.extract_mechanics_from_dll --dll-path "$DLL"
.venv/bin/python -m scripts.generate_cards_from_dll --dll-path "$DLL" --decompiled-dir /tmp/sts2src
.venv/bin/python -m scripts.generate_items_from_dll --dll-path "$DLL"
```

### Play

With the game open on the main menu:

```bash
~/Games/AgenticSTS/play.sh                 # one run as the Silent
~/Games/AgenticSTS/play.sh --runs 3        # extra args go to scripts.run_agent
```

`play.sh` starts the shim on `127.0.0.1:8765`, then the bot. The bot picks the character, embarks and plays.

### Shim settings (set before `play.sh`)

| Variable | Default | Meaning |
|---|---|---|
| `KIRO_SHIM_MAIN_MODEL` | `claude-sonnet-5.5` | model for main and analysis calls |
| `KIRO_SHIM_FAST_MODEL` | `claude-haiku-5.5` | model for easy plays |
| `KIRO_SHIM_MODE` | `acp` | `acp` keeps `kiro-cli acp` warm (fast); `cli` starts `kiro-cli chat` per call |
| `KIRO_SHIM_POOL` | `2` | warm `kiro-cli` processes per model |

Each call spends Kiro credits (Sonnet 1.3×, Haiku 0.06× per call). The shim's log is `kiro-shim/shim.log`.

---

## 4b. Bot B: AlphaDefect in the live game

### Set up (once)

Get AlphaDefect (code and encoder), Python with torch, and the network for your character:

```bash
cd ~/Games
git clone --filter=blob:none --depth 1 https://github.com/hmty-CHEN/AlphaDefect-Public.git AlphaDefect
cd AlphaDefect
uv venv --python 3.12 .venv && uv pip install --python .venv/bin/python numpy torch
# Ironclad (tested)
gh release download weights-v6 -R hmty-CHEN/AlphaDefect-Public -D weights/files_v6 --pattern ironclad_ema_v24782.pt
(cd weights/files_v6 && grep ironclad_ema_v24782.pt ../SHA256SUMS_v6.txt | shasum -a 256 -c -)
# Silent (tested)
gh release download weights-v4 -R hmty-CHEN/AlphaDefect-Public -D weights/files_v4 --pattern silent_ema_v26428.pt
(cd weights/files_v4 && grep silent_ema_v26428.pt ../SHA256SUMS_v4.txt | shasum -a 256 -c -)
```

| Character | Release | File | Obs format | Tested here |
|---|---|---|---|---|
| Ironclad | `weights-v6` | `ironclad_ema_v24782.pt` | 28 | ✅ |
| Silent | `weights-v4` | `silent_ema_v26428.pt` | 23 | ✅ |
| Necrobinder | `weights-v6` | `necrobinder_raw_v25875.pt` | 28 | not yet |
| Fool | `weights-v5` | `fool_ema_v24181.pt` | 27 | not yet |
| Regent | `weights-v2` | `regent_student_e8.pt` | 20 | not yet |
| Defect | `weights-v1` | `student_e_v165018.pt` | 19 | not yet |

The driver reads the observation format from the checkpoint, so you only pass `--ckpt`.
The checkpoints are pickles (`torch.load(weights_only=False)`), so only use the official release files and check the SHA-256.

Build and install the bridge mod. Build the game mod (step 3) first, because the bridge links against it:

```bash
cd ~/Games/AgenticSTS/alpha-bridge
~/.dotnet/dotnet build -c Release          # expect: 0 Error(s)
MODS="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/MacOS/mods"
mkdir -p "$MODS/AlphaBridge"
cp bin/Release/net9.0/AlphaBridge.dll mod_id.json "$MODS/AlphaBridge/"
```

Restart the game. Both **STS2 AI Agent** and **AlphaDefect Bridge** should be on in **Mods**. Check it:

```bash
curl http://127.0.0.1:8129/health          # {"ok":true,"vocab":2559,...}
```

If `vocab` is 2, the bridge did not find AlphaDefect's `vocab.txt`, and the bot would play blind.
AlphaDefect must be at `~/Games/AlphaDefect`, or set `ALPHABRIDGE_VOCAB` before launching the game.

### Play

1. In the game, start a run as the character whose network you downloaded. The bot does not pick the character.
2. Run the driver from the opening event onward:

```bash
cd ~/Games/AgenticSTS/alpha-bridge
~/Games/AlphaDefect/.venv/bin/python alpha_play.py                                   # Ironclad
~/Games/AlphaDefect/.venv/bin/python alpha_play.py --ckpt ~/Games/AlphaDefect/weights/files_v4/silent_ema_v26428.pt   # Silent
~/Games/AlphaDefect/.venv/bin/python alpha_play.py --once                            # print one choice, play nothing
```

It plays until the run ends. Each choice and the network's top 3 picks go to `alpha_play.log`. Stop it with Ctrl+C at any time and start it again later. It picks up from whatever screen is open.

### What the bot does by itself (like AlphaDefect's engine)

The bot always takes gold and relics with no downside. It submits forced picks, such as "take all" or nothing to pick, and confirms once enough cards are picked. It opens chests and the shop, leaves finished events, and closes overlays. Everything else is the network's choice: fights, potions (in and out of fights), card picks, card rewards, rewards, map paths, events, rest sites, shops, treasure, card packs and Crystal Sphere.

### After changing bridge code

```bash
~/.dotnet/dotnet build -c Release && ./restart_game.sh
```

`restart_game.sh` saves and quits, installs both mods, relaunches the game, and continues the run.

---

## 5. Troubleshooting

| Symptom | Check |
|---|---|
| `Game not reachable. Is STS2 running with the mod?` | `grep -i "STS2AIAgent\|Exception" ~/Library/Application\ Support/SlayTheSpire2/logs/godot.log`. A `TypeLoadException` means the DLL was built for another game version: rebuild (step 3). |
| Mod changes don't show up | The game only loads mods at start. Restart it fully (Cmd+Q). |
| Black screen after "Embark" | Another mod failing on this game version (SpeedX). Turn it off in Mods. |
| `curl :8129/health` fails | AlphaBridge not in `mods/`, turned off, or the game mod wasn't built first. |
| Bridge returns HTTP 500 | `curl http://127.0.0.1:8129/obs.json` shows the C# stack trace. |
| Bot A is slow | Set `KIRO_SHIM_MAIN_MODEL=claude-haiku-5.5` (faster, plays worse). |

## 6. Ports and files

| Port | Who | What |
|---|---|---|
| 8128 | STS2 AI Agent mod | game state and actions (`/state`, `/action`) |
| 8129 | AlphaBridge mod | AlphaDefect frames (`/obs`, `/last.json`, `/act`) |
| 8765 | `kiro-shim` | OpenAI-style API answered by `kiro-cli` (Bot A only) |

All three listen on `127.0.0.1` only. Keys live only in `AgenticSTS/.env`, which git ignores.

More detail: [`alpha-bridge/README.md`](alpha-bridge/README.md) (how the bridge works), [`AgenticSTS-Mod/README.md`](AgenticSTS-Mod/README.md) (the mod's API).
