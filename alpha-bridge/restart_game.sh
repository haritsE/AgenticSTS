#!/bin/zsh
# Save & quit the run, install freshly built mods, relaunch the game, continue the run.
MODS="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/MacOS/mods"
pkill -f alpha_play.py
curl -s -XPOST -H 'Content-Type: application/json' -d '{"action":"save_and_quit"}' http://127.0.0.1:8128/action >/dev/null
sleep 3
P=$(pgrep -f "MacOS/Slay the Spire 2")
osascript -e 'tell application id "com.megacrit.SlayTheSpire2" to quit' 2>/dev/null
for i in {1..20}; do pgrep -f "MacOS/Slay the Spire 2" >/dev/null || break; sleep 1; done
pgrep -f "MacOS/Slay the Spire 2" >/dev/null && [ -n "$P" ] && kill $P
sleep 2
HERE="${0:A:h}"
cp "$HERE/../AgenticSTS-Mod/STS2AIAgent/bin/Release/net9.0/STS2AIAgent.dll" "$MODS/STS2AIAgent/"
cp "$HERE/bin/Release/net9.0/AlphaBridge.dll" "$MODS/AlphaBridge/"
open "steam://rungameid/2868840"
for i in {1..60}; do
  [ "$(curl -s -m 2 -o /dev/null -w '%{http_code}' http://127.0.0.1:8129/health)" = 200 ] && break
  sleep 2
done
for i in {1..20}; do
  sleep 3
  curl -s -XPOST -H 'Content-Type: application/json' -d '{"action":"continue_run"}' http://127.0.0.1:8128/action | grep -q '"ok": *true' && { echo "run continued"; break; }
done
sleep 8
echo "game ready"
