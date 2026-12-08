#!/bin/zsh
# Start the Kiro shim, then the AgenticSTS bot. Open the game (mod on) first.
# Usage: ./play.sh            -> one run
#        ./play.sh --runs 3   -> extra args go to run_agent
cd "${0:A:h}"
python3 kiro-shim/kiro_shim.py > kiro-shim/shim.log 2>&1 &
SHIM=$!
trap 'kill $SHIM 2>/dev/null' EXIT
sleep 1
cd AgenticSTS
.venv/bin/python -m scripts.run_agent --steps 500 --runs 1 "$@"
