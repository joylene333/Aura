"""FlowDesk Trial: a harmless test block. It contacts no computer, no FlowDesk server and no model.

It checks three things in this copy of Langflow, before the real FlowDesk component is built:

1. one block can give an Agent several tools;
2. the block can read which model the Agent it is connected to uses;
3. a tool that appears later arrives switched off, and the choices already made are kept.

Its report names the provider and the model. It never shows a key or an address.
"""

from __future__ import annotations

from langchain_core.tools import StructuredTool
from pydantic import BaseModel, Field

from lfx.custom.custom_component.component import Component
from lfx.io import BoolInput, DropdownInput, MultilineInput, Output
from lfx.schema.message import Message

AGENTS = {
    "desktop_task": ("Desktop Task", "Works in the applications on the person's computer."),
    "web_search": ("Web Search", "Searches the web and answers with sources."),
    "web_routine": ("Web Routine", "Does a task on a website and collects its files and links."),
}
NEW_AGENT = {"new_agent": ("New Agent", "Stands for an agent FlowDesk gains later.")}
AGENT_IDS = {name: agent for agent, (name, _) in (AGENTS | NEW_AGENT).items()}


class TrialRequest(BaseModel):
    request: str = Field(description="What to do, in plain words.")


class FlowDeskTrialComponent(Component):
    display_name = "FlowDesk Trial"
    description = "A harmless test block: checks what one FlowDesk component can do here. Delete it after the test."
    icon = "FlaskConical"
    name = "FlowDeskTrial"

    inputs = [
        DropdownInput(
            name="agent",
            display_name="Agent",
            info="Used when the block is a plain step in a flow.",
            options=[name for name, _ in AGENTS.values()],
            value="Desktop Task",
        ),
        MultilineInput(
            name="request",
            display_name="Request",
            info="Any text. Nothing is done with it.",
            value="test",
            tool_mode=True,
        ),
        BoolInput(
            name="add_new_agent",
            display_name="Pretend FlowDesk gained an agent",
            info="Turn this on to check that a new tool arrives switched off.",
            value=False,
            real_time_refresh=True,
        ),
    ]

    outputs = [Output(display_name="Report", name="report", method="trial_report")]

    async def trial_report(self) -> Message:
        return Message(text=self._report(AGENT_IDS.get(self.agent, "desktop_task"), self.request))

    # ---- check 1: one block, several tools ----

    async def _get_tools(self) -> list:
        agents = AGENTS | (NEW_AGENT if self.add_new_agent else {})
        return [self._tool(agent, name, description) for agent, (name, description) in agents.items()]

    def _tool(self, agent: str, name: str, description: str) -> StructuredTool:
        async def run(request: str) -> str:
            return self._report(agent, request)

        tool_name = f"flowdesk_trial_{agent}"
        return StructuredTool(
            name=tool_name,
            description=f"FlowDesk {name}. {description}",
            coroutine=run,
            args_schema=TrialRequest,
            handle_tool_error=True,
            tags=[tool_name],
            metadata={"display_name": f"FlowDesk {name}", "display_description": f"FlowDesk {name}. {description}"},
        )

    # ---- check 3: a new tool arrives switched off ----

    async def _build_tools_metadata_input(self):
        saved = getattr(self, "tools_metadata", None)
        before = {item["tags"][0]: item for item in saved if item.get("tags")} if isinstance(saved, list) else {}
        built = await super()._build_tools_metadata_input()
        for item in built.value if before else []:
            old = before.get(item["tags"][0])
            if old is None:
                item["status"] = False
                continue
            item["status"] = old.get("status", True)
            item["name"] = old.get("name", item["name"])
            item["description"] = old.get("description", item["description"])
            item["approval_actions"] = old.get("approval_actions") or []
        self.tools_metadata = built.value
        return built

    # ---- check 2: the connected Agent's model ----

    def _connected_agents(self) -> list[tuple[str, dict]]:
        """The name and settings of each block this one's tools go into, when that block has a model setting."""
        graph = getattr(self, "graph", None)
        if graph is None or type(graph).__name__ == "PlaceholderGraph":  # the block runs outside a flow
            return []
        found = []
        for edge in graph.edges:
            if edge.source_id != self.get_id():
                continue
            node = graph.get_vertex(edge.target_id).data.get("node") or {}
            template = node.get("template") or {}
            if "model" in template or "agent_llm" in template:
                found.append((node.get("display_name") or edge.target_id, template))
        return found

    def _report(self, agent: str, request: str) -> str:
        lines = [f"FLOWDESK TRIAL: the tool for '{agent}' ran.", f"Request received: {request}"]
        try:
            agents = self._connected_agents()
        except Exception as error:  # noqa: BLE001 - the report is the point: say what is different in this copy
            return "\n".join([*lines, f"Check 2 FAILED: the flow's connections cannot be read ({type(error).__name__}: {error})"])
        if not agents:
            lines.append("Check 2: no Agent is connected to this block's tools.")
        for name, template in agents:
            lines += self._describe(name, template)
        return "\n".join(lines)

    def _describe(self, name: str, template: dict) -> list[str]:
        def value(field: str):
            return (template.get(field) or {}).get("value")

        model = value("model")
        if isinstance(model, list) and model and isinstance(model[0], dict):
            provider, model_name = model[0].get("provider"), model[0].get("name")
        else:  # the older Agent block keeps them in two settings
            provider, model_name = value("agent_llm"), value("model_name")
            model = [{"provider": provider, "name": model_name, "metadata": {}}]
        if not provider or not model_name:
            shape = type(value("model")).__name__
            problem = (
                f"Check 2 FAILED: the Agent '{name}' is connected, but no model is picked in its list, "
                f"or a separate model block is connected to it (setting type: {shape})."
            )
            return [problem]
        own_key = "yes" if value("api_key") else "no"
        return [
            f"Check 2 OK: Agent '{name}' uses provider '{provider}', model '{model_name}'.",
            f"The Agent has its own API key setting filled in: {own_key}",
            self._can_open(model),
        ]

    def _can_open(self, model: list) -> str:
        """Whether the provider can be set up from its name alone, as the model gateway will do. Sends nothing to it."""
        try:
            from lfx.base.models.unified_models import get_llm

            llm = get_llm(model=model, user_id=self.user_id)
        except Exception as error:  # noqa: BLE001 - only the kind of error: its text could name an address
            return f"The provider can be opened by name: NO ({type(error).__name__})"
        return f"The provider can be opened by name: yes ({type(llm).__name__})"
