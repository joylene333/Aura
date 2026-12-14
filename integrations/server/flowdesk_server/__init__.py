"""The FlowDesk server: FlowDesk computers connect to it, and A2A clients such as Langflow's A2A Agent
component send them tasks through it."""

from .config import FlowDeskConfig, get_config

__all__ = ["FlowDeskConfig", "get_config"]
