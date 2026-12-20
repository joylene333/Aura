"""Settings for the computers, set on the admin page: for all computers, or a computer's own, and its download folder."""

import asyncio

import httpx
from starlette.testclient import TestClient

from flowdesk_server import protocol as p
from flowdesk_server.computer_settings import adopt, validate, validate_applications, validate_download_folder
from flowdesk_server.devices import DeviceStore
from flowdesk_server.server import app

from fakes import FakeFlowDesk
from test_a2a import send

ADMIN = {"Authorization": "Bearer admin-secret"}
MANAGED = {"features": [p.FEATURE_MANAGED_SETTINGS]}


class Client:
    """The admin page's calls, on the test's own event loop (so the server can reach the fake FlowDesk on it)."""

    async def __aenter__(self):
        self._client = httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://lg.test", headers=ADMIN)
        return self._client

    async def __aexit__(self, *exc):
        await self._client.aclose()


def applied(flowdesk: FakeFlowDesk) -> list[dict]:
    return [m["settings"] for m in flowdesk.received if m["type"] == p.SETTINGS_APPLY]


async def test_flowdesk_gets_the_settings_for_all_computers_when_it_connects(store, broker):
    async with Client() as client:
        device, _ = store.pair("Front desk")
        saved = (await client.put("/flowdesk/settings", json={"settings": {"recordSessions": True, "overlayColor": "blue"}}))
        assert saved.status_code == 200
        assert saved.json()["defaults"]["recordSessions"] is True
        assert saved.json()["defaults"]["startAtSignIn"] is True  # FlowDesk's own default for what was left out

        flowdesk = FakeFlowDesk(broker, device, status=MANAGED)
        await flowdesk.connect()

        settings = applied(flowdesk)[-1]
        assert settings["recordSessions"] is True and settings["overlayColor"] == "blue"
        assert settings["routineFolder"] == ""
        assert "appNames" not in settings  # names go with each task


async def test_a_flowdesk_from_before_these_settings_is_sent_none(store, broker):
    async with Client() as client:
        device, _ = store.pair("Front desk")
        flowdesk = FakeFlowDesk(broker, device)
        await flowdesk.connect()
        assert applied(flowdesk) == []


async def test_saving_sends_the_settings_to_the_computers_connected_now(store, broker):
    async with Client() as client:
        first, _ = store.pair("Front desk")
        second, _ = store.pair("Back office")
        one, two = FakeFlowDesk(broker, first, status=MANAGED), FakeFlowDesk(broker, second, status=MANAGED)
        await one.connect()
        await two.connect()

        saved = (await client.put("/flowdesk/settings", json={"settings": {"detailedLogging": True}})).json()
        assert saved["sentTo"] == 2
        assert applied(one)[-1]["detailedLogging"] is True and applied(two)[-1]["detailedLogging"] is True

        # A computer's own values, for a section at a time; it follows the defaults in the others.
        own = {"applications": [{"name": "Billing", "path": "C:\\Apps\\Billing\\billing.exe", "arguments": "--fast"}],
               "onlyListedApplications": True}
        r = (await client.put(f"/flowdesk/devices/{second.id}/settings", json={"own": own}))
        assert r.status_code == 200 and r.json()["sent"] is True
        assert applied(two)[-1]["onlyListedApplications"] is True
        assert applied(two)[-1]["applications"][0] == {"name": "Billing", "path": "C:\\Apps\\Billing\\billing.exe", "arguments": "--fast"}
        assert applied(two)[-1]["detailedLogging"] is True
        assert applied(one)[-1]["onlyListedApplications"] is False

        listed = {d["id"]: d for d in (await client.get("/flowdesk/devices")).json()}
        assert listed[second.id]["ownSettings"] == ["applications"]
        assert listed[first.id]["ownSettings"] == []

        # Following the defaults again.
        (await client.put(f"/flowdesk/devices/{second.id}/settings", json={"own": {}}))
        assert applied(two)[-1]["onlyListedApplications"] is False


async def test_names_for_all_computers_and_a_computers_own_go_with_each_task(store, broker):
    async with Client() as client:
        device, _ = store.pair("Front desk")
        _, key = store.create_a2a_key(device.id)
        flowdesk = FakeFlowDesk(broker, device)
        await flowdesk.connect()

        (await client.put("/flowdesk/settings", json={"settings": {"appNames": {"ERP": "LegacyERP Client 7"}}}))
        await asyncio.wait_for(send(key, "Enter Ada"), 10)
        assert flowdesk.received[-1]["task"]["applicationNames"] == {"ERP": "LegacyERP Client 7"}

        (await client.put(f"/flowdesk/devices/{device.id}/settings", json={"own": {"appNames": {"Books": "Ledger Pro"}}}))
        flowdesk.received.clear()
        await asyncio.wait_for(send(key, "Enter Bo"), 10)
        starts = [m for m in flowdesk.received if m["type"] == p.START]
        assert starts[-1]["task"]["applicationNames"] == {"Books": "Ledger Pro"}
        # Versions before these settings read the names from the computer's record, so they are kept there too.
        assert store.get(device.id).app_names == {"Books": "Ledger Pro"}


async def test_settings_changed_on_a_computer_before_are_kept_as_its_own(store, broker):
    async with Client() as client:
        device, _ = store.pair("Front desk")
        (await client.put("/flowdesk/settings", json={"settings": {"recordSessions": True}}))
        flowdesk = FakeFlowDesk(broker, device, status=MANAGED)
        await broker.attach_device(device.id, flowdesk.deliver)
        local = {"applications": [{"name": "Billing", "path": "/opt/billing/billing"}], "onlyListedApplications": False,
                 "showOverlay": True, "overlayColor": "green", "recordSessions": False, "detailedLogging": False,
                 "startAtSignIn": True, "routineFolder": "/home/pat/Reports"}
        await flowdesk.send({"type": p.HELLO, "status": flowdesk._status(), "settings": local})

        settings = applied(flowdesk)[-1]
        assert settings["applications"] == [{"name": "Billing", "path": "/opt/billing/billing", "arguments": None}]
        assert settings["routineFolder"] == "/home/pat/Reports"
        # Not changed on the computer, so it follows the settings for all computers.
        assert settings["recordSessions"] is True
        assert store.get(device.id).settings == {"applications": settings["applications"], "onlyListedApplications": False}

        # Only the first time: later the admin page decides.
        local["applications"] = []
        await flowdesk.send({"type": p.HELLO, "status": flowdesk._status(), "settings": local})
        assert applied(flowdesk)[-1]["applications"][0]["name"] == "Billing"


async def test_a_new_computer_follows_the_settings_for_all_computers(store, broker):
    async with Client() as client:
        device, _ = store.pair("Front desk")
        (await client.put("/flowdesk/settings", json={"settings": {"recordSessions": True}}))
        flowdesk = FakeFlowDesk(broker, device, status=MANAGED)
        await flowdesk.connect()  # a fresh FlowDesk sends no settings of its own
        assert applied(flowdesk)[-1]["recordSessions"] is True
        assert store.get(device.id).settings == {}


def test_adopting_keeps_only_sections_changed_from_flowdesks_defaults():
    assert adopt(None) == {}
    assert adopt({"recordSessions": False, "startAtSignIn": True}) == {}
    assert adopt({"recordSessions": True}) == {"recordSessions": True, "detailedLogging": False}
    assert adopt({"overlayColor": "blue"}) == {"showOverlay": True, "overlayColor": "blue"}
    # A list FlowDesk would refuse is not kept, and the other sections still are.
    assert adopt({"applications": [{"name": "Prompt", "path": "C:\\Windows\\System32\\cmd.exe"}], "recordSessions": True}) == {
        "recordSessions": True, "detailedLogging": False}


def test_the_download_folder_is_set_when_adding_a_computer_and_changed_on_its_row(store, broker):
    client = TestClient(app)
    added = client.post("/flowdesk/devices", json={"name": "Front desk", "downloadFolder": "D:\\Reports"}, headers=ADMIN)
    assert added.status_code == 201
    device_id = added.json()["id"]
    assert DeviceStore(store.path).get(device_id).download_folder == "D:\\Reports"

    refused = client.post("/flowdesk/devices", json={"name": "Back office", "downloadFolder": "C:\\Windows\\Temp"}, headers=ADMIN)
    assert refused.status_code == 400 and "system" in refused.json()["error"]

    changed = client.put(f"/flowdesk/devices/{device_id}/download-folder", json={"folder": "/home/pat/Reports"}, headers=ADMIN)
    assert changed.status_code == 200 and changed.json()["downloadFolder"] == "/home/pat/Reports"
    assert client.get("/flowdesk/devices", headers=ADMIN).json()[0]["downloadFolder"] == "/home/pat/Reports"
    cleared = client.put(f"/flowdesk/devices/{device_id}/download-folder", json={"folder": ""}, headers=ADMIN)
    assert cleared.json()["downloadFolder"] == ""


def test_folders_that_are_not_the_users_own_are_refused():
    for folder in ["D:\\Reports", "C:\\Users\\pat\\Documents\\FlowDesk", "/home/pat/Reports", "/Users/pat/Documents", "~/Reports",
                   "/mnt/data", ""]:
        assert validate_download_folder(folder)[1] is None, folder
    for folder in ["C:\\", "C:\\Windows", "c:\\program files\\App", "%APPDATA%\\x", "C:\\Users\\pat\\AppData\\Local\\Temp",
                   "C:\\Users\\pat\\Start Menu\\Programs\\Startup", "\\\\server\\share", "//server/share", "/etc", "/usr/local/bin",
                   "/Library/LaunchAgents", "/Users/pat/Library/LaunchAgents", "/home/pat/.config/autostart", "/",
                   "relative\\folder", "C:\\Users\\..\\Windows", "x" * 300, "D:\\a\nb"]:
        assert validate_download_folder(folder)[1], folder


def test_settings_are_checked():
    assert validate({"recordSessions": "yes"}, partial=False)[1]
    assert validate({"overlayColor": "red"}, partial=False)[1]
    assert "Unknown" in validate({"somethingElse": True}, partial=False)[1]
    assert "together" in validate({"showOverlay": True}, partial=True)[1]
    assert validate({"showOverlay": False, "overlayColor": "blue"}, partial=True) == ({"showOverlay": False, "overlayColor": "blue"}, None)
    assert "shells" in validate_applications([{"name": "Shell", "path": "/usr/bin/bash"}])[1]
    assert "shells" in validate_applications([{"name": "PS", "path": "C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe"}])[1]
    # A program on a network share, as FlowDesk's own settings have always allowed.
    assert validate_applications([{"name": "Share", "path": "\\\\server\\apps\\app.exe"}])[1] is None
    assert "full path" in validate_applications([{"name": "Share", "path": "\\\\server"}])[1]
    assert "full path" in validate_applications([{"name": "Rel", "path": "apps\\app.exe"}])[1]
    assert "twice" in validate_applications([{"name": "A", "path": "/opt/a"}, {"name": "a", "path": "/opt/b"}])[1]
    assert validate_applications([{"name": "Billing", "path": "\"C:\\Apps\\billing.exe\"", "arguments": " --fast "}]) == (
        [{"name": "Billing", "path": "C:\\Apps\\billing.exe", "arguments": "--fast"}], None)


def test_only_the_admin_changes_the_settings_for_all_computers(store):
    device, _ = store.pair("Front desk")
    client = TestClient(app)
    assert client.get("/flowdesk/settings").status_code == 401
    assert client.put("/flowdesk/settings", json={"settings": {}}).status_code == 401
    assert client.get(f"/flowdesk/devices/{device.id}/settings").status_code == 401
    assert client.get("/flowdesk/devices/nope/settings", headers=ADMIN).status_code == 404
    assert client.put(f"/flowdesk/devices/{device.id}/settings", json={"own": {"recordSessions": True}}, headers=ADMIN).status_code == 400
    r = client.get(f"/flowdesk/devices/{device.id}/settings", headers=ADMIN).json()
    assert r["own"] == {} and r["effective"]["startAtSignIn"] is True and r["downloadFolder"] == ""


def test_the_settings_survive_a_restart(store, tmp_path):
    client = TestClient(app)
    client.put("/flowdesk/settings", json={"settings": {"startAtSignIn": False}}, headers=ADMIN)
    from flowdesk_server.computer_settings import SettingsDefaults
    assert SettingsDefaults(tmp_path / "computer-settings.json").get()["startAtSignIn"] is False


def test_a_menu_user_sets_their_own_computers_but_not_those_of_everyone(store):
    from test_embed_menu import session_for

    client = TestClient(app)
    user = session_for(client, "42", "Pat")
    mine = client.post("/flowdesk/devices", json={"name": "My PC", "downloadFolder": "/home/pat/Reports"}, headers=user).json()
    other, _ = store.pair("Someone else's", owner="99")

    defaults = client.get("/flowdesk/settings", headers=user).json()
    assert defaults["canChange"] is False and "recordSessions" in defaults["defaults"]
    assert client.put("/flowdesk/settings", json={"settings": {}}, headers=user).status_code == 401
    assert client.put(f"/flowdesk/devices/{mine['id']}/settings", json={"own": {"startAtSignIn": False}}, headers=user).status_code == 200
    assert client.get(f"/flowdesk/devices/{other.id}/settings", headers=user).status_code == 404
    assert client.put(f"/flowdesk/devices/{other.id}/download-folder", json={"folder": ""}, headers=user).status_code == 404
