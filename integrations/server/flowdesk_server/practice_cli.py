"""See how well FlowDesk works with your model: runs the practice tasks (see practice.py) on a computer and shows which came
out right, with their steps, time and tokens.

    flowdesk-practice --flow <RobilityFlow address>/api/v1/run/<flow id>    through your flow, with the Agent's model
    flowdesk-practice --by-hand                                             you paste each request in the Playground
    flowdesk-practice --direct                                              with the FlowDesk server's own model
    flowdesk-practice --list                                                the tasks there are

    --times 3                   how often each task is done (default 1)
    --tasks mail,search         only these tasks
    --spreadsheet Numbers --editor TextEdit     the applications on that computer (default Excel and Notepad)

FlowDesk uses the computer's mouse and keyboard meanwhile, so leave that computer alone until the command is done.

Run it in the FlowDesk server's folder: it reads the admin token from the same settings file. The other keys are asked for, or
read from FLOWDESK_PRACTICE_FLOW_KEY (RobilityFlow's API key) and FLOWDESK_PRACTICE_COMPUTER_KEY (the computer's A2A key).
They are never printed or saved.
"""

from __future__ import annotations

import argparse
import getpass
import json
import os
import statistics
import sys
import threading
import time
import uuid
from datetime import datetime
from pathlib import Path

import httpx

from .config import DEFAULT_URL, env, load_env_file

POLL_SECONDS = 2.0
ASKING_SECONDS = 60.0
"""How long a person has to answer a question FlowDesk asks. The tasks say all there is to know, so none is expected."""
NO_TASK_SECONDS = 120.0
"""How long after a flow is started its task may take to reach the computer."""
RESULTS = "practice-results"


NOT_SENT_IN_A_ROW = 3
"""So many requests that never reached a computer end the test; already the first does, as then nothing works yet."""


class PracticeError(Exception):
    """Something that stops the whole command, in words for the person who runs it."""


class Server:
    """The FlowDesk server's side of the practice tasks."""

    def __init__(self, address: str, token: str, transport: httpx.BaseTransport | None = None):
        self.address = address.rstrip("/")
        self.http = httpx.Client(base_url=self.address, headers={"Authorization": f"Bearer {token}"}, timeout=30, transport=transport)

    def call(self, method: str, path: str, **options) -> dict:
        try:
            answer = self.http.request(method, path, **options)
        except httpx.HTTPError as error:
            raise PracticeError(f"The FlowDesk server at {self.address} does not answer ({type(error).__name__}). Is it running, and is "
                                "this its address? Give another with --server.") from error
        if answer.status_code == 401:
            raise PracticeError("The FlowDesk server refused the admin token. Run the command in the server's folder, or give its "
                                "settings file with --env-file.")
        try:
            body = answer.json() if answer.content else {}
        except ValueError:
            body = None
        if not isinstance(body, dict) or answer.status_code >= 400:
            said = body.get("error") if isinstance(body, dict) else None
            raise PracticeError(said or f"The FlowDesk server at {self.address} does not know the practice tasks (status "
                                        f"{answer.status_code}). Update it, restart it, and try again.")
        return body


class Sending:
    """A request on its way to FlowDesk, in the background: a flow answers only when its work is done."""

    def __init__(self, send):
        self.answer = ""
        self._thread = threading.Thread(target=self._run, args=(send,), daemon=True)
        self._thread.start()

    def _run(self, send) -> None:
        try:
            self.answer = send()
        except httpx.HTTPError as error:
            self.answer = f"no answer ({type(error).__name__})"

    @property
    def done(self) -> bool:
        return not self._thread.is_alive()

    def wait(self, seconds: float) -> None:
        self._thread.join(seconds)


def _flow_says(answer: httpx.Response) -> str:
    """The text in a flow's answer."""
    try:
        return str(answer.json()["outputs"][0]["outputs"][0]["results"]["message"]["text"])
    except (ValueError, KeyError, IndexError, TypeError):
        return ""


def _refusal(answer: httpx.Response) -> str:
    return f"it answered with status {answer.status_code}: {' '.join(answer.text.split())[:300]}"


def flow_sender(address: str, key: str, minutes: float):
    """Sends a request through a flow, as its Playground does, in a conversation of its own."""

    def send(request: str) -> str:
        answer = httpx.post(address, params={"stream": "false"}, headers={"x-api-key": key}, timeout=httpx.Timeout(minutes * 60 + 60, connect=20),
                            json={"input_value": request, "input_type": "chat", "output_type": "chat", "session_id": f"practice-{uuid.uuid4().hex}"})
        return _flow_says(answer) if answer.status_code == 200 else _refusal(answer)

    return send


def direct_sender(server: str, key: str, minutes: float):
    """Sends a request to the computer itself, without RobilityFlow."""

    def send(request: str) -> str:
        message = {"messageId": uuid.uuid4().hex, "contextId": uuid.uuid4().hex, "role": "ROLE_USER", "parts": [{"text": request}]}
        answer = httpx.post(f"{server.rstrip('/')}/flowdesk/a2a", timeout=httpx.Timeout(minutes * 60 + 60, connect=20),
                            headers={"x-api-key": key, "A2A-Version": "1.0"},
                            json={"jsonrpc": "2.0", "id": 1, "method": "SendMessage", "params": {"message": message}})
        if answer.status_code != 200:
            return _refusal(answer)
        body = answer.json()
        if "error" in body:
            return str(body["error"].get("message") or body["error"])
        said = (body.get("result") or {}).get("message") or {}
        return " ".join(part.get("text") or "" for part in said.get("parts") or [])

    return send


def run_one(server: Server, name: str, apps: dict, send, minutes: float) -> dict:
    """Does a task once and returns its result: right, problem, steps, seconds, inputTokens."""
    started = server.call("POST", "/flowdesk/practice", json={"task": name, "minutes": minutes, **apps})
    where = f"/flowdesk/practice/{started['code']}"
    sending = None
    try:
        if send:
            sending = Sending(lambda: send(started["request"]))
        else:
            print(f"\nPaste this in the Playground, and send it:\n\n{started['request']}\n", flush=True)
        began, asked = time.monotonic(), None
        while True:
            sent = sending is None or sending.done  # before the state is read, so that nothing can come after it
            state = server.call("GET", where)
            now = time.monotonic()
            what = state["state"]
            asked = (asked or now) if what == "asking" else None
            if what == "finished" and sent:
                return {"task": name, **state}
            if what == "waiting" and sending and (sending.done or now - began > NO_TASK_SECONDS):
                return {**_wrong(name, state, "it did not reach a computer as a desktop task"), "notSent": _why(sending)}
            if asked and now - asked > ASKING_SECONDS:
                return _wrong(name, state, f"FlowDesk asked instead of working on: {state.get('question')}")
            if now - began > minutes * 60:
                if what == "finished":  # the flow is still busy, but FlowDesk is done
                    return {"task": name, **state}
                return _wrong(name, state, f"not finished after {minutes:g} minutes")
            time.sleep(POLL_SECONDS)
    finally:
        server.call("DELETE", where)  # stops FlowDesk too, if it is still at it
        if sending:
            sending.wait(30)


def _why(sending: Sending) -> str:
    said = f"The answer was: {' '.join(sending.answer.split())[:500]}\n" if sending.answer else ""
    return said + ("Check that the computer is on and FlowDesk runs there. In the flow's FlowDesk Agent block, Agent must be Desktop Task, "
                   "and Computer Key this computer's. Try it in the Playground first.")


def _wrong(name: str, state: dict, problem: str) -> dict:
    return {"task": name, **state, "right": False, "saidDone": False, "problem": problem}


# ---- showing the results -------------------------------------------------------------------


def _middle(results: list[dict], what: str) -> float | None:
    values = [r[what] for r in results if r.get(what) is not None]
    return statistics.median(values) if values else None


def _time(seconds: float | None) -> str:
    return "-" if seconds is None else f"{int(seconds) // 60}:{int(seconds) % 60:02d}"


def _count(number: float | None) -> str:
    return "-" if number is None else f"{number:,.0f}"


def _right(results: list[dict]) -> str:
    return f"{sum(bool(r.get('right')) for r in results)}/{len(results)}"


def table(results: list[dict], earlier: list[dict] | None = None) -> str:
    """One line a task: how many were right, and the usual steps, time and tokens; beside them the earlier results."""
    heads = ["Task", "Right", "Steps", "Time", "Tokens in"] + (["Right before", "Time before"] if earlier else [])
    lines = []
    for name in dict.fromkeys(r["task"] for r in results):
        these = [r for r in results if r["task"] == name]
        line = [name, _right(these), _count(_middle(these, "steps")), _time(_middle(these, "seconds")), _count(_middle(these, "inputTokens"))]
        if earlier:
            those = [r for r in earlier if r["task"] == name]
            line += [_right(those), _time(_middle(those, "seconds"))] if those else ["-", "-"]
        lines.append(line)
    last = ["All", _right(results), "", _time(sum(r.get("seconds") or 0 for r in results)), _count(sum(r.get("inputTokens") or 0 for r in results))]
    if earlier:
        same = [r for r in earlier if r["task"] in {each["task"] for each in results}]
        last += [_right(same), _time(sum(r.get("seconds") or 0 for r in same))]
    rows = [heads, *lines, last]
    wide = [max(len(row[i]) for row in rows) for i in range(len(heads))]
    return "\n".join("  ".join(cell.ljust(wide[i]) if i == 0 else cell.rjust(wide[i]) for i, cell in enumerate(row)).rstrip() for row in rows)


def _latest(folder: Path) -> Path | None:
    return max(folder.glob("*.json"), default=None, key=lambda each: each.name)


def _read(path: Path) -> list[dict]:
    try:
        results = json.loads(path.read_text(encoding="utf-8"))["results"]
        return [r for r in results if isinstance(r, dict) and isinstance(r.get("task"), str)]
    except (OSError, ValueError, KeyError, TypeError) as error:
        raise PracticeError(f"{path} holds no practice results.") from error


# ---- the command ---------------------------------------------------------------------------


def _key(name: str, what: str) -> str:
    key = os.getenv(name) or (getpass.getpass(f"{what}: ") if sys.stdin.isatty() else "")
    if not key.strip():
        raise PracticeError(f"{what} is needed. Type it when asked, or set {name}.")
    return key.strip()


def _run(args: argparse.Namespace, transport: httpx.BaseTransport | None = None) -> int:
    token = env("ADMIN_TOKEN")
    if not token:
        raise PracticeError("FLOWDESK_ADMIN_TOKEN is not set. Run the command in the FlowDesk server's folder, or give its settings "
                            "file with --env-file.")
    server = Server(args.server, token, transport)
    known = server.call("GET", "/flowdesk/practice")["tasks"]
    if args.list:
        for each in known:
            print(f"{each['name']:<12} {each['about']}")
        return 0
    names = [each["name"] for each in known]
    chosen = [name.strip() for name in args.tasks.split(",") if name.strip()] if args.tasks else names
    if unknown := [name for name in chosen if name not in names]:
        raise PracticeError(f"There is no practice task {', '.join(unknown)}. Choose from: {', '.join(names)}.")
    folder = Path(args.results)
    before = Path(args.compare) if args.compare else _latest(folder)
    earlier = _read(before) if before else None

    if args.flow:
        send = flow_sender(args.flow, _key("FLOWDESK_PRACTICE_FLOW_KEY", "RobilityFlow API key"), args.minutes)
    elif args.direct:
        send = direct_sender(args.server, _key("FLOWDESK_PRACTICE_COMPUTER_KEY", "The computer's A2A key"), args.minutes)
    else:
        send = None
    apps = {"spreadsheet": args.spreadsheet, "editor": args.editor}
    print(f"{len(chosen) * args.times} runs. FlowDesk uses the computer's mouse and keyboard until they are done: please leave it alone.")

    folder.mkdir(parents=True, exist_ok=True)
    file = folder / f"{datetime.now():%Y-%m-%d-%H%M%S}.json"
    results: list[dict] = []
    problem = None
    try:
        for turn in range(args.times):  # each round has every task, so that a stopped test still says something about all
            for name in chosen:
                print(f"{name} ({turn + 1} of {args.times}) ...", end=" ", flush=True)
                result = run_one(server, name, apps, send, args.minutes)
                results.append(result)
                file.write_text(json.dumps({"note": args.note, "results": results}, indent=1, ensure_ascii=False), encoding="utf-8")
                print(f"right, {_time(result.get('seconds'))}" if result["right"] else
                      f"WRONG{' (but it said it was done)' if result.get('saidDone') else ''}: {result['problem']}", flush=True)
                if "notSent" in result and (len(results) == 1 or all("notSent" in each for each in results[-NOT_SENT_IN_A_ROW:])):
                    raise PracticeError(result["notSent"])
                if not result["right"] and result.get("link"):
                    print(f"    its steps: {server.address}{result['link']}", flush=True)
    except KeyboardInterrupt:
        problem = "Stopped."
    except PracticeError as error:
        problem = str(error)
    if results:
        print(f"\n{table(results, earlier)}\n\nSaved in {file}" + (f"; before: {before}" if earlier else ""))
        if said := sum(bool(r.get("saidDone")) and not r["right"] for r in results):
            print(f"{said} wrong {'result was' if said == 1 else 'results were'} reported as done.")
    if problem:
        print(f"\n{problem}", file=sys.stderr)
        return 1
    return 0


def main(argv: list[str] | None = None, transport: httpx.BaseTransport | None = None) -> int:
    settings = argparse.ArgumentParser(add_help=False)
    settings.add_argument("--env-file", default=".env", help="The FlowDesk server's settings file (default .env).")
    for note in load_env_file(settings.parse_known_args(argv)[0].env_file):
        print(f"Note: {note}", file=sys.stderr)
    parser = argparse.ArgumentParser(prog="flowdesk-practice", parents=[settings],
                                     description="Runs FlowDesk's practice tasks on a computer and shows which came out right.")
    way = parser.add_mutually_exclusive_group(required=True)
    way.add_argument("--flow", metavar="ADDRESS", help="Send the tasks through this flow: <RobilityFlow address>/api/v1/run/<flow id>.")
    way.add_argument("--by-hand", action="store_true", help="Show each request, for you to paste in the Playground.")
    way.add_argument("--direct", action="store_true", help="Send the tasks straight to the computer, for the FlowDesk server's own model.")
    way.add_argument("--list", action="store_true", help="Show the tasks there are.")
    port = os.getenv("FLOWDESK_PORT")
    parser.add_argument("--server", default=DEFAULT_URL.rsplit(":", 1)[0] + f":{port}" if port else DEFAULT_URL,
                        help="The FlowDesk server's address (default: the one on this machine).")
    parser.add_argument("--times", type=int, default=1, help="How often each task is done (default 1).")
    parser.add_argument("--tasks", help="Only these tasks, with commas between them.")
    parser.add_argument("--minutes", type=float, default=15, help="The most time a task may take (default 15).")
    parser.add_argument("--spreadsheet", default="Excel", help="The spreadsheet application on the computer (default Excel).")
    parser.add_argument("--editor", default="Notepad", help="The text editor on the computer (default Notepad).")
    parser.add_argument("--compare", metavar="FILE", help="Earlier results to show beside these (default: the last ones).")
    parser.add_argument("--results", metavar="FOLDER", default=RESULTS, help=f"Where the results are saved (default {RESULTS}).")
    parser.add_argument("--note", default="", help="A few words saved with the results, such as the model's name.")
    args = parser.parse_args(argv)
    if not 1 <= args.times <= 20 or not 0 < args.minutes <= 120:
        parser.error("--times must be from 1 to 20, and --minutes at most 120.")
    try:
        return _run(args, transport)
    except PracticeError as error:
        print(error, file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
