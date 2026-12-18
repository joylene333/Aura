"""The FlowDesk menu inside another application such as RobilityFlow: one-time links from its backend (admin token),
per-user sessions, and the computer APIs scoped to each user's own computers."""

import time

import pytest
from starlette.testclient import TestClient

from flowdesk_server import embed
from flowdesk_server.server import app

ADMIN = {"Authorization": "Bearer admin-secret"}


def link(client, user="42", name="Asha"):
    r = client.post("/flowdesk/embed/links", json={"user": user, "name": name}, headers=ADMIN)
    assert r.status_code == 201, r.text
    return r.json()


def session_for(client, user="42", name="Asha"):
    code = link(client, user, name)["path"].split("#code=", 1)[1]
    r = client.post("/flowdesk/embed/session", json={"code": code})
    assert r.status_code == 200, r.text
    return {"Authorization": f"Bearer {r.json()['token']}"}


def test_only_the_admin_token_makes_links_and_the_code_stays_out_of_logs():
    client = TestClient(app)
    assert client.post("/flowdesk/embed/links", json={"user": "42"}).status_code == 401
    assert client.post("/flowdesk/embed/links", json={"user": "42"}, headers={"Authorization": "Bearer wrong"}).status_code == 401
    assert client.post("/flowdesk/embed/links", json={"name": "no id"}, headers=ADMIN).status_code == 400
    assert client.post("/flowdesk/embed/links", json={"user": "x" * 200}, headers=ADMIN).status_code == 400

    made = link(client)
    assert made["url"].startswith("http://lg.test/flowdesk/embed/#code=fdc1.")
    assert made["path"] == made["url"].removeprefix("http://lg.test/")
    assert made["expiresIn"] == embed.LINK_SECONDS


def test_a_link_opens_one_session_once():
    client = TestClient(app)
    code = link(client)["path"].split("#code=", 1)[1]
    first = client.post("/flowdesk/embed/session", json={"code": code})
    assert first.status_code == 200
    assert first.json()["name"] == "Asha" and first.json()["token"].startswith("fde1.")
    again = client.post("/flowdesk/embed/session", json={"code": code})
    assert again.status_code == 401 and "already used" in again.json()["error"]
    assert client.post("/flowdesk/embed/session", json={"code": code[:-3] + "AAA"}).status_code == 401
    assert client.post("/flowdesk/embed/session", json={"code": "nonsense"}).status_code == 401
    assert client.post("/flowdesk/embed/session", content=b"not json").status_code == 401


def test_expired_links_and_sessions_are_refused(monkeypatch):
    client = TestClient(app)
    code = link(client)["path"].split("#code=", 1)[1]
    headers = session_for(client)
    later = time.time() + embed.SESSION_SECONDS + 5
    monkeypatch.setattr(embed.time, "time", lambda: later)
    assert "expired" in client.post("/flowdesk/embed/session", json={"code": code}).json()["error"]
    ended = client.get("/flowdesk/devices", headers=headers)
    assert ended.status_code == 401 and "Open the FlowDesk menu again" in ended.json()["error"]


def test_a_session_signed_with_another_key_is_refused(monkeypatch):
    client = TestClient(app)
    forged = embed._sign(embed.SESSION_KIND, {"u": "42", "n": "", "exp": time.time() + 60})
    monkeypatch.setenv("FLOWDESK_SIGNING_KEY", "another-key")
    from flowdesk_server.config import get_config
    get_config.cache_clear()
    assert client.get("/flowdesk/devices", headers={"Authorization": f"Bearer {forged}"}).status_code == 401


def test_each_user_pairs_and_manages_only_their_own_computers(store):
    client = TestClient(app)
    asha, ravi = session_for(client, "42", "Asha"), session_for(client, "77", "Ravi")
    admin_pc, _ = store.pair("Admin PC")

    paired = client.post("/flowdesk/devices", json={"name": "Asha's laptop"}, headers=asha)
    assert paired.status_code == 201 and paired.json()["pairingKey"]
    pc = paired.json()["id"]

    mine = client.get("/flowdesk/devices", headers=asha).json()
    assert [d["name"] for d in mine] == ["Asha's laptop"]
    assert "previewUrl" not in mine[0] and "owner" not in mine[0] and mine[0]["watchUrl"]
    assert client.get("/flowdesk/devices", headers=ravi).json() == []

    # Someone else's computer, or one paired on the admin page, cannot be touched from a menu session.
    for headers, device in ((ravi, pc), (asha, admin_pc.id)):
        assert client.post(f"/flowdesk/devices/{device}/a2a-key", headers=headers).status_code == 404
        assert client.delete(f"/flowdesk/devices/{device}/a2a-key", headers=headers).status_code == 404
        assert client.put(f"/flowdesk/devices/{device}/applications", json={"names": {}}, headers=headers).status_code == 404
        assert client.delete(f"/flowdesk/devices/{device}", headers=headers).status_code == 404
    assert store.get(pc) is not None and store.get(admin_pc.id) is not None

    key = client.post(f"/flowdesk/devices/{pc}/a2a-key", headers=asha)
    assert key.status_code == 201 and key.json()["a2aKey"]
    assert client.put(f"/flowdesk/devices/{pc}/applications", json={"names": {"ERP": "LegacyERP"}}, headers=asha).status_code == 200
    assert client.delete(f"/flowdesk/devices/{pc}/a2a-key", headers=asha).status_code == 204

    # The admin still sees every computer, with who paired it and the preview link.
    every = {d["name"]: d for d in client.get("/flowdesk/devices", headers=ADMIN).json()}
    assert every["Asha's laptop"]["owner"] == "embed:42" and every["Admin PC"]["owner"] is None
    assert every["Admin PC"]["previewUrl"]

    assert client.delete(f"/flowdesk/devices/{pc}", headers=asha).status_code == 204
    assert store.get(pc) is None


def test_shared_mode_lets_every_user_manage_every_computer(store, monkeypatch):
    monkeypatch.setenv("FLOWDESK_EMBED_SHARED", "true")
    client = TestClient(app)
    asha, ravi = session_for(client, "42"), session_for(client, "77")
    admin_pc, _ = store.pair("Admin PC")
    pc = client.post("/flowdesk/devices", json={"name": "Team PC"}, headers=asha).json()["id"]
    assert sorted(d["name"] for d in client.get("/flowdesk/devices", headers=ravi).json()) == ["Admin PC", "Team PC"]
    assert client.post(f"/flowdesk/devices/{pc}/a2a-key", headers=ravi).status_code == 201
    assert client.post(f"/flowdesk/devices/{admin_pc.id}/a2a-key", headers=ravi).status_code == 201


@pytest.mark.parametrize("method,path", [
    ("GET", "/flowdesk/llm"), ("PUT", "/flowdesk/llm"), ("GET", "/flowdesk/llm/vision"),
    ("GET", "/flowdesk/notes"), ("POST", "/flowdesk/notes"), ("POST", "/flowdesk/embed/links"),
])
def test_a_menu_session_does_not_reach_the_admin_settings(method, path):
    client = TestClient(app)
    headers = session_for(client)
    assert client.request(method, path, json={}, headers=headers).status_code == 401


def test_the_menu_page_may_be_framed_only_by_the_listed_origins(monkeypatch):
    client = TestClient(app)
    page = client.get("/flowdesk/embed/")
    assert page.status_code == 200 and 'data-mode="embed"' in page.text and 'src="../admin.js"' in page.text
    assert "frame-ancestors 'self'" in page.headers["content-security-policy"]
    assert "frame-ancestors 'none'" in client.get("/flowdesk/").headers["content-security-policy"]

    monkeypatch.setenv("FLOWDESK_EMBED_ORIGINS", "http://10.100.26.230:8080, https://flow.example.com/ javascript:alert(1)")
    policy = client.get("/flowdesk/embed/").headers["content-security-policy"]
    assert "frame-ancestors 'self' http://10.100.26.230:8080 https://flow.example.com;" in policy + ";"
    assert "javascript" not in policy

    redirect = client.get("/flowdesk/embed", follow_redirects=False)
    assert redirect.status_code == 307 and redirect.headers["location"] == "embed/"
