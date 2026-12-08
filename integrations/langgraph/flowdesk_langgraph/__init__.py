"""Run FlowDesk computer-use tasks from a LangGraph agent."""

from .calculator import CalculationError, calculate, create_calculator_tool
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
    "CalculationError",
    "FlowDeskAgentState",
    "FlowDeskConfig",
    "FlowDeskMiddleware",
    "calculate",
    "create_calculator_tool",
    "create_list_computers_tool",
    "create_run_on_desktop_tool",
    "get_config",
    "reply_from_resume",
]
