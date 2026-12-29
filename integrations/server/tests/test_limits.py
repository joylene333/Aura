"""What the server refuses before it does any work: requests that are too large or not text it can read, admin tokens tried
over and over, and names that would write lines of their own into the log."""

import json
import logging

import pytest
from starlette.testclient import TestClient

from flowdesk_server import limits
from flowdesk_server.config import FlowDeskConfig, get_config
from flowdesk_server.server import app

ADMIN = {"Authorization": "Bearer admin-secret"}
DEEP = b"[" * 200_000


def http() -> TestClient:
    return TestClient(app, raise_server_exceptions=False)


def test_a_request_without_a_key_is_refused_before_it_is_held():
    read = 0

    def much():
        nonlocal read
        for _ in range(1000):
            read += 1
            yield b"0" * 65_536

    assert http().post("/flowdesk/embed/session", content=much()).status_code == 413
    assert http().post("/flowdesk/embed/session", json={"code": "wrong"}).status_code == 401


def test_a_request_with_a_key_has_a_limit_too(store, monkeypatch):
    monkeypatch.setattr(limits.read_body, "__defaults__", (1000,))
    monkeypatch.setattr(limits.read_json, "__defaults__", (1000,))
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    large = b"0" * 2000
    assert http().post("/flowdesk/devices", content=large, headers=ADMIN).status_code == 413
    for path in ("a2a", "a2a/routines", "a2a/search"):
        assert http().post(f"/flowdesk/{path}", content=large, headers={"x-api-key": key}).status_code == 413, path


def test_text_nobody_can_read_is_refused_in_words(store):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    assert http().post("/flowdesk/embed/session", content=DEEP[:16_000]).status_code == 401
    assert http().post("/flowdesk/devices", content=DEEP, headers=ADMIN).status_code == 400
    assert http().post("/flowdesk/devices", json=["a list"], headers=ADMIN).status_code == 400
    for path in ("a2a", "a2a/routines", "a2a/search"):
        assert http().post(f"/flowdesk/{path}", content=DEEP, headers={"x-api-key": key}).status_code < 500, path
    odd = {"Authorization": "Bearer caf\u00e9".encode("latin-1")}
    assert http().get("/flowdesk/devices", headers=odd).status_code == 401
    assert http().get("/flowdesk/screenshots/abc?exp=9999999999&sig=%C3%A9").status_code == 403


@pytest.mark.parametrize("token,right", [("short-token", 429), ("long-" * 8, 200)])
def test_wrong_admin_tokens_have_to_wait(store, monkeypatch, token, right):
    monkeypatch.setenv("FLOWDESK_ADMIN_TOKEN", token)
    get_config.cache_clear()
    now = [1000.0]
    monkeypatch.setattr(limits.time, "monotonic", lambda: now[0])
    ask = lambda given: http().get("/flowdesk/devices", headers={"Authorization": f"Bearer {given}"}).status_code  # noqa: E731
    assert [http().get("/flowdesk/devices").status_code for _ in range(30)] == [401] * 30  # nothing was tried
    assert ask(token) == 200
    assert [ask("wrong") for _ in range(limits.WRONG_TRIES)] == [401] * limits.WRONG_TRIES
    # A short token could be found by trying, so it waits too; a long one could not.
    assert ask("wrong") == 429 and ask(token) == right
    now[0] += limits.WRONG_SECONDS + 1
    assert ask(token) == 200 and ask("wrong") == 401


def test_short_secrets_are_told_without_showing_them(monkeypatch, caplog):
    monkeypatch.setenv("FLOWDESK_ADMIN_TOKEN", "abc123")
    monkeypatch.setenv("FLOWDESK_SIGNING_KEY", "def456")
    with caplog.at_level(logging.WARNING, "flowdesk_server"):
        FlowDeskConfig.from_env()
    assert "FLOWDESK_ADMIN_TOKEN is short" in caplog.text and "FLOWDESK_SIGNING_KEY is short" in caplog.text
    assert "abc123" not in caplog.text and "def456" not in caplog.text


def test_a_computers_name_is_one_line_of_a_sensible_length(store):
    made = http().post("/flowdesk/devices", json={"name": " Front\r\n2026-01-01 ERROR \u202e desk "}, headers=ADMIN)
    assert made.status_code == 201 and made.json()["name"] == "Front 2026-01-01 ERROR desk"
    assert http().post("/flowdesk/devices", json={"name": "x" * 80}, headers=ADMIN).status_code == 201
    assert http().post("/flowdesk/devices", json={"name": "x" * 81}, headers=ADMIN).status_code == 400
    assert store.pair("Empfang M\u00fcnchen")[0].name == "Empfang M\u00fcnchen"
    assert json.dumps([d.name for d in store.list()]).count("\\n") == 0
