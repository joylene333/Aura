"""The demo page (/flowdesk/demo/): served with a strict CSP, its computer endpoint opened only by an A2A key, and
turned off by FLOWDESK_DEMO_PAGE=false. Its A2A calls are the agents' own, tested in test_a2a, test_search and
test_routines."""

from starlette.testclient import TestClient

from flowdesk_server import routines as routines_module
from flowdesk_server.routines import validate_routine
from flowdesk_server.server import app

from fakes import FakeFlowDesk


def test_the_demo_page_and_its_script_are_served_with_a_strict_policy():
    client = TestClient(app)
    page = client.get("/flowdesk/demo/")
    assert page.status_code == 200 and "FlowDesk demo" in page.text and '<script src="demo.js">' in page.text
    policy = page.headers["content-security-policy"]
    assert "script-src 'self'" in policy and "connect-src 'self'" in policy and "frame-ancestors 'none'" in policy
    assert "<script>" not in page.text  # no inline script
    script = client.get("/flowdesk/demo/demo.js")
    assert script.status_code == 200 and script.headers["content-type"].startswith("text/javascript")
    assert "innerHTML" not in script.text  # FlowDesk's replies are shown as text only
    redirect = client.get("/flowdesk/demo", follow_redirects=False)
    assert redirect.status_code == 307 and redirect.headers["location"] == "demo/"


def test_the_computer_endpoint_needs_the_computers_a2a_key(store):
    client = TestClient(app)
    assert client.get("/flowdesk/demo/computer").status_code == 401
    assert client.get("/flowdesk/demo/computer", headers={"x-api-key": "flowdesk_a2a_wrong"}).status_code == 401
    # The admin token is not an A2A key.
    assert client.get("/flowdesk/demo/computer", headers={"Authorization": "Bearer admin-secret"}).status_code == 401

    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    body = client.get("/flowdesk/demo/computer", headers={"x-api-key": key}).json()
    assert body["name"] == "Front desk" and body["online"] is False and body["features"] == [] and body["routines"] == []
    assert body["watch"].startswith(f"computers/{device.id}/watch?exp=")
    # The watch link works.
    assert client.get("/flowdesk/" + body["watch"]).status_code == 200


async def test_the_computer_endpoint_says_what_flowdesk_can_do_and_lists_only_approved_routines(store, broker):
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    flowdesk = FakeFlowDesk(broker, device, status={"features": ["webSearch", "webRoutines"]})
    await flowdesk.connect()
    routine = {"name": "Reports", "description": "Monthly reports.", "inputs": [{"name": "month", "default": "May"}],
               "steps": [{"action": "open", "url": "https://example.org/reports"}, {"action": "download"}]}
    store_ = routines_module.get_routine_store()
    store_.add(validate_routine(routine)[0], approved=True, source="admin")
    store_.add(validate_routine({**routine, "name": "Pending"})[0], approved=False, source="learned")

    body = TestClient(app).get("/flowdesk/demo/computer", headers={"x-api-key": key}).json()
    assert body["online"] is True and body["machineName"] == "PC-7" and body["state"] == "idle"
    assert body["features"] == ["webSearch", "webRoutines"]
    assert body["routines"] == [{"name": "Reports", "description": "Monthly reports.", "inputs": [{"name": "month", "default": "May"}]}]


def test_the_demo_page_can_be_turned_off(monkeypatch, store):
    monkeypatch.setenv("FLOWDESK_DEMO_PAGE", "false")
    client = TestClient(app)
    device, _ = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    for path in ("/flowdesk/demo/", "/flowdesk/demo/demo.js", "/flowdesk/demo/computer"):
        assert client.get(path, headers={"x-api-key": key}).status_code == 404
