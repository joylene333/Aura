"""FlowDesk's database: what is stored and how, the move from the JSON files, the data key, owners of learned web tasks,
the audit log, and a database that is slow or down. Runs on SQLite, and on PostgreSQL with FLOWDESK_TEST_DATABASE_URL."""

import asyncio
import json
import logging
import os
import stat
import time

import pytest
import sqlalchemy as sa
from starlette.testclient import TestClient

from flowdesk_server import cli, database, moving, routines, server
from flowdesk_server.computer_settings import SettingsDefaults
from flowdesk_server.database import Database, DatabaseError, DatabaseUnavailable, WrongDataKey, checked_url, shown
from flowdesk_server.devices import DeviceStore, hash_token
from flowdesk_server.notes import AppNoteStore
from flowdesk_server.routines import RoutineStore, validate_routine
from flowdesk_server.this_computer import ITSELF, ITSELF_V6

from conftest import TEST_KEY, everything_stored
from test_routines import LEARNED

ADMIN = {"Authorization": "Bearer admin-secret"}
NEW_KEY = "another-data-key-" * 3
REQUEST = "Open https://lakeside.example/reports and download the Zanzibar files"
STEPS = validate_routine(LEARNED)[0]
TOKEN, KEY = "flowdesk_dt_" + "t" * 40, "flowdesk_a2a_" + "k" * 40


def json_files(folder) -> None:
    """What a server from before the database left in its folder."""
    (folder / "devices.json").write_text(json.dumps([
        {"id": "d1", "name": "Front desk", "token_hash": hash_token(TOKEN), "owner": "embed:7", "created_at": "2026-01-01T00:00:00+00:00",
         "app_names": {"Ledger": "Quokka Accounts"}, "a2a_key_hash": hash_token(KEY), "a2a_key_created_at": "2026-01-02T00:00:00+00:00",
         "settings": {"appNames": {"Ledger": "Quokka Accounts"}}, "download_folder": "D:\\Reports"},
        {"id": "d0", "name": "Back office", "token_hash": hash_token("other"), "created_at": "2026-01-01T00:00:00+00:00"}]))
    (folder / "web-routines.json").write_text(json.dumps([
        {"id": "r1", **STEPS, "instructions": REQUEST, "computer": "Front desk", "unknown": 1, "last_run": {"at": "2026-01-03", "message": "Saved"}}]))
    (folder / "computer-settings.json").write_text(json.dumps({"startAtSignIn": False, "appNames": {"CRM": "Wombat"}}))
    (folder / "app-notes.json").write_text(json.dumps([
        {"id": "n1", "application": "Editor", "note": "Use the arrow keys.", "approved": True, "source": "admin"}]))


@pytest.fixture
def fresh(tmp_path, open_database, postgres, flowdesk_env):
    """The folder of an earlier version, and no database yet."""
    flowdesk_env[0].database.close()
    if postgres:
        from conftest import empty

        empty(postgres)
    else:
        (tmp_path / "flowdesk.db").unlink()
    return tmp_path


# ---- moving from the JSON files -------------------------------------------------------------


def test_the_json_files_move_in_once_and_nothing_is_paired_again(fresh, open_database, caplog):
    json_files(fresh)
    with caplog.at_level(logging.INFO):
        db = open_database()
    assert "2 computers, 1 web routines, 1 default settings, 1 app notes" in caplog.text
    store = DeviceStore(db)
    assert [d.id for d in store.list()] == ["d1", "d0"]
    front = store.find_by_token(TOKEN)
    assert front == store.find_by_a2a_key(KEY) and front.owner == "embed:7" and front.download_folder == "D:\\Reports"
    assert front.settings == {"appNames": {"Ledger": "Quokka Accounts"}} and front.app_names == {"Ledger": "Quokka Accounts"}
    assert store.get("d0").settings is None  # its own settings are still to be taken over when it connects
    [task] = RoutineStore(db).list()
    assert task.shared and task.instructions == REQUEST and task.last_run["message"] == "Saved" and task.steps == STEPS["steps"]
    assert SettingsDefaults(db).get()["startAtSignIn"] is False and AppNoteStore(db).list()[0].note == "Use the arrow keys."
    assert sorted(f.name for f in fresh.glob("*.json*")) == [
        "app-notes.json.imported", "computer-settings.json.imported", "devices.json.imported", "web-routines.json.imported"]

    store.revoke("d0")
    assert [d.id for d in DeviceStore(open_database()).list()] == ["d1"]  # not moved again

    # A copy of the database gives away no key, request or setting.
    text = everything_stored(db)
    for secret in (TOKEN, KEY, "Zanzibar", "lakeside", "Quokka", "Wombat", TEST_KEY, LEARNED["name"]):
        assert secret not in text, secret


def test_a_move_that_stops_halfway_changes_nothing_and_is_done_at_the_next_start(fresh, open_database, monkeypatch):
    json_files(fresh)
    write = moving.write

    def stops(db, connection, moved):
        moved.rows["app_notes"] = [{**moved.rows["app_notes"][0], "note": None}]  # refused by the last table
        write(db, connection, moved)

    monkeypatch.setattr(moving, "write", stops)
    with pytest.raises(DatabaseError):
        open_database()
    assert len(list(fresh.glob("*.json"))) == 4 and not list(fresh.glob("*.imported"))
    monkeypatch.setattr(moving, "write", write)
    # This time it stops after the data is saved, before the files are renamed.
    put_aside = moving.put_aside
    monkeypatch.setattr(moving, "put_aside", lambda *_: (_ for _ in ()).throw(KeyboardInterrupt()))
    with pytest.raises(KeyboardInterrupt):
        open_database()
    monkeypatch.setattr(moving, "put_aside", put_aside)
    db = open_database()
    assert len(DeviceStore(db).list()) == 2 and not list(fresh.glob("*.json"))


def test_a_broken_file_is_named_and_nothing_moves(fresh, open_database):
    json_files(fresh)
    (fresh / "web-routines.json").write_text("[{")
    with pytest.raises(DatabaseError, match="web-routines.json cannot be read"):
        open_database()
    (fresh / "web-routines.json").unlink()
    assert len(DeviceStore(open_database()).list()) == 2


def test_files_that_were_not_moved_are_left_alone(fresh, open_database, caplog):
    DeviceStore(open_database()).pair("Front desk")
    json_files(fresh)
    db = open_database()
    assert [d.name for d in DeviceStore(db).list()] == ["Front desk"]
    assert "was not moved" in caplog.text and (fresh / "devices.json").exists()


def test_a_sqlite_file_moves_to_postgresql(fresh, open_database, postgres, monkeypatch):
    if not postgres:
        pytest.skip("needs FLOWDESK_TEST_DATABASE_URL")
    json_files(fresh)
    with monkeypatch.context() as earlier:  # tried without FLOWDESK_DATABASE_URL first, so with a key it made itself
        earlier.delenv("FLOWDESK_DATA_KEY", raising=False)
        tried = Database.beside(fresh / "devices.json")
    _, added = DeviceStore(tried).pair("Laptop")
    tried.close()
    monkeypatch.setenv("FLOWDESK_DATA_KEY", TEST_KEY)  # set together with the address
    db = open_database()
    store = DeviceStore(db)
    assert [d.name for d in store.list()] == ["Front desk", "Back office", "Laptop"] and store.find_by_token(added)
    [task] = RoutineStore(db).list()
    assert task.shared and task.instructions == REQUEST
    assert (fresh / "flowdesk.db.imported").exists() and not (fresh / "flowdesk.db").exists()


# ---- the data key ------------------------------------------------------------------------------


def fill(db) -> str:
    store = DeviceStore(db)
    device, token = store.pair("Front desk")
    store.pair("Just paired")  # no settings of its own
    store.update(device.id, settings={"recordSessions": True, "detailedLogging": False})
    RoutineStore(db).add(STEPS, instructions=REQUEST)
    SettingsDefaults(db).set({"overlayColor": "blue"})
    return token


def test_the_key_can_be_changed_with_the_old_and_new_together(open_database):
    token = fill(open_database())
    with pytest.raises(WrongDataKey, match="not the key"):
        open_database([NEW_KEY])
    before = everything_stored(open_database())
    open_database([NEW_KEY, TEST_KEY])  # everything is encrypted with the new one now
    db = open_database([NEW_KEY])
    assert RoutineStore(db).list()[0].instructions == REQUEST and SettingsDefaults(db).get()["overlayColor"] == "blue"
    device = DeviceStore(db).find_by_token(token)
    assert device.settings["recordSessions"] is True and before != everything_stored(db)
    with pytest.raises(WrongDataKey):
        open_database([TEST_KEY])


def test_with_a_lost_key_the_computers_stay_paired(open_database):
    token = fill(open_database())
    db = open_database([NEW_KEY], forget_encrypted=True)
    device = DeviceStore(db).find_by_token(token)
    assert device.settings is None and RoutineStore(db).list() == [] and SettingsDefaults(db).get()["overlayColor"] == "green"
    assert db.audit_entries()[0]["action"] == "encrypted-data.forgotten"
    assert DeviceStore(open_database([NEW_KEY])).find_by_token(token)


def test_stored_text_moved_to_another_row_does_not_open(open_database):
    db = open_database()
    fill(db)
    DeviceStore(db).pair("Other")
    with db.begin() as connection:
        sealed = connection.scalar(sa.select(database.computers.c.settings).where(database.computers.c.settings.is_not(None)))
        connection.execute(database.computers.update().values(settings=sealed))
    with pytest.raises(WrongDataKey):
        DeviceStore(db)


def test_a_key_is_needed_and_must_be_long(tmp_path):
    for keys, words in (([], "Set FLOWDESK_DATA_KEY"), (["short"], "at least 32")):
        with pytest.raises(DatabaseError, match=words):
            Database(f"sqlite:///{tmp_path / 'x.db'}", keys)


@pytest.mark.skipif(os.name != "posix", reason="file modes are for Mac and Linux")
def test_without_settings_there_is_a_sqlite_file_with_a_key_of_its_own(tmp_path):
    folder = tmp_path / "new" / ".flowdesk"
    db = Database.from_settings(str(folder / "devices.json"))
    token = fill(db)
    db.close()
    assert sorted(f.name for f in folder.iterdir()) == ["data.key", "flowdesk.db"]
    assert all(stat.S_IMODE(f.stat().st_mode) == 0o600 for f in folder.iterdir())
    again = Database.from_settings(str(folder / "devices.json"))
    assert DeviceStore(again).find_by_token(token) and RoutineStore(again).list()[0].instructions == REQUEST
    again.close()


def test_setting_the_key_later_takes_over_from_the_files_own(tmp_path, monkeypatch):
    path = tmp_path / "later" / "devices.json"
    db = Database.beside(path)
    fill(db)
    db.close()
    monkeypatch.setenv("FLOWDESK_DATA_KEY", NEW_KEY)
    Database.beside(path).close()
    (path.parent / "data.key").unlink()
    db = Database.beside(path)
    assert RoutineStore(db).list()[0].instructions == REQUEST
    db.close()


# ---- the address -------------------------------------------------------------------------------


def address(host: str, more: str = "") -> str:
    return "postgresql://" + "flowdesk:" + "pw%40x" + f"@{host}/flowdesk{more}"


def test_another_machine_must_have_a_checked_certificate(monkeypatch):
    monkeypatch.delenv("FLOWDESK_DATABASE_ALLOW_UNVERIFIED", raising=False)
    for host in (f"{ITSELF}:5432", ITSELF, f"[{ITSELF_V6}]:5432", ""):
        assert "sslmode" not in checked_url(address(host)).query
    url = checked_url(address("db.example.org:5433"))
    assert dict(url.query) == {"sslmode": "verify-full", "sslrootcert": "system"} and url.drivername == "postgresql+psycopg"
    own = checked_url(address("10.0.0.5", "?sslmode=verify-ca&sslrootcert=/etc/ca.pem"))
    assert own.query["sslrootcert"] == "/etc/ca.pem"
    for weak in ("?sslmode=disable", "?sslmode=require"):
        with pytest.raises(DatabaseError, match="certificate would not be checked"):
            checked_url(address("10.0.0.5", weak))
    with pytest.raises(DatabaseError, match="certificate would not be checked"):
        checked_url(address("", "?host=10.0.0.5&sslmode=disable"))
    monkeypatch.setenv("FLOWDESK_DATABASE_ALLOW_UNVERIFIED", "true")
    assert checked_url(address("10.0.0.5", "?sslmode=disable")).query["sslmode"] == "disable"


def test_wrong_addresses_are_explained_without_the_password():
    assert shown(checked_url(address("db.example.org:5433"))) == "PostgreSQL database flowdesk on db.example.org:5433"
    for bad in ("nonsense pw%40x", address(ITSELF).replace("postgresql", "mysql"), address(ITSELF).replace("/flowdesk", ""),
                address(ITSELF + ":pw%40x")):
        with pytest.raises(DatabaseError) as problem:
            checked_url(bad)
        assert "pw%40x" not in str(problem.value) and "pw@x" not in str(problem.value)


def test_another_programs_database_is_refused(open_database, store):
    with store.database.begin() as connection:
        connection.exec_driver_sql("CREATE TABLE alembic_version (version_num text)")
    with pytest.raises(DatabaseError, match="belongs to another program"):
        open_database()


def test_a_database_from_a_newer_server_is_refused(open_database, store):
    with store.database.begin() as connection:
        connection.exec_driver_sql("UPDATE flowdesk_schema_version SET version_num = '9999'")
    with pytest.raises(DatabaseError, match="newer FlowDesk server"):
        open_database()


# ---- two programs, and a database that is down -------------------------------------------------


def test_a_change_made_by_another_program_is_seen(store, open_database):
    command_line = DeviceStore(open_database())
    _, token = command_line.pair("Laptop")
    assert store.find_by_token(token).name == "Laptop"  # asked for: looked up at once
    device, _ = store.pair("Front desk")
    command_line.pair("Third")
    store.update(device.id, download_folder="D:\\Reports")  # starts from the other's change
    assert [d.name for d in store.list()] == ["Laptop", "Front desk", "Third"]
    store.database.watch(0.05)
    command_line.revoke(device.id)
    for _ in range(100):
        if store.get(device.id) is None:
            break
        time.sleep(0.05)
    assert store.get(device.id) is None


@pytest.fixture
def down(store):
    """The database stops answering (and answers again with down(False))."""
    engine = store.database.engine

    def switch(is_down: bool = True):
        store.database.engine = Unreachable() if is_down else engine

    class Unreachable:
        def connect(self):
            time.sleep(0.2)
            raise sa.exc.OperationalError("SELECT secret", {}, Exception("connection refused\nDETAIL: (settings)=(private)"))

        def dispose(self):
            pass

    yield switch
    switch(False)


async def test_while_the_database_is_down_computers_stay_connected_and_changes_say_so(store, broker, down):
    import httpx

    device, token = store.pair("Front desk")
    _, key = store.create_a2a_key(device.id)
    server.get_note_store(), server.get_settings_defaults()
    down()
    assert store.find_by_token(token) and store.find_by_a2a_key(key) and store.list()  # nothing waits for the database
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app=server.app), base_url="http://test", headers=ADMIN) as client:
        saving = asyncio.ensure_future(client.post("/flowdesk/devices", json={"name": "New"}))
        await asyncio.sleep(0.05)
        began = time.perf_counter()
        assert (await client.get("/flowdesk/devices")).status_code == 200 and not saving.done()
        assert time.perf_counter() - began < 0.15  # while the change waits, the rest goes on
        refused = await saving
        assert refused.status_code == 503 and "nothing was changed" in refused.json()["error"]
        assert "private" not in refused.text and [d.name for d in store.list()] == ["Front desk"]
        assert (await client.get("/flowdesk/agents", headers={"x-api-key": "flowdesk_a2a_unknown"})).status_code == 503
        down(False)
        assert (await client.post("/flowdesk/devices", json={"name": "New"})).status_code == 201


def test_a_computer_nobody_knows_is_asked_to_try_again_while_the_database_is_down(store, down):
    from starlette.testclient import WebSocketDenialResponse

    down()
    with pytest.raises(WebSocketDenialResponse) as answer:
        with TestClient(server.app).websocket_connect("/flowdesk/ws", headers={"Authorization": "Bearer flowdesk_dt_new"}):
            pass
    assert answer.value.status_code == 503  # not 403, after which FlowDesk stops trying


def test_problems_never_show_what_was_being_stored(store, down):
    down()
    with pytest.raises(DatabaseUnavailable) as problem:
        store.pair("Front desk")
    assert "connection refused" in str(problem.value) and "private" not in str(problem.value) and "secret" not in str(problem.value)


# ---- whose learned web tasks -------------------------------------------------------------------


def test_a_learned_task_is_its_owners_and_earlier_ones_are_everyones(store, monkeypatch):
    tasks = RoutineStore(store.database)
    mine, _ = tasks.add(STEPS, instructions="mine", owner="embed:1")
    theirs, _ = tasks.add(STEPS, instructions="theirs", owner="embed:2")
    admins, _ = tasks.add(STEPS, instructions="admins")
    assert mine.name == theirs.name == admins.name  # one user's names do not show in another's
    assert [r.instructions for r in tasks.visible_to("embed:1")] == ["mine"]
    assert [r.instructions for r in tasks.visible_to(None)] == ["admins"] and tasks.visible_to("embed:3") == []

    with tasks.change() as change:  # one from before tasks had owners
        change.items.append(routines.WebRoutine(id="old", **{**STEPS, "name": "Old"}, instructions=REQUEST, shared=True))
    assert [r.id for r in tasks.visible_to("embed:3")] == ["old"]
    # New words and new steps for it stay with the user who brought them.
    copy_id = tasks.add_wording("old", "Get me the Zanzibar files", {}, "embed:1")
    assert copy_id != "old" and tasks.get("old").wordings == []
    assert [r.id for r in tasks.visible_to("embed:1")] == [mine.id, copy_id]
    again = tasks.replace("old", {**STEPS, "description": "New"}, instructions="Secret words", owner="embed:2")
    assert tasks.get("old").instructions == REQUEST and [r.id for r in tasks.visible_to("embed:2")] == [theirs.id, again.id]
    assert [r.id for r in tasks.visible_to("embed:3")] == ["old"]
    monkeypatch.setenv("FLOWDESK_EMBED_SHARED", "true")  # a team that shares its computers shares their tasks
    assert {r.id for r in tasks.visible_to("embed:3")} >= {"old"} and len(tasks.visible_to("embed:3")) == 2


async def test_another_users_computer_learns_the_request_for_itself(store, broker):
    from test_routines import RoutineFlowDesk

    sent = {}
    for user in ("embed:1", "embed:2"):
        device, _ = store.pair("PC of " + user, owner=user)
        flowdesk = RoutineFlowDesk(broker, device)
        await flowdesk.connect()
        await routines.start_run(device.id, REQUEST)
        await asyncio.sleep(0.05)
        sent[user] = flowdesk.runs[-1]
        routines.get_routine_store().add(STEPS, instructions=REQUEST, owner=user, computer=device.name)
        await routines.start_run(device.id, REQUEST)
        await asyncio.sleep(0.05)
        assert flowdesk.runs[-1].get("routine")  # known now
    assert not any(run.get("routine") or run.get("candidates") for run in sent.values())


# ---- the audit log -----------------------------------------------------------------------------


def test_who_did_what_is_kept_without_keys_for_180_days(store, open_database, capsys):
    client = TestClient(server.app)
    device_id = client.post("/flowdesk/devices", json={"name": "Front desk"}, headers=ADMIN).json()["id"]
    key = client.post(f"/flowdesk/devices/{device_id}/a2a-key", headers=ADMIN).json()["a2aKey"]
    client.put(f"/flowdesk/devices/{device_id}/settings", json={"own": {"startAtSignIn": False}}, headers=ADMIN)
    client.put("/flowdesk/settings", json={"settings": {"overlayColor": "blue"}}, headers=ADMIN)
    client.delete(f"/flowdesk/devices/{device_id}", headers=ADMIN)
    entries = store.database.audit_entries()
    assert [(e["action"], e["actor"]) for e in reversed(entries)] == [
        ("computer.paired", "admin"), ("a2a-key.made", "admin"), ("computer.settings-changed", "admin"),
        ("default-settings.changed", "admin"), ("computer.removed", "admin")]
    assert entries[1]["detail"] == "overlayColor" and entries[0]["computer"] == "Front desk" and key not in str(entries)

    with store.database.begin() as connection:
        connection.execute(database.audit_log.insert().values(at="2020-01-01T00:00:00+00:00", actor="admin", action="old", detail=""))
    assert "old" not in [e["action"] for e in open_database().audit_entries(days=10000)]


def test_the_command_line_uses_the_same_database(tmp_path, monkeypatch, capsys, postgres, open_database):
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("FLOWDESK_DATABASE_URL", postgres or f"sqlite:///{tmp_path / 'flowdesk.db'}")
    assert cli.main(["list"]) == 1 and "Set FLOWDESK_DATA_KEY" in capsys.readouterr().err
    monkeypatch.setenv("FLOWDESK_DATA_KEY", TEST_KEY)
    assert cli.main(["pair", "Laptop"]) == 0
    assert "Laptop" in [d.name for d in DeviceStore(open_database()).list()]
    capsys.readouterr()
    assert cli.main(["audit"]) == 0 and "computer.paired  Laptop  by flowdesk-devices" in capsys.readouterr().out
    monkeypatch.setenv("FLOWDESK_DATA_KEY", NEW_KEY)
    assert cli.main(["list"]) == 1 and "forget-encrypted" in capsys.readouterr().err
    assert cli.main(["forget-encrypted"]) == 0 and cli.main(["list"]) == 0
    assert "Laptop" in capsys.readouterr().out


def test_the_server_does_not_start_without_its_database(monkeypatch, capsys):
    import uvicorn

    from flowdesk_server import serve

    server.set_device_store(None)
    monkeypatch.setattr(uvicorn, "run", lambda *a, **k: pytest.fail("started"))
    monkeypatch.setenv("FLOWDESK_DATA_KEY", TEST_KEY)
    monkeypatch.setenv("FLOWDESK_DATABASE_URL", "postgresql://flowdesk:" + "pw%40x" + f"@{ITSELF}:9/flowdesk")
    pytest.importorskip("psycopg")
    assert serve.main(["--env-file", ""]) == 1
    said = capsys.readouterr().err
    assert "did not start" in said and f"PostgreSQL database flowdesk on {ITSELF}:9" in said and "pw@x" not in said
