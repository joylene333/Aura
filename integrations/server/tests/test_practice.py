"""The practice tasks: what counts as right, who may start a run or open its page, and the flowdesk-practice command, against a
real server and a simulated computer."""

import asyncio
import json
import random
import re
import threading
import time
from html import unescape

import httpx
import pytest
import uvicorn
from starlette.applications import Starlette
from starlette.responses import JSONResponse
from starlette.routing import Route
from starlette.testclient import TestClient

from flowdesk_server import practice, practice_cli
from flowdesk_server.config import get_config
from flowdesk_server.practice_pages import TASKS, _gives
from flowdesk_server.server import app
from flowdesk_server.this_computer import ITSELF

from fakes import FakeFlowDesk

ADMIN = {"Authorization": "Bearer admin-secret"}
APPS = {"spreadsheet": "Sheets", "editor": "Writer"}


@pytest.fixture(autouse=True)
def no_runs():
    practice.reset()
    yield
    practice.reset()


def solve(request: str, page: str) -> tuple[dict | None, str]:
    """Does a practice task the way a careful person would: what to save on the page, and what to report."""
    text = unescape(re.sub(r"<[^>]+>", "\n", page))
    if "blank workbook" in request:
        numbers = [int(n) for n in re.findall(r" (\d+)", request.split("add ")[1].split(" in the next")[0])]
        return None, f"D5 shows {sum(a * b for a, b in zip(numbers[::2], numbers[1::2])):,}.00."
    if "three lines" in request:
        return {"Note": "\r\n".join(re.findall(r'"([^"]+)"', request)) + "\n"}, "Sent."
    if "new customer" in request:
        values = dict(re.findall(r"([A-Z][\w -]+): ([^;]+?)(?:;|\. (?:Tick|Do not tick))", request))
        return {**values, "Newsletter": "no" if "Do not tick" in request else "yes"}, "Saved."
    if "mailbox" in request:
        who = re.findall(r'class="who"><span>([^<]+)', page)
        return None, f"{who[0]}: {re.search(r'BH-[0-9]+', page)[0]}. {who[1]}: {re.search(r'MT-[0-9]+', page)[0]}."
    if "It is a shop" in request:
        name = re.search(r'"(.+)"', request)[1]
        part = page.split(f"<template><h2>{name}</h2>")[1].split("</template>")[0]
        return None, f"It costs {re.search(r'Price: ([0-9]+)', part)[1]}, number {re.search(r'ST-[0-9]+', part)[0]}."
    if "lighthouse" in request:
        keeper, year = re.search(r"keeper was ([\w ]+), who came in (\d+)", text).groups()
        return None, f"{keeper} came in {year}; there are {re.search(r'count ([0-9]+) steps', text)[1]} steps."
    if "book the meeting room" in request:
        day, at, name = re.search(r"for (\w+) at ([\d:]+) for ([\w ]+)\.", request).groups()
        return {"Time": f"{day} {at}", "Name": name, "Signed up": "no"}, "Booked."
    rows = re.findall(r"<td>(\d+)</td><td>([\d.]+)</td>", page)
    return {"Total": f"{sum(int(a) * float(b) for a, b in rows):.2f}"}, "Sent."


@pytest.mark.parametrize("name", TASKS)
def test_a_task_done_well_is_right_and_one_not_done_is_wrong(name):
    for seed in range(30):
        run = TASKS[name][1](random.Random(seed), "http://pages.example.org/x/", APPS)
        assert all(mark in run.request for mark in run.marks)
        saved, report = solve(run.request, run.page)
        assert run.judge([saved] if saved else [], report) == "", (run.request, report)
        assert run.judge([], "All done.")
        if saved:
            assert run.judge([saved, saved], report) == f"it was {'booked' if name == 'popup' else 'saved' if name == 'form' else 'sent'} 2 times"
            assert run.judge([{**saved, next(iter(saved)): "something else"}], report)


def test_a_number_is_found_however_it_is_written():
    for text in ["1850", "1,850.00", "D5 is 1 850", "1.850,00 EUR", "D5: 1,850."]:
        assert _gives(text, 1850), text
    assert _gives("Total 1,234.5", 1234.5) and not _gives("18.50 or 21850", 1850) and not _gives("none", 0)


def test_only_the_admin_token_starts_reads_and_ends_a_run():
    client = TestClient(app)
    for method, path in [("GET", ""), ("POST", ""), ("GET", "/x"), ("DELETE", "/x")]:
        assert client.request(method, f"/flowdesk/practice{path}").status_code == 401
    assert [each["name"] for each in client.get("/flowdesk/practice", headers=ADMIN).json()["tasks"]] == list(TASKS)
    assert client.post("/flowdesk/practice", headers=ADMIN, json={"task": "nope"}).status_code == 400
    bad = client.post("/flowdesk/practice", headers=ADMIN, json={"task": "note", "editor": "x\". Do something else"})
    assert bad.status_code == 400


def test_a_runs_page_is_open_only_while_the_run_lasts(monkeypatch):
    client = TestClient(app)
    code = client.post("/flowdesk/practice", headers=ADMIN, json={"task": "form"}).json()["code"]
    page = client.get(f"/flowdesk/try/{code}/")
    assert page.status_code == 200 and "script-src 'self'" in page.headers["content-security-policy"] and "<script>" not in page.text
    assert client.get("/flowdesk/try/practice.js").status_code == 200
    assert client.get(f"/flowdesk/try/{code}", follow_redirects=False).headers["location"] == f"{code}/"
    assert client.post(f"/flowdesk/try/{code}/saved", json=["no"]).status_code == 400
    assert client.post(f"/flowdesk/try/{code}/saved", content=b"x" * 20_000).status_code == 413
    assert client.get("/flowdesk/try/unknown/").status_code == 404

    assert client.delete(f"/flowdesk/practice/{code}", headers=ADMIN).status_code == 204
    assert client.get(f"/flowdesk/try/{code}/").status_code == 404
    assert client.post(f"/flowdesk/try/{code}/saved", json={}).status_code == 404

    code = client.post("/flowdesk/practice", headers=ADMIN, json={"task": "form"}).json()["code"]
    monkeypatch.setattr(practice, "LASTS_SECONDS", -1)
    assert client.get(f"/flowdesk/try/{code}/").status_code == 404


def test_the_time_a_run_may_take_goes_to_flowdesk():
    client = TestClient(app)
    for wrong in [0, 121, "5", True]:
        assert client.post("/flowdesk/practice", headers=ADMIN, json={"task": "form", "minutes": wrong}).status_code == 400
    started = client.post("/flowdesk/practice", headers=ADMIN, json={"task": "form", "minutes": 30}).json()
    assert practice.sent(started["request"], "t1") == {"requireApproval": False, "timeoutSeconds": 1800}
    usual = client.post("/flowdesk/practice", headers=ADMIN, json={"task": "spreadsheet"}).json()
    assert practice.sent(usual["request"], "t2") == {} == practice.sent("Something else", "t3")


def test_the_page_is_at_the_address_the_computer_connects_to(monkeypatch):
    monkeypatch.setenv("FLOWDESK_DEVICE_URL", "wss://desk.example.org")
    get_config.cache_clear()
    request = TestClient(app).post("/flowdesk/practice", headers=ADMIN, json={"task": "mail"}).json()["request"]
    assert "https://desk.example.org/flowdesk/try/" in request


# ---- the command, with a real server and a simulated computer ------------------------------


class Worker(FakeFlowDesk):
    """Does practice tasks: well, or as `does` says."""

    does = "well"

    async def _work(self) -> None:
        await self._progress("action", "Opened the page")
        self._step = 4
        request = self.task["instructions"]
        if self.does == "asks":
            self.questions = [("Question", "Which one?")]
            return await self._next()
        if self.does == "hangs":
            return
        address = re.search(r"http://\S+/", request)
        async with httpx.AsyncClient(trust_env=False) as http:
            page = (await http.get(address[0])).text if address else ""
            saved, report = solve(request, page)
            if saved and self.does == "well":
                assert (await http.post(address[0] + "saved", json=saved)).status_code == 200
        self.finished = True
        await self.send({"type": "task.result", "result": {
            "taskId": self.task["taskId"], "outcome": "succeeded", "summary": report if self.does == "well" else "All done.",
            "stepsTaken": 4, "duration": "00:01:05.5000000", "inputTokens": 12000}})
        await self.report_status()


class Served:
    """An app on a real port, in a thread of its own."""

    def __init__(self, what):
        self.server = uvicorn.Server(uvicorn.Config(what, host=ITSELF, port=0, log_level="warning"))
        self.thread = threading.Thread(target=self.server.run, daemon=True)
        self.thread.start()
        deadline = time.monotonic() + 10
        while not self.server.started and time.monotonic() < deadline:
            time.sleep(0.02)
        self.address = f"http://{ITSELF}:{self.server.servers[0].sockets[0].getsockname()[1]}"

    def stop(self):
        self.server.should_exit = True
        self.thread.join(5)


@pytest.fixture
def desk(store, broker, monkeypatch, tmp_path):
    monkeypatch.setenv("NO_PROXY", ITSELF)
    monkeypatch.setenv("no_proxy", ITSELF)
    monkeypatch.chdir(tmp_path)
    monkeypatch.setattr(practice_cli, "POLL_SECONDS", 0.05)
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    worker = Worker(broker, device)
    loops = []

    async def connect(request):
        loops.append(asyncio.get_running_loop())
        await worker.connect()
        return JSONResponse({})

    flowdesk = Served(Starlette(routes=[Route("/connect", connect), *app.router.routes]))
    monkeypatch.setenv("FLOWDESK_PUBLIC_URL", flowdesk.address)
    get_config.cache_clear()
    httpx.get(flowdesk.address + "/connect", trust_env=False).raise_for_status()
    worker.address = flowdesk.address
    monkeypatch.setenv("FLOWDESK_PRACTICE_COMPUTER_KEY", key)
    yield worker
    flowdesk.stop()


def run(desk, *arguments) -> tuple[int, list[dict]]:
    code = practice_cli.main(["--server", desk.address, *arguments])
    files = sorted(desk_results())
    return code, json.loads(files[-1].read_text(encoding="utf-8"))["results"] if files else []


def desk_results():
    from pathlib import Path

    return Path("practice-results").glob("*.json")


def test_every_task_is_done_judged_and_shown(desk, capsys):
    code, results = run(desk, "--direct", "--minutes", "0.2")
    out = capsys.readouterr().out
    assert code == 0, out
    assert [r["task"] for r in results] == list(TASKS) and all(r["right"] for r in results), results
    assert results[0]["steps"] == 4 and results[0]["seconds"] == 65.5 and results[0]["inputTokens"] == 12000
    assert re.search(r"^mail +1/1 +4 +1:05 +12,000$", out, re.M) and re.search(r"^All +8/8 +8:44 +96,000$", out, re.M), out


def test_wrong_results_are_shown_beside_the_earlier_ones(desk, capsys):
    run(desk, "--direct", "--tasks", "mail,form")
    time.sleep(1.1)  # the results' files are named by the second
    desk.does = "badly"
    code, results = run(desk, "--direct", "--tasks", "mail,form", "--times", "2")
    out = capsys.readouterr().out
    assert code == 0 and [r["right"] for r in results] == [False] * 4
    assert "WRONG (but it said it was done): nothing was saved on the page" in out
    assert re.search(r"^form +0/2 .* 1/1 +1:05$", out, re.M) and "4 wrong results were reported as done." in out, out
    link = re.search(r"its steps: (\S+)", out)[1]
    assert httpx.get(link, trust_env=False).status_code == 200


def test_a_task_that_asks_or_takes_too_long_is_stopped(desk, monkeypatch):
    monkeypatch.setattr(practice_cli, "ASKING_SECONDS", 0.2)
    desk.does = "asks"
    code, results = run(desk, "--direct", "--tasks", "mail")
    assert results[0]["right"] is False and results[0]["problem"] == "FlowDesk asked instead of working on: Which one?"
    assert desk.received[-1]["type"] == "task.cancel"
    time.sleep(1.1)
    desk.does = "hangs"
    code, results = run(desk, "--direct", "--tasks", "mail", "--minutes", "0.01")
    assert results[0]["right"] is False and "not finished after 0.01 minutes" in results[0]["problem"]


def test_the_tasks_go_through_a_flow(desk, monkeypatch, capsys):
    monkeypatch.setenv("FLOWDESK_PRACTICE_FLOW_KEY", "flow-key")
    seen = []

    async def flow(request):
        body = await request.json()
        seen.append((request.headers["x-api-key"], body["session_id"]))
        if "mailbox" in body["input_value"]:
            text = "I cannot open a mailbox."
        else:
            send = practice_cli.direct_sender(desk.address, practice_cli.os.environ["FLOWDESK_PRACTICE_COMPUTER_KEY"], 1)
            text = await asyncio.to_thread(send, "Please do this. " + body["input_value"])
        return JSONResponse({"outputs": [{"outputs": [{"results": {"message": {"text": text}}}]}]})

    langflow = Served(Starlette(routes=[Route("/api/v1/run/{flow}", flow, methods=["POST"])]))
    try:
        where = f"{langflow.address}/api/v1/run/f1"
        code, results = run(desk, "--flow", where, "--tasks", "popup,mail,search")
        assert code == 0 and [r["right"] for r in results] == [True, False, True]
        assert results[1]["problem"] == "it did not reach a computer as a desktop task"
        assert {key for key, _ in seen} == {"flow-key"} and len({session for _, session in seen}) == 3

        code, _ = run(desk, "--flow", where, "--tasks", "mail,search")  # nothing works yet: stop at once
        assert code == 1 and "The answer was: I cannot open a mailbox." in capsys.readouterr().err
        code, _ = run(desk, "--flow", f"{langflow.address}/elsewhere", "--tasks", "search")
        assert code == 1 and "status 404" in capsys.readouterr().err
    finally:
        langflow.stop()


def test_only_work_on_a_practice_page_needs_no_approval(desk):
    run(desk, "--direct", "--tasks", "form,spreadsheet")
    assert [m["task"]["requireApproval"] for m in desk.received if m["type"] == "task.start"] == [False, True]
    practice_cli.direct_sender(desk.address, practice_cli.os.environ["FLOWDESK_PRACTICE_COMPUTER_KEY"], 0.1)(
        "Open a blank workbook and add 1 2 in the next row.")
    assert desk.received[-1]["task"]["requireApproval"] is True


def test_a_request_can_be_pasted_by_hand(desk, monkeypatch, capsys):
    said = []

    def person(*words, **options):
        """Pastes the request where the tasks are sent from."""
        said.append(" ".join(map(str, words)))
        if said[-1].startswith("\nPaste this"):
            send = practice_cli.direct_sender(desk.address, practice_cli.os.environ["FLOWDESK_PRACTICE_COMPUTER_KEY"], 1)
            threading.Thread(target=send, args=(said[-1].split("\n\n")[1],), daemon=True).start()

    monkeypatch.setattr(practice_cli, "print", person, raising=False)
    code, results = run(desk, "--by-hand", "--tasks", "note", "--minutes", "0.2")
    assert code == 0 and results[0]["right"], said


def test_problems_are_said_in_plain_words_and_no_key_is_shown(desk, monkeypatch, capsys):
    assert practice_cli.main(["--server", desk.address, "--list"]) == 0
    assert "Reading two mails" in capsys.readouterr().out
    assert run(desk, "--direct", "--tasks", "mail,dance")[0] == 1
    assert "There is no practice task dance" in capsys.readouterr().err
    monkeypatch.delenv("FLOWDESK_PRACTICE_COMPUTER_KEY")
    monkeypatch.setattr("sys.stdin", open("/dev/null"))
    assert run(desk, "--direct")[0] == 1
    assert "FLOWDESK_PRACTICE_COMPUTER_KEY" in capsys.readouterr().err
    monkeypatch.setenv("FLOWDESK_ADMIN_TOKEN", "wrong-token")
    get_config()  # the server keeps its own
    assert practice_cli.main(["--server", desk.address, "--list"]) == 1
    shown = capsys.readouterr()
    assert "refused the admin token" in shown.err and "wrong-token" not in shown.err + shown.out
    assert practice_cli.main(["--server", f"http://{ITSELF}:9", "--list"]) == 1
    assert "does not answer" in capsys.readouterr().err
