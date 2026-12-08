"""Names people use for a computer's applications, set on the admin page and sent with each task."""

import asyncio

from starlette.testclient import TestClient

from flowdesk_langgraph.devices import DeviceStore, validate_app_names
from flowdesk_langgraph.server import app

from fakes import FakeFlowDesk
from test_tool_flow import make_agent, run, call_run_on_desktop

ADMIN = {"Authorization": "Bearer admin-secret"}


def test_names_are_saved_per_computer_and_survive_a_restart(store, tmp_path):
    device, _ = store.pair("Front desk")
    client = TestClient(app)

    saved = client.put(f"/flowdesk/devices/{device.id}/applications",
                       json={"names": {" ERP ": " LegacyERP Client 7 ", "Accounts": "Tally Prime"}}, headers=ADMIN)
    assert saved.status_code == 200
    assert saved.json()["appNames"] == {"ERP": "LegacyERP Client 7", "Accounts": "Tally Prime"}

    listed = client.get("/flowdesk/devices", headers=ADMIN).json()
    assert listed[0]["appNames"] == {"ERP": "LegacyERP Client 7", "Accounts": "Tally Prime"}
    assert DeviceStore(tmp_path / "devices.json").get(device.id).app_names == {"ERP": "LegacyERP Client 7", "Accounts": "Tally Prime"}


def test_names_need_the_admin_token_and_a_known_computer(store):
    device, _ = store.pair("Front desk")
    client = TestClient(app)
    assert client.put(f"/flowdesk/devices/{device.id}/applications", json={"names": {}}).status_code == 401
    assert client.put("/flowdesk/devices/nope/applications", json={"names": {}}, headers=ADMIN).status_code == 404


def test_names_are_validated():
    assert validate_app_names({"ERP": "LegacyERP"}) == ({"ERP": "LegacyERP"}, None)
    assert validate_app_names(["ERP"])[1]
    assert "Name = Installed application" in validate_app_names({"ERP": ""})[1]
    assert "twice" in validate_app_names({"ERP": "a", "erp": "b"})[1]
    assert "control" in validate_app_names({"ERP": "a\nb"})[1]
    assert "too long" in validate_app_names({"x" * 81: "a"})[1]
    assert "At most" in validate_app_names({str(i): "a" for i in range(201)})[1]

    response = TestClient(app).put("/flowdesk/devices/any/applications", json={"names": "ERP"}, headers=ADMIN)
    assert response.status_code == 400


async def test_installed_applications_reported_by_flowdesk_reach_the_admin_page(store, broker):
    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device, status={"installedApplications": ["Excel", "LegacyERP Client 7"], "applications": []})
    await flowdesk.connect()

    listed = TestClient(app).get("/flowdesk/devices", headers=ADMIN).json()
    assert listed[0]["status"]["installedApplications"] == ["Excel", "LegacyERP Client 7"]


async def test_each_task_carries_the_computers_names(store, broker):
    device, _ = store.pair("Front desk")
    store.set_app_names(device.id, {"ERP": "LegacyERP Client 7"})
    flowdesk = FakeFlowDesk(broker, device)
    await flowdesk.connect()

    agent = make_agent(call_run_on_desktop())
    await asyncio.wait_for(run(agent, {"messages": [("user", "Enter Ada")]}, {"configurable": {"thread_id": "t-names"}}), 10)

    assert flowdesk.received[0]["task"]["applicationNames"] == {"ERP": "LegacyERP Client 7"}


async def test_a_task_for_a_computer_without_names_sends_none(store, broker):
    device, _ = store.pair("Front desk")
    flowdesk = FakeFlowDesk(broker, device)
    await flowdesk.connect()

    agent = make_agent(call_run_on_desktop())
    await asyncio.wait_for(run(agent, {"messages": [("user", "Enter Ada")]}, {"configurable": {"thread_id": "t-nonames"}}), 10)

    assert "applicationNames" not in flowdesk.received[0]["task"]


def test_names_can_lead_to_a_program_path(store):
    device, _ = store.pair("Front desk")
    client = TestClient(app)
    names = {"Billing": r'"C:\Apps\Billing\billing.exe"', "Stock": r"%ProgramFiles%\Stock\stock.EXE", "ERP": "LegacyERP Client 7"}

    saved = client.put(f"/flowdesk/devices/{device.id}/applications", json={"names": names}, headers=ADMIN)

    assert saved.status_code == 200
    assert saved.json()["appNames"] == {"Billing": r"C:\Apps\Billing\billing.exe", "Stock": r"%ProgramFiles%\Stock\stock.EXE",
                                        "ERP": "LegacyERP Client 7"}


def test_program_paths_must_be_local_programs_without_arguments():
    for bad in [r"\\server\share\app.exe", r"Apps\app.exe", r"C:\Apps\run.bat", r"C:\Apps\app.exe --admin",
                r"C:\Apps\..\Windows\app.exe", "app.exe", "C:/Apps/app.exe", r"C:\Apps\a|b.exe"]:
        clean, error = validate_app_names({"X": bad})
        assert clean is None and "full path of an .exe" in error, bad
    clean, error = validate_app_names({"X": "C:\\" + "a" * 300 + ".exe"})
    assert clean is None and "too long" in error


def test_mac_application_bundles_are_program_paths():
    clean, error = validate_app_names({"Billing": "/Applications/Billing.app", "Ledger": "/Users/me/Applications/My Ledger.app/"})
    assert error is None and clean == {"Billing": "/Applications/Billing.app", "Ledger": "/Users/me/Applications/My Ledger.app/"}
    for bad in ["/usr/bin/python3", "/Applications/../tmp/Evil.app", "//server/share/App.app",
                "/Applications/Billing.app --args -x", "Applications/Billing.app", "/bin/bash", "/usr/bin/gnome-terminal"]:
        clean, error = validate_app_names({"X": bad})
        assert clean is None and "full path of an .exe" in error, bad


def test_linux_programs_and_desktop_entries_are_program_paths():
    good = {"Billing": "/opt/billing/billing", "Calc": "/usr/share/applications/libreoffice-calc.desktop",
            "Ledger": "/home/me/.local/share/applications/ledger.desktop"}
    clean, error = validate_app_names(good)
    assert error is None and clean == good
    for bad in ["/opt/billing/billing --admin", "/opt/../bin/bash", "/opt/./x", "/usr/bin/sh", "/usr/bin/python3.12",
                "/usr/share/applications/xterm.desktop", "/usr/bin/sudo", "/opt/a|b", "/opt/a;b"]:
        clean, error = validate_app_names({"X": bad})
        assert clean is None and "full path" in error, bad
