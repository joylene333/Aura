"""What was set up before the product was renamed FlowDesk keeps working: AURA_* settings, the old
device store, computers that still connect to /aura/ws, and bookmarks of /aura/."""

import json
import os
import time

from starlette.testclient import TestClient

from flowdesk_langgraph import config as config_module
from flowdesk_langgraph import protocol as p
from flowdesk_langgraph.config import FlowDeskConfig, default_device_store
from flowdesk_langgraph.server import app


def test_old_environment_names_are_still_read(monkeypatch):
    monkeypatch.delenv("FLOWDESK_PUBLIC_URL")
    monkeypatch.delenv("FLOWDESK_ADMIN_TOKEN")
    monkeypatch.setenv("AURA_PUBLIC_URL", "https://old.example.com/")
    monkeypatch.setenv("AURA_ADMIN_TOKEN", "old-admin")
    monkeypatch.setenv("AURA_LLM_MODEL", "old-model")
    config = FlowDeskConfig.from_env()
    assert (config.public_url, config.admin_token, config.llm_model) == ("https://old.example.com", "old-admin", "old-model")


def test_new_environment_names_win(monkeypatch):
    monkeypatch.setenv("AURA_PUBLIC_URL", "https://old.example.com")
    assert FlowDeskConfig.from_env().public_url == "http://lg.test"


def test_the_old_device_store_is_kept_until_there_is_a_new_one(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    monkeypatch.delenv("FLOWDESK_DEVICE_STORE", raising=False)
    monkeypatch.delenv("AURA_DEVICE_STORE", raising=False)
    assert default_device_store() == ".flowdesk/devices.json"
    os.makedirs(".aura")
    open(".aura/devices.json", "w").write("{}")
    assert default_device_store() == ".aura/devices.json"
    os.makedirs(".flowdesk")
    open(".flowdesk/devices.json", "w").write("{}")
    assert default_device_store() == ".flowdesk/devices.json"


def test_computers_not_yet_updated_still_connect(store, broker):
    device, token = store.pair("Old PC", None)
    with TestClient(app) as client, client.websocket_connect("/aura/ws?machine=OLD", headers={"Authorization": f"Bearer {token}"}) as ws:
        ws.send_text(json.dumps({"type": p.HELLO, "status": {"machineName": "OLD", "state": "idle"}}))
        for _ in range(100):
            if device.id in client.portal.call(broker.list_statuses):
                break
            time.sleep(0.02)
        assert client.portal.call(broker.list_statuses)[device.id]["machineName"] == "OLD"


def test_old_admin_address_moves_to_the_new_one():
    client = TestClient(app)
    for path, location in (("/aura", "flowdesk/"), ("/aura/", "../flowdesk/")):
        response = client.get(path, follow_redirects=False)
        assert response.status_code == 308 and response.headers["location"] == location
    assert "FlowDesk admin" in client.get("/aura/").text


def teardown_module():
    config_module.get_config.cache_clear()
