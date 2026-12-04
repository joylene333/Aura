"""A deep agent that can hand desktop work to Aura. Served by `langgraph dev` from langgraph.json.

The agent gathers data (here: with whatever tools you give it) and calls `run_on_desktop` to have
Aura type it into a desktop application on the user's computer. The run appears live in the chat,
and approvals and questions are asked there.
"""

from __future__ import annotations

import os

from deepagents import create_deep_agent

from aura_langgraph import AuraDesktopMiddleware

SYSTEM_PROMPT = """\
You help business users move data into the desktop applications they work with, such as a legacy
ERP that has no API. Gather and check the data first, then hand the typing to the user's computer
with run_on_desktop: give it numbered, concrete steps (application, screen, fields in order, how to
save) and the values as structured `data`. Aura shows its progress in the chat and asks the user
there before it saves anything. Report back what Aura did, using its summary."""

agent = create_deep_agent(
    model=os.getenv("AGENT_MODEL", "anthropic:claude-opus-5-5"),
    tools=[],
    system_prompt=SYSTEM_PROMPT,
    middleware=[AuraDesktopMiddleware(require_approval=True)],
)
