"""What a person sees of a task: the steps in every reply to a blocking A2A caller (Langflow shows nothing between
replies), the task's live page behind the link in those replies, and a computer's live page behind Watch."""

import asyncio
import re
import time

from starlette.testclient import TestClient

from flowdesk_server import protocol as p
from flowdesk_server.config import get_config
from flowdesk_server.screenshots import preview_page_url, task_page_url, watch_page_url
from flowdesk_server.server import app

from test_a2a import APPROVAL, SilentFlowDesk, computer, get_data_parts, send, texts

LINK = re.compile(r"Every step, live: (http://lg\.test/flowdesk/tasks/(\w+)\?exp=\d+&sig=\w+)")


def local(url: str) -> str:
    return url.removeprefix("http://lg.test")


async def test_each_reply_lists_the_steps_since_the_last_one_with_screenshots_and_the_live_page(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[APPROVAL])

    [first] = await asyncio.wait_for(send(key, "Open the ERP and enter Ada Lovelace, then save."), 10)
    question = texts(first.message.parts)
    # FlowDesk's question comes first, then what it did to get there.
    assert question.startswith("FlowDesk on Front desk asks for approval: Save customer Ada Lovelace?")
    log = question[question.index("What FlowDesk did:"):]
    assert "**Before the first step**\n![Before the first step](http://lg.test/flowdesk/screenshots/" in log
    assert "**Step 1** — Opening the customer form.\n- Clicked left at (100, 200)\n![Step 1](http://lg.test/flowdesk/screenshots/" in log
    assert "FlowDesk asked" not in log  # the question is the reply itself
    page, task_id = LINK.search(log).groups()
    assert task_id == flowdesk.task["taskId"]
    assert get_data_parts(first.message.parts)[0]["taskPage"].startswith(f"http://lg.test/flowdesk/tasks/{task_id}?")

    [second] = await asyncio.wait_for(send(key, "yes"), 10)
    result = texts(second.task.artifacts[0].parts)
    assert result.startswith("FlowDesk finished the task on Front desk.")
    later = result[result.index("What FlowDesk did since the last update:"):]
    assert "**Answer sent to FlowDesk:** Approved" in later
    assert "**Step 3**\n- Continued after approved" in later
    assert "Step 1" not in later  # already shown
    assert LINK.search(later).group(2) == task_id
    assert get_data_parts(second.task.artifacts[0].parts)[0]["taskPage"].startswith("http://lg.test/flowdesk/tasks/")


async def test_a_still_working_reply_shows_the_steps_so_far(store, broker, monkeypatch):
    monkeypatch.setenv("FLOWDESK_A2A_WAIT_SECONDS", "1")
    _, key, _ = await computer(store, broker, cls=SilentFlowDesk)
    [reply] = await asyncio.wait_for(send(key, "Enter Ada"), 10)
    text = texts(reply.message.parts)
    assert text.startswith("FlowDesk is still working on Front desk.")
    assert "What FlowDesk did:\n\n**Before the first step**\n- Typing the customer" in text
    assert LINK.search(text)
    [again] = await asyncio.wait_for(send(key, "check"), 10)
    assert "What FlowDesk did" not in texts(again.message.parts)  # nothing new since
    assert LINK.search(texts(again.message.parts))


async def test_the_task_page_shows_every_step_question_answer_and_the_end(store, broker):
    _, key, flowdesk = await computer(store, broker, questions=[APPROVAL])
    [first] = await asyncio.wait_for(send(key, "Open the ERP and enter Ada Lovelace, then save.",
                                          data={"name": "Ada Lovelace"}, application="ERP"), 10)
    page = LINK.search(texts(first.message.parts)).group(1)
    http = TestClient(app)

    html = http.get(local(page))
    assert html.status_code == 200 and '<script src="../task.js">' in html.text
    assert "script-src 'self'" in html.headers["content-security-policy"]
    assert html.headers["referrer-policy"] == "no-referrer"
    assert http.get("/flowdesk/task.js").status_code == 200

    path, query = local(page).split("?")
    waiting = http.get(f"{path}/data?{query}").json()["task"]
    assert waiting["status"] == "waiting" and waiting["finished"] is False and waiting["computer"] == "Front desk"
    kinds = [item["kind"] for item in waiting["items"]]
    assert kinds == ["sent", "step", "step", "question"]
    sent, _, step, question = waiting["items"]
    assert sent["text"] == "Open the ERP and enter Ada Lovelace, then save."
    assert sent["data"] == {"name": "Ada Lovelace"} and sent["application"] == "ERP"
    assert step["title"] == "Step 1" and step["thoughts"] == ["Opening the customer form."]
    assert step["actions"] == ["Clicked left at (100, 200)"]
    assert step["screenshot"].startswith("screenshots/") and step["at"] <= time.time()
    assert question["prompt"] == "Save customer Ada Lovelace?" and question["screenshot"].startswith("screenshots/")
    # The page asks every two seconds; the screenshot's link stays the same, so the browser keeps the image.
    assert http.get(f"{path}/data?{query}").json()["task"]["items"][2]["screenshot"] == step["screenshot"]
    assert http.get("/flowdesk/" + step["screenshot"]).content.startswith(b"\xff\xd8")

    await asyncio.wait_for(send(key, "yes"), 10)
    done = http.get(f"{path}/data?{query}").json()["task"]
    assert done["status"] == "succeeded" and done["finished"] is True
    assert [item["kind"] for item in done["items"]][-3:] == ["answer", "step", "result"]
    assert done["items"][-3]["reply"] == p.REPLY_APPROVED
    assert done["items"][-1]["summary"] == "Saved customer Ada Lovelace."


async def test_page_links_open_only_their_own_task_or_computer(store, broker):
    device, key, flowdesk = await computer(store, broker, questions=[APPROVAL])
    await asyncio.wait_for(send(key, "Enter Ada"), 10)
    task_id = flowdesk.task["taskId"]
    http = TestClient(app)
    path, query = local(task_page_url(get_config(), task_id)).split("?")

    assert http.get(f"{path}?{query.replace('sig=', 'sig=0')}").status_code == 403
    assert http.get(f"{path}/data").status_code == 403
    expired = "exp=1&" + query.split("&")[1]
    assert http.get(f"{path}/data?{expired}").status_code == 403
    # A computer's watch link does not open a task, nor a task's link another task.
    _, watch_query = watch_page_url(get_config(), device.id).split("?")
    assert http.get(f"{path}/data?{watch_query}").status_code == 403
    other, other_query = local(task_page_url(get_config(), "0" * 32)).split("?")
    assert http.get(f"{path}/data?{other_query}").status_code == 403
    assert http.get(f"{other}/data?{other_query}").status_code == 404  # signed, but no such task


async def test_watch_follows_whatever_task_the_computer_is_on(store, broker, monkeypatch):
    monkeypatch.setenv("FLOWDESK_ADMIN_TOKEN", "admin-secret")
    device, key, flowdesk = await computer(store, broker, questions=[APPROVAL])
    http = TestClient(app)
    listed = http.get("/flowdesk/devices", headers={"Authorization": "Bearer admin-secret"}).json()
    watch = local(listed[0]["watchUrl"])
    assert watch.startswith(f"/flowdesk/computers/{device.id}/watch?exp=")
    path, query = watch.split("?")
    assert '<script src="../../task.js">' in http.get(watch).text

    idle = http.get(f"{path}/data?{query}").json()
    assert idle == {"computer": "Front desk", "online": True, "watching": True, "task": None}

    await asyncio.wait_for(send(key, "Enter Ada"), 10)
    first = http.get(f"{path}/data?{query}").json()["task"]
    assert first["taskId"] == flowdesk.task["taskId"] and first["status"] == "waiting"
    await asyncio.wait_for(send(key, "yes"), 10)
    assert http.get(f"{path}/data?{query}").json()["task"]["status"] == "succeeded"  # the last task stays shown

    flowdesk.questions = [APPROVAL]
    await asyncio.wait_for(send(key, "Enter Bob"), 10)
    second = http.get(f"{path}/data?{query}").json()["task"]
    assert second["taskId"] != first["taskId"] and second["items"][0]["text"] == "Enter Bob"

    other, _ = store.pair("Back office")
    assert http.get(f"/flowdesk/computers/{other.id}/watch/data?{query}").status_code == 403


async def test_langflow_and_preview_open_side_by_side_from_the_admin_page(store, broker, monkeypatch):
    monkeypatch.setenv("FLOWDESK_ADMIN_TOKEN", "admin-secret")
    monkeypatch.setenv("FLOWDESK_LANGFLOW_URL", "http://lf.example:7860/flow/abc/")
    get_config.cache_clear()
    device, key, flowdesk = await computer(store, broker, questions=[APPROVAL])
    http = TestClient(app)
    listed = http.get("/flowdesk/devices", headers={"Authorization": "Bearer admin-secret"}).json()
    preview = local(listed[0]["previewUrl"])
    path, query = preview.split("?")
    assert path == f"/flowdesk/computers/{device.id}/preview" and query == local(listed[0]["watchUrl"]).split("?")[1]

    page = http.get(preview)
    assert page.status_code == 200
    assert 'src="http://lf.example:7860/flow/abc"' in page.text and '<script src="../../preview.js">' in page.text
    csp = page.headers["content-security-policy"]
    assert "frame-src 'self' http://lf.example:7860;" in csp and "frame-ancestors 'none'" in csp
    assert "connect-src" not in csp and page.headers["referrer-policy"] == "no-referrer"
    assert "'watch' + location.search + '&view=preview'" in http.get("/flowdesk/preview.js").text

    # The preview is the watch page, which this server's own page may frame; other pages stay unframeable.
    watch = http.get(f"/flowdesk/computers/{device.id}/watch?{query}&view=preview")
    assert watch.status_code == 200 and "frame-ancestors 'self'" in watch.headers["content-security-policy"]
    assert 'id="live"' in watch.text
    await asyncio.wait_for(send(key, "Enter Ada"), 10)
    task_id = flowdesk.task["taskId"]
    task_page = http.get(local(task_page_url(get_config(), task_id)))
    assert "frame-ancestors 'none'" in task_page.headers["content-security-policy"]
    assert http.get(f"/flowdesk/computers/{device.id}/watch/data?{query}&view=preview").json()["task"]["taskId"] == task_id

    assert http.get(f"{path}?exp=1&sig=x").status_code == 403
    assert http.get(f"/flowdesk/computers/{device.id}/preview?{local(task_page_url(get_config(), task_id)).split('?')[1]}").status_code == 403
    other, _ = store.pair("Back office")
    assert http.get(f"/flowdesk/computers/{other.id}/preview?{query}").status_code == 403


def test_without_a_langflow_address_the_preview_uses_the_name_it_was_opened_with(store, monkeypatch):
    monkeypatch.delenv("FLOWDESK_LANGFLOW_URL", raising=False)
    device, _ = store.pair("Front desk")
    preview = local(preview_page_url(get_config(), device.id))
    page = TestClient(app, base_url="http://flowdesk.example.org:2024").get(preview)
    assert 'src="http://flowdesk.example.org:7860"' in page.text
    assert "frame-src 'self' http://flowdesk.example.org:7860;" in page.headers["content-security-policy"]


def test_the_langflow_address_must_be_a_plain_web_address(monkeypatch):
    from flowdesk_server.config import FlowDeskConfig

    assert FlowDeskConfig.from_env().langflow_url == ""
    for bad in ("javascript:alert(1)", "ftp://lf", "http://lf/\"><script>", "http://user:pw@lf"):
        monkeypatch.setenv("FLOWDESK_LANGFLOW_URL", bad)
        assert FlowDeskConfig.from_env().langflow_url == ""
    monkeypatch.setenv("FLOWDESK_LANGFLOW_URL", "https://langflow.example.com")
    assert FlowDeskConfig.from_env().langflow_url == "https://langflow.example.com"
