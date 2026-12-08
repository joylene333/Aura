"""A deep agent that can hand desktop work to FlowDesk. Served by `langgraph dev` from langgraph.json.

The agent gathers data (here: with whatever tools you give it) and calls `run_on_desktop` to have
FlowDesk type it into a desktop application on the user's computer. The run appears live in the chat,
and approvals and questions are asked there.
"""

from __future__ import annotations

import os

from deepagents import create_deep_agent

from flowdesk_langgraph import FlowDeskMiddleware

SYSTEM_PROMPT = """\
You help business users move data into the desktop applications they work with, such as a legacy
ERP that has no API. Gather and check the data first, then hand the typing to the user's computer
with run_on_desktop: give it numbered, concrete steps (application, screen, fields in order, how to
save) and the values as structured `data`. FlowDesk shows its progress in the chat and asks the user
there before it saves anything. Report back what FlowDesk did, using its summary.
Never work numbers out yourself: use calculate for every total, tax, discount or other calculation. For a
spreadsheet, have FlowDesk enter formulas instead, so the sheet does the arithmetic and stays live."""


def agent_model():
    """The chat agent's own model. With AGENT_BASE_URL set, any OpenAI-compatible server (OpenAI,
    OpenRouter, vLLM, Ollama, LM Studio, ...) with AGENT_MODEL and AGENT_API_KEY; otherwise a
    LangChain model id such as "anthropic:claude-opus-5-5" (whose key comes from its usual variable)."""
    base_url = os.getenv("AGENT_BASE_URL", "").strip()
    if base_url:
        from langchain_openai import ChatOpenAI

        return ChatOpenAI(
            model=os.getenv("AGENT_MODEL") or "gpt-4.1",
            base_url=base_url,
            api_key=os.getenv("AGENT_API_KEY") or "no-key",  # local servers often need none
        )
    return os.getenv("AGENT_MODEL") or "anthropic:claude-opus-5-5"


agent = create_deep_agent(
    model=agent_model(),
    tools=[],
    system_prompt=SYSTEM_PROMPT,
    middleware=[FlowDeskMiddleware(require_approval=True)],
)
