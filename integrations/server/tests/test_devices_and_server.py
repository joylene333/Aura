import base64
import json
import time

import pytest
from starlette.testclient import TestClient
from starlette.websockets import WebSocketDisconnect

from conftest import everything_stored
from flowdesk_server import protocol as p
from flowdesk_server.config import get_config
from flowdesk_server.devices import pairing_key
from flowdesk_server.screenshots import screenshot_url
from flowdesk_server.server import app
from flowdesk_server.cli import main as cli


def test_pairing_key_matches_the_dotnet_format():
    key = pairing_key("wss://agents.example.com/", "flowdesk_dt_abc")
    prefix, encoded, token = key.split(".")
    assert prefix == "flowdesk1"
    assert token == "flowdesk_dt_abc"
    assert "=" not in encoded
    assert base64.urlsafe_b64decode(encoded + "=" * (-len(encoded) % 4)).decode() == "wss://agents.example.com"


def test_store_keeps_only_hashes(store, tmp_path):
    device, token = store.pair("Front desk")
    assert token not in everything_stored(store.database)
    assert store.find_by_token(token).id == device.id
    assert store.find_by_token("flowdesk_dt_wrong") is None
    assert store.revoke(device.id)
    assert store.find_by_token(token) is None


def test_cli_pairs_and_prints_a_websocket_key(tmp_path, capsys):
    path = str(tmp_path / "cli" / "devices.json")
    assert cli(["--store", path, "pair", "Laptop", "--server", "https://agents.example.com"]) == 0
    key = next(line for line in capsys.readouterr().out.splitlines() if line.startswith("flowdesk1."))
    encoded = key.split(".")[1]
    assert base64.urlsafe_b64decode(encoded + "=" * (-len(encoded) % 4)).decode() == "wss://agents.example.com"


def test_socket_rejects_unknown_tokens(store):
    client = TestClient(app)
    with pytest.raises(WebSocketDisconnect):
        with client.websocket_connect("/flowdesk/ws", headers={"Authorization": "Bearer nope"}) as ws:
            ws.receive_text()


async def _statuses(broker):
    return await broker.list_statuses()


def test_socket_registers_the_computer_and_stores_screenshots(store, broker):
    device, token = store.pair("Front desk")
    with TestClient(app) as client, client.websocket_connect("/flowdesk/ws?machine=PC-7", headers={"Authorization": f"Bearer {token}"}) as ws:
        ws.send_text(json.dumps({"type": p.HELLO, "status": {"machineName": "PC-7", "state": "idle", "applications": ["ERP"]}}))
        # Progress for a task this computer was never given is ignored.
        ws.send_text(json.dumps({"type": p.PROGRESS, "progress": {"taskId": "t-other", "step": 1, "kind": "info", "message": "x"}}))
        client.portal.call(broker.set_task_device, "t1", device.id)
        jpeg = base64.b64encode(b"\xff\xd8fakejpeg").decode()
        ws.send_text(json.dumps({"type": p.PROGRESS, "progress": {
            "taskId": "t1", "step": 0, "kind": "screenshot", "message": "Screen",
            "screenshot": jpeg, "screenshotMediaType": "image/jpeg"}}))
        ws.send_text(json.dumps({"type": p.STATUS, "status": {"machineName": "PC-7", "state": "busy"}}))

        for _ in range(100):
            events = client.portal.call(broker.read_events, "t1", 0)
            statuses = client.portal.call(broker.list_statuses)
            if events and statuses.get(device.id, {}).get("state") == "busy":
                break
            time.sleep(0.02)

        assert statuses[device.id]["name"] == "Front desk"
        assert client.portal.call(broker.read_events, "t-other", 0) == []
        progress = events[0]["progress"]
        assert "screenshot" not in progress

        url = screenshot_url(get_config(), progress["screenshotId"])
        path = url.removeprefix("http://lg.test")
        response = client.get(path)
        assert response.status_code == 200
        assert response.content == b"\xff\xd8fakejpeg"
        assert response.headers["content-type"] == "image/jpeg"
        assert client.get(path.replace("sig=", "sig=0")).status_code == 403
        ws.close()
        for _ in range(100):
            if not client.portal.call(broker.list_statuses):
                break
            time.sleep(0.02)
        assert client.portal.call(broker.list_statuses) == {}


def test_pairing_api_needs_the_admin_token(store, broker):
    client = TestClient(app)
    assert client.post("/flowdesk/devices", json={"name": "PC"}).status_code == 401
    headers = {"Authorization": "Bearer admin-secret"}
    created = client.post("/flowdesk/devices", json={"name": "PC"}, headers=headers)
    assert created.status_code == 201
    assert created.json()["pairingKey"].startswith("flowdesk1.")
    listed = client.get("/flowdesk/devices", headers=headers).json()
    assert [(d["name"], d["online"]) for d in listed] == [("PC", False)]
    assert client.delete(f"/flowdesk/devices/{listed[0]['id']}", headers=headers).status_code == 204
    assert client.get("/flowdesk/devices", headers=headers).json() == []


@pytest.mark.parametrize("value,expected", [("fake", ""), ("", ""), ("redis://r:6379/0", "redis://r:6379/0")])
def test_only_real_redis_urls_are_used(monkeypatch, value, expected):
    from flowdesk_server.config import FlowDeskConfig
    monkeypatch.setenv("FLOWDESK_REDIS_URL", value)
    assert FlowDeskConfig.from_env().redis_url == expected


def test_pairing_keys_point_at_the_device_url(monkeypatch):
    from flowdesk_server.config import FlowDeskConfig
    monkeypatch.setenv("FLOWDESK_PUBLIC_URL", "https://chat.example.com/api")
    monkeypatch.setenv("FLOWDESK_DEVICE_URL", "https://agents.example.com")
    assert FlowDeskConfig.from_env().socket_url() == "wss://agents.example.com"
    monkeypatch.delenv("FLOWDESK_DEVICE_URL")
    assert FlowDeskConfig.from_env().socket_url() == "wss://chat.example.com/api"
