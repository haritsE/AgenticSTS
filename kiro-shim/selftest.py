"""Send one text call and one tool call through the bot's own backend to the Kiro shim."""
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "AgenticSTS"))

import config  # noqa: E402,F401  (loads .env)
from src.brain.v2_backend import V2Backend  # noqa: E402

b = V2Backend()
tools = [{
    "name": "play_card",
    "description": "Play a card",
    "input_schema": {"type": "object",
                     "properties": {"card": {"type": "string"}, "target": {"type": "integer"}},
                     "required": ["card"]},
}]
for model, t in [("gemini-3-flash-preview", None), ("gemini-3.1-pro-preview", tools)]:
    r = b.call(
        system="You play Slay the Spire 2.",
        messages=[{"role": "user", "content": "Hand: Strike, Defend. Enemy 0 has 6 HP. What do you do?"}],
        provider="openai_compatible", model=model, tools=t,
        tool_choice={"type": "any"} if t else None, tier="strategic",
    )
    print(model, "| text:", b.extract_text(r)[:80], "| tools:", b.extract_tool_uses(r))
