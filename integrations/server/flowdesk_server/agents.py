"""FlowDesk's agents, each described once: from here come its A2A agent card and its entry in the list of agents.

GET /flowdesk/agents (x-api-key: a computer's A2A key, or the key as a bearer token) lists what this server's agents
are, how to call them and which settings they take, so that an application can offer them all, and those added later,
with nothing about them written in it:

    {"version": 1, "agents": [{
      "id": "web_routine", "name": "Web Routine", "description": "…", "path": "/flowdesk/a2a/routines",
      "model": {"needed": "first run", "images": false}, "timeLimitMinutes": 31,
      "settings": [{"name": "folder", "label": "Folder", "type": "text", "required": false, "help": "…"}]}]}

What a caller can rely on:
- `id` never changes, and `path` starts with /flowdesk/a2a, on this server. `version` rises only when a caller made for
  the earlier one could misread the list; new fields may appear without it.
- A request is an A2A message at `path`: its text is the request, and a data part holds the settings that were filled
  in, by their `name`. A setting's `type` is text, longText, number (`minimum`, `maximum`), boolean or choice
  (`options`).
- `model.needed` says when the agent calls a model: "every run", "first run" (then its learned steps run without one)
  or "never"; `model.images` whether the model must read images.
- `timeLimitMinutes` is how long a run may take: wait at least that long.
- The data part of every answer has the same fields whatever the agent, beside the agent's own: `agent` (its id),
  `status` (succeeded, failed, cancelled, working or needs-input), `text`, `files`, `links` and `steps`: see `common`.

To add an agent: describe it here with `register`, and give it a route at its path.
"""

from __future__ import annotations

import asyncio
from dataclasses import dataclass

from starlette.requests import Request
from starlette.responses import JSONResponse, Response
from starlette.routing import Route

from a2a.types import a2a_pb2 as pb

VERSION = 1
A2A_PATH = "/flowdesk/a2a"
SETTING_TYPES = ("text", "longText", "number", "boolean", "choice")
MODEL_NEEDED = ("every run", "first run", "never")


@dataclass(frozen=True)
class Setting:
    """A setting of an agent, sent under its `name` in the message's data part."""

    name: str
    label: str
    type: str = "text"
    help: str = ""
    required: bool = False
    minimum: int | None = None
    maximum: int | None = None
    options: tuple[str, ...] = ()

    def __post_init__(self):
        if self.type not in SETTING_TYPES:
            raise ValueError(f"The type of {self.name} must be one of {', '.join(SETTING_TYPES)}.")
        if (self.type == "choice") != bool(self.options):
            raise ValueError(f"{self.name}: a choice needs options, and only a choice has them.")

    def public(self) -> dict:
        item = {"name": self.name, "label": self.label, "type": self.type, "required": self.required, "help": self.help}
        if self.minimum is not None:
            item["minimum"] = self.minimum
        if self.maximum is not None:
            item["maximum"] = self.maximum
        if self.options:
            item["options"] = list(self.options)
        return item


@dataclass(frozen=True)
class Skill:
    """The agent card's skill."""

    id: str
    name: str
    description: str
    tags: tuple[str, ...]
    examples: tuple[str, ...]


@dataclass(frozen=True)
class Agent:
    id: str
    name: str
    card_name: str
    description: str
    path: str
    skill: Skill
    model_needed: str
    model_images: bool
    time_limit_minutes: int
    settings: tuple[Setting, ...] = ()

    def __post_init__(self):
        if self.path != A2A_PATH and not self.path.startswith(A2A_PATH + "/"):
            raise ValueError(f"An agent's path starts with {A2A_PATH}.")
        if self.model_needed not in MODEL_NEEDED:
            raise ValueError(f"model_needed must be one of {', '.join(MODEL_NEEDED)}.")

    def public(self) -> dict:
        return {"id": self.id, "name": self.name, "description": self.description, "path": self.path,
                "model": {"needed": self.model_needed, "images": self.model_images},
                "timeLimitMinutes": self.time_limit_minutes, "settings": [s.public() for s in self.settings]}

    def card(self, url: str) -> "pb.AgentCard":
        """The agent's A2A card, for the address it is reached at."""
        scheme = "flowdeskKey"
        return pb.AgentCard(
            name=self.card_name,
            description=self.description,
            version="1.0.0",
            supported_interfaces=[
                pb.AgentInterface(url=url, protocol_binding="JSONRPC", protocol_version="1.0"),
                pb.AgentInterface(url=url, protocol_binding="JSONRPC", protocol_version="0.3"),
            ],
            capabilities=pb.AgentCapabilities(streaming=True, push_notifications=False),
            security_schemes={scheme: pb.SecurityScheme(api_key_security_scheme=pb.APIKeySecurityScheme(
                location="header", name="x-api-key",
                description="The computer's A2A key from the FlowDesk admin page (also accepted as a bearer token)."))},
            security_requirements=[pb.SecurityRequirement(schemes={scheme: pb.StringList()})],
            default_input_modes=["text/plain", "application/json"],
            default_output_modes=["text/plain", "application/json"],
            skills=[pb.AgentSkill(id=self.skill.id, name=self.skill.name, description=self.skill.description,
                                  tags=list(self.skill.tags), examples=list(self.skill.examples))],
        )


_agents: dict[str, Agent] = {}


def register(agent: Agent) -> Agent:
    if agent.id in _agents:
        raise ValueError(f"There is already an agent {agent.id}.")
    _agents[agent.id] = agent
    return agent


def listed() -> list[Agent]:
    """The agents, in the order they were added."""
    return list(_agents.values())


# ---- the agents ----------------------------------------------------------------------------

DESKTOP_TASK = register(Agent(
    id="desktop_task",
    name="Desktop Task",
    card_name="FlowDesk",
    description=(
        "Runs a task on one paired Windows, Mac or Linux computer with FlowDesk, a desktop agent that sees the "
        "screen and uses the mouse and keyboard, in any application installed there (such as Excel or an ERP "
        "with no API). Send step-by-step instructions as text. FlowDesk asks before it saves or submits, and "
        "asks when a value is missing: show those questions to the person and send their answer back. For a "
        "spreadsheet, say which cell each value goes in (for example B3) and give calculated cells as formulas "
        "(=SUM(B2:B10)) rather than numbers you worked out. Each key belongs to one computer, which runs one task "
        "at a time."
    ),
    path=A2A_PATH,
    skill=Skill(
        id="computer-use",
        name="Run a task on the desktop",
        description=("Operates the computer's applications like a person would: opens them, fills in forms and "
                     + "spreadsheets, saves. Returns FlowDesk's summary and the steps it took."),
        tags=("computer-use", "desktop", "automation", "rpa"),
        examples=("Open the ERP, go to Customers > New, enter Ada Lovelace (ada@example.com) and save.",
                  "In Excel, open Book1 and type the quarterly totals into B2:B5."),
    ),
    model_needed="every run",
    model_images=True,
    time_limit_minutes=30,
    settings=(
        Setting("application", "Application",
                help="The application to use, as named on the computer (for example Excel)."),
        Setting("maxSteps", "Most Steps", "number", minimum=1, maximum=500,
                help="The most steps the task may take. Empty: the FlowDesk server's setting."),
    ),
))

WEB_SEARCH = register(Agent(
    id="web_search",
    name="Web Search",
    card_name="FlowDesk web search",
    description=(
        "Searches the web from one paired computer and answers with sources. Send the question as text, the way "
        "you would ask a person (for example: who designed the Eiffel Tower, and when was it built?). FlowDesk "
        "searches, reads the top pages, and answers with citations like [1] and a numbered list of sources. Use "
        "it for every question whose answer can change over time (winners, results, news, prices, versions, "
        "schedules, who holds a role), even when you think you know: your own knowledge may be out of date. Quote "
        "its sources when you answer. Searches run "
        "beside the computer's desktop tasks and do not disturb them."
    ),
    path=A2A_PATH + "/search",
    skill=Skill(
        id="web-search",
        name="Search the web",
        description="Answers a question from the web's top results, citing the pages it read.",
        tags=("search", "web", "research"),
        examples=("What is the latest stable version of Python?", "Opening hours of the city library this weekend"),
    ),
    model_needed="every run",
    model_images=False,
    time_limit_minutes=2,
    settings=(
        Setting("maxPages", "Pages to Read", "number", minimum=1, maximum=5,
                help="How many of the top pages to read. Empty: FlowDesk's own choice."),
    ),
))

WEB_ROUTINE_EXAMPLE = ("Open https://example.org/reports, choose March as the month, click Search and download the PDF "
                       + "files")

WEB_ROUTINE = register(Agent(
    id="web_routine",
    name="Web Routine",
    card_name="FlowDesk web routines",
    description=(
        "Does work on websites on one paired computer, in its own browser: open a web address, choose values, "
        "search, collect the links of a list across all its pages and download the files, saved in the download "
        "folder set in FlowDesk there. Say what to do in plain words, with the web address, for example: Open "
        "https://…, choose Reports as the category, click Search and download the PDF files. The first time, "
        "FlowDesk does it with its model and keeps the steps; the next time the same request is made (with the "
        "same or other values, such as another category), the steps run without the model. The answer says what "
        "was saved, where, and what failed."
    ),
    path=A2A_PATH + "/routines",
    skill=Skill(
        id="web-routine",
        name="Do web work",
        description="Does a website task said in plain words, and reports the files it saved.",
        tags=("web", "routine", "download", "automation"),
        examples=(WEB_ROUTINE_EXAMPLE,),
    ),
    model_needed="first run",
    model_images=False,
    time_limit_minutes=31,  # FlowDesk itself stops a run after 30 minutes, with a reason
    settings=(
        Setting("folder", "Folder", help="A folder inside the computer's download folder for the files."),
    ),
))


# ---- the fields every answer has -----------------------------------------------------------

SUCCEEDED, FAILED, CANCELLED, WORKING, NEEDS_INPUT = "succeeded", "failed", "cancelled", "working", "needs-input"
MAX_STEPS_SENT = 500
MAX_STEP_TEXT = 1000


def steps_of(lines) -> list[dict]:
    """Lines of what was done, as the common `steps`: [{"step": number, "text": line}]. A line may be a pair with its
    own step number."""
    steps = []
    for index, line in enumerate(lines, 1):
        number, text = line if isinstance(line, tuple) else (index, line)
        steps.append({"step": number, "text": str(text)[:MAX_STEP_TEXT]})
    return steps[-MAX_STEPS_SENT:]


def common(agent: Agent, status: str, text: str, data: dict | None = None, *, files=(), links=(), steps=()) -> dict:
    """An answer's data part: the fields that are the same for every agent, with the agent's own (`data`), which keep
    their values.
    - files: [{"name", "status" (saved, alreadyThere, failed), "url", "bytes", "title", "error"}]
    - links: [{"title", "url"}]
    - steps: [{"step", "text"}]"""
    return {"agent": agent.id, "status": status, "text": text, "files": list(files), "links": list(links),
            "steps": list(steps), **(data or {})}


# ---- the list ------------------------------------------------------------------------------


async def list_agents(request: Request) -> Response:
    from .a2a import _api_key
    from .server import get_device_store

    if await asyncio.to_thread(get_device_store().find_by_a2a_key, _api_key(request)) is None:
        return JSONResponse({"error": "Send this computer's A2A key from the FlowDesk admin page in the x-api-key header "
                                      "(or as a bearer token)."}, 401,
                            headers={"WWW-Authenticate": "Bearer", "Cache-Control": "no-store"})
    return JSONResponse({"version": VERSION, "agents": [a.public() for a in listed()]},
                        headers={"Cache-Control": "no-store"})


routes = [Route("/flowdesk/agents", list_agents, methods=["GET"])]
