"""The optional vision model and the tips about applications: set on the admin page, sent with every task, and tips
FlowDesk learns wait for a person's approval."""

import asyncio
import json
import time

import pytest
from starlette.testclient import TestClient

from flowdesk_server import protocol as p
from flowdesk_server import settings
from flowdesk_server.config import get_config
from flowdesk_server.desktop_task import start_task
from flowdesk_server.notes import AppNoteStore
from flowdesk_server.server import app, get_note_store

ADMIN = {"Authorization": "Bearer admin-secret"}


@pytest.fixture(autouse=True)
def no_entered_models():
    settings.set_llm_settings(None)
    settings.set_vision_settings(None)
    yield
    settings.set_llm_settings(None)
    settings.set_vision_settings(None)


def vision_body(**overrides):
    return {"provider": "openai-compatible", "endpoint": "https://vision.example.com/v1", "model": "test-vision-model",
            "apiKey": "vision-key-456", **overrides}


def test_the_admin_page_has_the_tips_as_an_advanced_section_and_no_vision_model():
    page = TestClient(app).get("/flowdesk/").text
    assert 'id="vision"' not in page and '<section id="notes" class="hidden advanced">' in page


def test_the_advanced_sections_are_shown_with_flowdesk_admin_advanced(monkeypatch):
    client = TestClient(app)
    assert "<body data-advanced" not in client.get("/flowdesk/").text
    monkeypatch.setenv("FLOWDESK_ADMIN_ADVANCED", "true")
    assert '<body data-advanced="true">' in client.get("/flowdesk/").text
    menu = client.get("/flowdesk/embed/")
    assert menu.status_code == 200 and '<body data-mode="embed" data-advanced="true">' in menu.text


def test_vision_model_needs_the_admin_token_and_never_shows_its_key(caplog):
    caplog.set_level("INFO", logger="flowdesk_server")
    client = TestClient(app)
    assert client.get("/flowdesk/llm/vision").status_code == 401
    assert client.put("/flowdesk/llm/vision", json=vision_body()).status_code == 401
    assert client.get("/flowdesk/llm/vision", headers=ADMIN).json()["entered"] is None
    assert settings.current_vision_settings() is None

    saved = client.put("/flowdesk/llm/vision", json=vision_body(), headers=ADMIN)
    assert saved.status_code == 200 and "vision-key-456" not in saved.text
    shown = client.get("/flowdesk/llm/vision", headers=ADMIN)
    assert shown.json()["entered"]["model"] == "test-vision-model" and "vision-key-456" not in shown.text
    assert settings.current_vision_settings() == {"provider": "openai-compatible", "model": "test-vision-model",
                                                  "apiKey": "vision-key-456", "endpoint": "https://vision.example.com/v1"}
    assert "vision-key-456" not in caplog.text

    # The same checks as the main model: no plain http over the internet.
    bad = client.put("/flowdesk/llm/vision", json=vision_body(endpoint="http://vision.example.com/v1"), headers=ADMIN)
    assert bad.status_code == 400
    assert client.delete("/flowdesk/llm/vision", headers=ADMIN).status_code == 204
    assert settings.current_vision_settings() is None


def test_tips_are_added_edited_and_deleted_by_the_admin():
    client = TestClient(app)
    assert client.get("/flowdesk/notes").status_code == 401
    added = client.post("/flowdesk/notes", json={"application": " 2048 ", "note": "Click the board,  then use the arrow keys."},
                        headers=ADMIN)
    assert added.status_code == 201
    note = added.json()
    assert note["application"] == "2048" and note["note"] == "Click the board, then use the arrow keys." and note["approved"]
    assert client.post("/flowdesk/notes", json={"application": "2048", "note": "Click the board, then use the arrow keys."},
                       headers=ADMIN).status_code == 409
    assert client.post("/flowdesk/notes", json={"application": "", "note": "x"}, headers=ADMIN).status_code == 400
    assert client.post("/flowdesk/notes", json={"application": "Excel", "note": "x" * 301}, headers=ADMIN).status_code == 400

    edited = client.put(f"/flowdesk/notes/{note['id']}", json={"application": "2048", "note": "Use the arrow keys.", "approved": True},
                        headers=ADMIN)
    assert edited.json()["note"] == "Use the arrow keys."
    assert get_note_store().approved() == [{"application": "2048", "note": "Use the arrow keys."}]
    assert client.delete(f"/flowdesk/notes/{note['id']}", headers=ADMIN).status_code == 204
    assert client.get("/flowdesk/notes", headers=ADMIN).json() == []


def test_tips_are_kept_in_a_file_beside_the_computers(store, tmp_path):
    get_note_store().add("Excel", "Use the Name Box to go to a cell.", approved=True, source="admin")
    again = AppNoteStore(tmp_path / "app-notes.json")
    assert [n.note for n in again.list()] == ["Use the Name Box to go to a cell."]


def test_learned_tips_wait_for_approval(store, broker):
    device, token = store.pair("Front desk")
    with TestClient(app) as client, client.websocket_connect("/flowdesk/ws", headers={"Authorization": f"Bearer {token}"}) as ws:
        ws.send_text(json.dumps({"type": p.HELLO, "status": {"state": "idle"}}))
        client.portal.call(broker.set_task_device, "t1", device.id)
        ws.send_text(json.dumps({"type": p.RESULT, "result": {
            "taskId": "t1", "outcome": "succeeded", "summary": "Done.",
            "learnedNotes": [{"application": "2048", "note": "Click the board once, then use the arrow keys."},
                             {"application": "", "note": "no application"}, "not a tip"]}}))
        for _ in range(100):
            if get_note_store().list():
                break
            time.sleep(0.02)
        ws.close()

    notes = get_note_store().list()
    assert [(n.application, n.approved, n.source, n.computer) for n in notes] == [("2048", False, "learned", "Front desk")]
    assert get_note_store().approved() == []  # nothing is sent with tasks until a person approves it

    client = TestClient(app)
    approved = client.put(f"/flowdesk/notes/{notes[0].id}", json={"application": "2048", "note": notes[0].note, "approved": True},
                          headers=ADMIN)
    assert approved.json()["approved"] is True
    assert get_note_store().approved() == [{"application": "2048", "note": "Click the board once, then use the arrow keys."}]


def test_tasks_carry_the_vision_model_and_approved_tips(store, broker):
    device, _ = store.pair("Front desk")
    settings.set_vision_settings(settings.validate(vision_body(), None)[0])
    get_note_store().add("Excel", "Use the Name Box to go to a cell.", approved=True, source="admin")
    get_note_store().add("Excel", "A pending tip.", approved=False, source="learned", computer="PC")
    sent = []

    async def deliver(message):
        sent.append(message)

    async def run():
        await broker.attach_device(device.id, deliver)
        await start_task(broker, get_config(), device.id, {"name": "Front desk"},
                         {"taskId": "t-1", "instructions": "Fill the sheet"}, {"via": "test"})

    asyncio.run(run())
    task = sent[0]["task"]
    assert task["visionLlm"]["model"] == "test-vision-model"
    assert task["appNotes"] == [{"application": "Excel", "note": "Use the Name Box to go to a cell."}]


def test_without_a_vision_model_or_tips_tasks_carry_neither(store, broker):
    device, _ = store.pair("Front desk")
    sent = []

    async def deliver(message):
        sent.append(message)

    async def run():
        await broker.attach_device(device.id, deliver)
        await start_task(broker, get_config(), device.id, {"name": "Front desk"},
                         {"taskId": "t-2", "instructions": "Fill the sheet"}, {"via": "test"})

    asyncio.run(run())
    assert "visionLlm" not in sent[0]["task"] and "appNotes" not in sent[0]["task"]
