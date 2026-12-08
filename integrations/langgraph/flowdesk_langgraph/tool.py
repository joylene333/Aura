"""The `run_on_desktop` tool and the middleware that adds it to a LangChain / deep agent.

While FlowDesk works, the tool streams a live card into the chat (screenshot, what the model said,
what it did). When FlowDesk asks for approval or for a missing value, the tool pauses the run with a
LangGraph interrupt in the Agent Inbox format, so Agent Chat UI shows Accept / Respond / Ignore.
The answer is sent back to FlowDesk and the card continues.

How resuming works: LangGraph re-runs an interrupted tool from the start and hands each
`interrupt()` call its saved answer, in order. The tool therefore keys the FlowDesk task on the tool
call id, replays the task's events from the broker, re-asks the same questions in the same order
(each gets its saved answer at once) and only forwards an answer FlowDesk is still waiting for.
"""

from __future__ import annotations

import asyncio
import json
import logging
import time
import uuid
from collections.abc import Callable
from typing import Annotated, Any, NotRequired, Sequence

from langchain.agents import AgentState
from langchain.agents.middleware import AgentMiddleware
from langchain.tools import ToolRuntime, tool
from langchain_core.messages import AIMessage
from langgraph.graph.ui import AnyUIMessage, push_ui_message, ui_message_reducer
from langgraph.types import interrupt

from . import protocol as p
from .broker import Broker, get_broker
from .calculator import create_calculator_tool
from .card import COMPONENT_NAME, Card
from .config import FlowDeskConfig, get_config
from .screenshots import screenshot_url
from .settings import current_llm_settings, llm_settings_problem
from .watchdog import GONE, check_task, dispatched_event, is_waiting

logger = logging.getLogger("flowdesk_langgraph")

LlmProvider = Callable[[dict], dict]
"""Given the run's RunnableConfig, returns FlowDesk's LLM settings: {provider, model, apiKey, endpoint?}."""


class FlowDeskAgentState(AgentState):
    """Adds the `ui` channel Agent Chat UI reads generative UI messages from."""

    ui: NotRequired[Annotated[Sequence[AnyUIMessage], ui_message_reducer]]


_PLATFORM_LABELS = {"macos": ", Mac", "linux": ", Linux"}

RUN_ON_DESKTOP_DESCRIPTION = """\
Runs a task on the user's own computer (Windows, Mac or Linux) with FlowDesk, a desktop agent that sees the screen and
uses the mouse and keyboard. Use it for desktop applications that have no API, such as a legacy ERP:
for example entering data you have already gathered into its forms. FlowDesk opens the applications
installed on that computer by name (as the user calls them, or as the Start menu, a Mac's Applications
folder or a Linux applications menu shows them).

Give step-by-step instructions (which application, which screen, which fields, how to save) and pass
the values to enter as `data`. For a spreadsheet, say which cell each value goes in (for example B3), and
give calculated cells as formulas (=SUM(B2:B10)) rather than numbers you worked out, so the spreadsheet does
the arithmetic. Where a form needs a calculated value, work it out exactly first (with the calculate tool, if you
have it) and pass the result in `data`. The user watches the run live in the chat and is asked there when
FlowDesk needs approval or a missing value. Returns how the task ended and FlowDesk's summary.
Run one desktop task at a time."""


class DesktopUnavailable(Exception):
    pass


def _ai_message_for(state: dict, tool_call_id: str) -> AIMessage | None:
    for message in reversed(state.get("messages", []) if isinstance(state, dict) else []):
        if isinstance(message, AIMessage) and any(c.get("id") == tool_call_id for c in message.tool_calls):
            return message
    return None


def _human_interrupt(request: dict, computer: str, config: FlowDeskConfig) -> dict:
    """An Agent Inbox `HumanInterrupt`, which Agent Chat UI renders with action buttons."""
    approval = request.get("kind") == p.KIND_APPROVAL
    prompt = (request.get("prompt") or "").strip()
    lines = [
        f"**FlowDesk needs your approval** on *{computer}*" if approval else f"**FlowDesk has a question** on *{computer}*",
        "",
        prompt,
    ]
    if request.get("screenshotId"):
        lines += ["", f"![What FlowDesk sees]({screenshot_url(config, request['screenshotId'])})"]
    lines += [
        "",
        "*Accept* to let FlowDesk continue, or *respond* with what to do instead. *Ignore* stops the task."
        if approval
        else "*Respond* with the answer. *Ignore* stops the task.",
    ]
    return {
        "action_request": {
            "action": "Approve desktop step" if approval else "Answer FlowDesk",
            "args": {"computer": computer, "question": prompt},
        },
        "config": {
            "allow_accept": approval,
            "allow_respond": True,
            "allow_edit": False,
            "allow_ignore": True,
        },
        "description": "\n".join(lines),
    }


_YES = {"yes", "y", "ok", "okay", "approve", "approved", "accept", "go", "go ahead", "continue", "true"}


def reply_from_resume(resume: Any, request: dict) -> dict:
    """Maps what the chat sent back (Agent Inbox responses, or a plain value) to FlowDesk's reply."""
    approval = request.get("kind") == p.KIND_APPROVAL
    if isinstance(resume, list):
        resume = resume[0] if resume else None

    kind, text = None, None
    if isinstance(resume, dict) and "type" in resume:
        rtype, args = resume.get("type"), resume.get("args")
        if rtype == "accept":
            kind = p.REPLY_APPROVED if approval else p.REPLY_ANSWERED
            text = None if approval else _text(args)
        elif rtype == "response":
            kind, text = (p.REPLY_REJECTED if approval else p.REPLY_ANSWERED), _text(args)
        elif rtype == "edit":
            kind, text = p.REPLY_ANSWERED, _text(args)
        else:
            kind = p.REPLY_DISMISSED
    elif isinstance(resume, bool):
        kind = p.REPLY_APPROVED if (resume and approval) else (p.REPLY_ANSWERED if resume else p.REPLY_REJECTED)
        text = None if approval else str(resume).lower()
    elif resume is None:
        kind = p.REPLY_DISMISSED
    else:
        text = _text(resume)
        if approval:
            kind = p.REPLY_APPROVED if text.strip().lower().rstrip(".!") in _YES else p.REPLY_REJECTED
        else:
            kind = p.REPLY_ANSWERED

    reply = {"taskId": request.get("taskId"), "requestId": request.get("requestId"), "kind": kind}
    if text:
        reply["text"] = text
    return reply


def _text(value: Any) -> str:
    if value is None:
        return ""
    if isinstance(value, str):
        return value
    if isinstance(value, dict) and isinstance(value.get("args"), dict):
        value = value["args"]
    return json.dumps(value, ensure_ascii=False)


def _ui_event(name: str, props: dict, card_id: str, message: AIMessage | None, config: dict, merge: bool = False) -> dict:
    """The same shape `push_ui_message` produces, for streaming without writing to state."""
    metadata = {"merge": merge, "run_id": config.get("run_id"), "tags": config.get("tags"), "name": config.get("run_name")}
    if message is not None and message.id:
        metadata["message_id"] = message.id
    return {"type": "ui", "id": card_id, "name": name, "props": props, "metadata": metadata}


def _result_text(card: Card) -> str:
    outcome = {
        "succeeded": "finished the task",
        "cancelled": "stopped before finishing",
        "failed": "could not finish the task",
    }.get(card.status, card.status)
    parts = [f"FlowDesk {outcome} on {card.computer}."]
    if card.summary:
        parts.append(f"FlowDesk's summary: {card.summary}")
    if card.answers:
        answered = "; ".join(f"{a.get('prompt')!r} -> {a.get('kind')}{(': ' + a['text']) if a.get('text') else ''}" for a in card.answers)
        parts.append(f"The user was asked in the chat: {answered}")
    steps = card.steps_taken if card.steps_taken is not None else (max(card.steps) if card.steps else 0)
    parts.append(f"Steps taken: {steps}.")
    return "\n".join(parts)


def _app_names(device_id: str) -> dict[str, str] | None:
    """The names mapped on the admin page for this computer (names only, never paths)."""
    from .server import get_device_store

    device = get_device_store().get(device_id)
    return dict(device.app_names) if device and device.app_names else None


async def _pick_device(broker: Broker, computer: str | None, user: str | None) -> tuple[str, dict]:
    statuses = await broker.list_statuses()
    mine = {k: s for k, s in statuses.items() if not user or not s.get("owner") or s.get("owner") == user}
    if not mine:
        raise DesktopUnavailable(
            "No FlowDesk computer is online for this user. Ask the user to start FlowDesk on their computer "
            "(it runs in the system tray) and make sure it is paired with this server."
        )
    if computer:
        wanted = computer.strip().lower()
        matches = {k: s for k, s in mine.items()
                   if wanted in ((s.get("name") or "").lower(), (s.get("machineName") or "").lower(), k)}
        if not matches:
            names = ", ".join(sorted(s.get("name") or k for k, s in mine.items()))
            raise DesktopUnavailable(f"No online computer is called {computer!r}. Online: {names}.")
        mine = matches
    if len(mine) > 1:
        idle = {k: s for k, s in mine.items() if s.get("state", "idle").lower() == "idle"}
        if len(idle) == 1:
            mine = idle
        else:
            names = ", ".join(sorted(s.get("name") or k for k, s in mine.items()))
            raise DesktopUnavailable(f"Several computers are online ({names}). Call again with `computer` set to one of them.")
    device_id, status = next(iter(mine.items()))
    return device_id, status


FREE_SECONDS = 15.0
"""How long a new task waits for FlowDesk to stop a task nobody is waiting for any more."""


async def _make_room(broker: Broker, device_id: str, status: dict, thread_id: str, tool_call_id: str,
                     siblings: set[str]) -> str | None:
    """Stops the computer's current task if nobody is waiting for it: an earlier request from this same chat
    (the chat moved on without answering it), or one whose chat run has ended. Returns a message for the
    model if the computer stays busy."""
    current = status.get("currentTaskId")
    if not current:
        return None
    events = await broker.read_events(current, 0)
    sent = dispatched_event(events)
    superseded = (thread_id != "no-thread" and sent.get("threadId") == thread_id
                  and sent.get("toolCallId") not in siblings | {tool_call_id})
    if superseded or await check_task(broker, current, events) == GONE:
        logger.info("Stopping task %s, which nobody is waiting for, to start a new one", current)
        await broker.send_to_device(device_id, {"type": p.CANCEL, "taskId": current})
        deadline = time.monotonic() + FREE_SECONDS
        while time.monotonic() < deadline:
            await asyncio.sleep(0.2)
            now = (await broker.list_statuses()).get(device_id)
            if now is None:
                break
            if now.get("currentTaskId") != current:
                return None
    name = status.get("name") or device_id
    if is_waiting(events):
        prompt = (events[-1].get("request") or {}).get("prompt")
        asked = f" ({prompt!r})" if prompt else ""
        return (f"FlowDesk on {name} is waiting for an answer in another chat{asked}. Tell the user to answer it there "
                "(or choose Ignore), or to press Stop in FlowDesk, then try again.")
    return (f"FlowDesk on {name} is busy with a task from another chat. Tell the user to wait for it to finish, or to "
            "stop it in that chat or in FlowDesk, then try again.")


POLL_SECONDS = 5.0
"""How long the tool waits for news from FlowDesk before it checks that the computer is still on the task."""

LOST_TASK_GRACE_SECONDS = 20.0
"""How long FlowDesk may be connected without the task before the tool gives up on it."""


def _lost_task(status: dict | None, task_id: str, dispatched_at: float | None) -> bool:
    """FlowDesk (re)connected after the task was sent and is not working on it."""
    if not status or not dispatched_at:
        return False
    connected_at = status.get("connectedAt")
    return bool(connected_at and connected_at > dispatched_at and status.get("currentTaskId") != task_id)


def create_run_on_desktop_tool(
    *,
    llm: LlmProvider | None = None,
    require_approval: bool = True,
    allow_questions: bool = True,
    max_steps: int | None = None,
    timeout_seconds: int | None = None,
    offline_grace_seconds: int = 600,
    component_name: str = COMPONENT_NAME,
    name: str = "run_on_desktop",
):
    """Builds the tool. `llm` supplies FlowDesk's model and key per run (default: FLOWDESK_LLM_* settings)."""

    @tool(name, description=RUN_ON_DESKTOP_DESCRIPTION)
    async def run_on_desktop(
        instructions: Annotated[str, "Step-by-step instructions: which application and screen, which fields, how to save."],
        runtime: ToolRuntime,
        data: Annotated[dict | list | None, "The values to enter, as a JSON object or a list of objects."] = None,
        application: Annotated[str | None, "The application to open first, by the name the user uses or its Start menu name, e.g. \"Excel\"."] = None,
        computer: Annotated[str | None, "Which paired computer to use, when the user has more than one online."] = None,
    ) -> str:
        config = get_config()
        broker = get_broker()
        run_config = runtime.config or {}
        configurable = run_config.get("configurable", {})
        thread_id = configurable.get("thread_id") or "no-thread"
        user = configurable.get("langgraph_auth_user_id") or None
        key = f"{thread_id}:{runtime.tool_call_id}"
        message = _ai_message_for(runtime.state, runtime.tool_call_id)
        card_id = f"flowdesk-{runtime.tool_call_id}"

        task_id = await broker.get_session(key)
        if task_id is None:
            try:
                device_id, status = await _pick_device(broker, computer, user)
            except DesktopUnavailable as e:
                return str(e)
            siblings = {c.get("id") for c in (message.tool_calls if message else [])}
            if (busy := await _make_room(broker, device_id, status, str(thread_id), runtime.tool_call_id, siblings)) is not None:
                return busy
            task_id = await broker.claim_session(key, uuid.uuid4().hex)
            if await broker.get_task_device(task_id) is None:
                await broker.set_task_device(task_id, device_id)
                await broker.append_event(task_id, {"type": "dispatched", "computer": status.get("name") or device_id, "at": time.time(),
                                                    "threadId": str(thread_id), "toolCallId": runtime.tool_call_id})
                request = {
                    "taskId": task_id,
                    "instructions": instructions,
                    "data": data,
                    "application": application,
                    "applicationNames": _app_names(device_id),
                    "llm": (llm(run_config) if llm else current_llm_settings(config)),
                    "maxSteps": max_steps,
                    "timeoutSeconds": timeout_seconds,
                    "allowUserInput": allow_questions or require_approval,
                    "requireApproval": require_approval,
                    "metadata": {"threadId": str(thread_id), "toolCallId": runtime.tool_call_id},
                }
                request = {k: v for k, v in request.items() if v is not None}
                llm_settings = request["llm"]
                key_optional = llm_settings.get("provider") == "openai-compatible" and llm_settings.get("endpoint")
                if problem := llm_settings_problem(llm_settings):
                    await broker.append_event(task_id, {"type": "error", "message": problem})
                elif not llm_settings.get("apiKey") and not key_optional:
                    await broker.append_event(task_id, {"type": "error", "message":
                        "No model is set up for FlowDesk. Enter one on this server's admin page (/flowdesk/), or set FLOWDESK_LLM_API_KEY."})
                elif not await broker.send_to_device(device_id, {"type": p.START, "task": request}):
                    await broker.append_event(task_id, {"type": "error", "message": "The computer went offline before the task could start."})

        device_id = await broker.get_task_device(task_id)
        events = await broker.read_events(task_id, 0)
        dispatched = next((e for e in events if e.get("type") == "dispatched"), {})
        computer_name = dispatched.get("computer") or device_id or "computer"
        card = Card(task_id=task_id, computer=computer_name, instructions=instructions, config=config)

        def stream(final: bool = False) -> None:
            props = card.props()
            if final:
                # Written to state, so the card stays in the thread after the run.
                push_ui_message(component_name, props, id=card_id, message=message)
            elif runtime.stream_writer is not None:
                runtime.stream_writer(_ui_event(component_name, props, card_id, message, run_config))

        cursor = 0
        offline_since: float | None = None
        lost_since: float | None = None
        last_push = 0.0
        try:
            while True:
                new = await broker.wait_events(task_id, cursor, timeout=POLL_SECONDS)
                if not new:
                    # FlowDesk reconnects by itself after a network blip; give up only after a long outage.
                    status = (await broker.list_statuses()).get(device_id)
                    offline_since = None if status else (offline_since or time.monotonic())
                    if offline_since and time.monotonic() - offline_since > offline_grace_seconds:
                        card.apply({"type": "error", "message": f"Lost contact with {computer_name} for over {offline_grace_seconds // 60} minutes."})
                        stream(final=True)
                        return _result_text(card)
                    # Online but no longer working on this task: FlowDesk restarted, or reconnected without it. Wait a
                    # little first, as a result FlowDesk still had to send arrives just after it reconnects.
                    lost_since = (lost_since or time.monotonic()) if _lost_task(status, task_id, dispatched.get("at")) else None
                    if lost_since and time.monotonic() - lost_since > LOST_TASK_GRACE_SECONDS:
                        card.apply({"type": "error", "message":
                            f"FlowDesk on {computer_name} restarted or reconnected without this task, so it stopped. "
                            "Check the screen before running it again: some steps may already be done."})
                        stream(final=True)
                        return _result_text(card)
                    continue

                for event in new:
                    index = cursor
                    cursor += 1
                    card.apply(event)
                    etype = event.get("type")

                    if etype == p.INPUT_REQUEST:
                        request = event.get("request") or {}
                        stream()
                        # First time: pauses the run until the user answers in the chat.
                        # After resuming: returns the saved answer immediately.
                        resume = interrupt([_human_interrupt(request, computer_name, config)])
                        reply = reply_from_resume(resume, request)
                        card.apply({"type": "reply", "reply": reply})
                        await _forward_reply(broker, task_id, device_id, index, reply)

                    elif etype in (p.RESULT, "error"):
                        stream(final=True)
                        return _result_text(card)

                now = time.monotonic()
                if now - last_push > 0.25:
                    stream()
                    last_push = now
        except asyncio.CancelledError:
            # The user stopped the run in the chat: stop FlowDesk too.
            if device_id:
                await broker.send_to_device(device_id, {"type": p.CANCEL, "taskId": task_id})
            raise

    return run_on_desktop


async def _forward_reply(broker: Broker, task_id: str, device_id: str | None, index: int, reply: dict, wait: float = 120.0) -> None:
    """Sends the answer to FlowDesk if it is still waiting for it (no later events yet). FlowDesk ignores
    answers it is not waiting for, so a repeat is harmless."""
    deadline = time.monotonic() + wait
    while device_id:
        if await broker.read_events(task_id, index + 1):
            return  # FlowDesk already moved on
        if await broker.send_to_device(device_id, {"type": p.REPLY, "reply": reply}):
            return
        if time.monotonic() > deadline:
            logger.warning("Could not deliver the answer for task %s: the computer is offline", task_id)
            return
        await asyncio.sleep(1.0)


def create_list_computers_tool(name: str = "list_desktop_computers"):
    @tool(name)
    async def list_desktop_computers(runtime: ToolRuntime) -> str:
        """Lists the user's computers that are running FlowDesk right now, with whether each is busy and
        which applications it may start. Use it before run_on_desktop when unsure which computer to use."""
        user = (runtime.config or {}).get("configurable", {}).get("langgraph_auth_user_id")
        statuses = await get_broker().list_statuses()
        rows = [s for s in statuses.values() if not user or not s.get("owner") or s.get("owner") == user]
        if not rows:
            return "No FlowDesk computer is online."
        return "\n".join(
            f"- {s.get('name')} ({s.get('machineName')}{_PLATFORM_LABELS.get(s.get('platform'), '')}): {s.get('state', 'idle')}"
            + (f"; can start: {', '.join(s['applications'])}" if s.get("applications") else "")
            for s in rows
        )

    return list_desktop_computers


class FlowDeskMiddleware(AgentMiddleware):
    """Adds FlowDesk's tools and the `ui` state channel to an agent:

        agent = create_deep_agent(model=..., middleware=[FlowDeskMiddleware()])
    """

    state_schema = FlowDeskAgentState

    def __init__(self, *, llm: LlmProvider | None = None, require_approval: bool = True, allow_questions: bool = True,
                 max_steps: int | None = None, timeout_seconds: int | None = None, component_name: str = COMPONENT_NAME,
                 calculator: bool = True):
        super().__init__()
        self.tools = [
            create_run_on_desktop_tool(llm=llm, require_approval=require_approval, allow_questions=allow_questions,
                                       max_steps=max_steps, timeout_seconds=timeout_seconds, component_name=component_name),
            create_list_computers_tool(),
        ]
        if calculator:
            # Exact arithmetic, so values the agent works out for forms and the chat are right.
            self.tools.append(create_calculator_tool())
