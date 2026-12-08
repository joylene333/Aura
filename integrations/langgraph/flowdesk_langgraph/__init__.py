"""Run FlowDesk computer-use tasks from a LangGraph agent."""

from .card import COMPONENT_NAME
from .config import FlowDeskConfig, get_config
from .tool import (
    FlowDeskAgentState,
    FlowDeskMiddleware,
    create_list_computers_tool,
    create_run_on_desktop_tool,
    reply_from_resume,
)

__all__ = [
    "COMPONENT_NAME",
    "FlowDeskAgentState",
    "FlowDeskConfig",
    "FlowDeskMiddleware",
    "create_list_computers_tool",
    "create_run_on_desktop_tool",
    "get_config",
    "reply_from_resume",
]
