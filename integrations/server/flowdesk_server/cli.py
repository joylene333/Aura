"""Pair, list and unpair computers:

    flowdesk-devices pair "Front desk PC" --server wss://flowdesk.example.com
    flowdesk-devices list
    flowdesk-devices revoke <id>
    flowdesk-devices a2a-key <id> [--revoke]
    flowdesk-devices audit [--days 30]     # who paired or removed a computer, made a key or changed settings
    flowdesk-devices forget-encrypted      # when FLOWDESK_DATA_KEY is lost: removes what it encrypted

Uses the same database as the server (FLOWDESK_DATABASE_URL, or without one the SQLite file in .flowdesk) and the same
settings file: give --env-file before the command when the server is started with one.
"""

from __future__ import annotations

import argparse
import sys

from .config import DEFAULT_URL, default_device_store, env, load_env_file
from .database import AUDIT_DAYS, Database, DatabaseError
from .devices import DeviceStore, pairing_key

BY = "flowdesk-devices"
"""Who made the change, in the audit log."""


def main(argv: list[str] | None = None) -> int:
    settings = argparse.ArgumentParser(add_help=False)
    settings.add_argument("--env-file", default=".env", help="The FlowDesk server's settings file, if it has one (default .env).")
    for note in load_env_file(settings.parse_known_args(argv)[0].env_file):  # before the defaults below are read from it
        print(f"Note: {note}", file=sys.stderr)
    parser = argparse.ArgumentParser(prog="flowdesk-devices", parents=[settings],
                                     description="Manage computers paired with this FlowDesk server.")
    parser.add_argument("--store", default=None, help="The folder and file name computers were kept in before the database "
                                                      "(such as .flowdesk/devices.json): uses the SQLite database there.")
    sub = parser.add_subparsers(dest="command", required=True)

    pair = sub.add_parser("pair", help="Pair a computer and print the key to paste into FlowDesk.")
    pair.add_argument("name")
    pair.add_argument("--server", default=env("DEVICE_URL") or env("PUBLIC_URL") or DEFAULT_URL,
                      help="Address FlowDesk connects to; http(s) is turned into ws(s).")

    sub.add_parser("list", help="List paired computers.")
    revoke = sub.add_parser("revoke", help="Unpair a computer.")
    revoke.add_argument("id")
    a2a = sub.add_parser("a2a-key", help="Create (or replace) the key A2A clients use to send a computer tasks.")
    a2a.add_argument("id")
    a2a.add_argument("--revoke", action="store_true", help="Delete the computer's A2A key instead.")

    audit = sub.add_parser("audit", help="Show who paired or removed a computer, made a key or changed settings.")
    audit.add_argument("--days", type=int, default=30, help=f"How far back (default 30; kept for {AUDIT_DAYS}).")
    sub.add_parser("forget-encrypted", help="When FLOWDESK_DATA_KEY is lost: remove the stored settings and learned web tasks. "
                                            "Computers stay paired and A2A keys keep working. Stop the server first.")

    args = parser.parse_args(argv)
    try:
        return _run(args)
    except DatabaseError as error:
        print(error, file=sys.stderr)
        return 1


def _run(args: argparse.Namespace) -> int:
    forget = {"forget_encrypted": args.command == "forget-encrypted"}
    database = Database.beside(args.store, **forget) if args.store else Database.from_settings(default_device_store(), **forget)
    store = DeviceStore(database)

    if args.command == "audit":
        entries = database.audit_entries(args.days)
        for e in reversed(entries):
            print("  ".join(x for x in (e["at"], e["action"], e["computer"] or "", f"by {e['actor']}", e["detail"]) if x))
        if not entries:
            print("Nothing was changed in that time.")
        return 0
    if args.command == "forget-encrypted":
        print("Stored text opens with FLOWDESK_DATA_KEY. What an earlier, lost key had encrypted, if anything, is removed.")
        return 0

    if args.command == "pair":
        server = args.server.rstrip("/").replace("https://", "wss://", 1).replace("http://", "ws://", 1)
        device, token = store.pair(args.name, by=BY)
        print(f"Paired {device.name} (id {device.id}). Paste this key into FlowDesk on that computer (when it is paired already: Settings, Change key):\n")
        print(pairing_key(server, token))
        print("\nThe key is shown only once.")
    elif args.command == "list":
        devices = store.list()
        if not devices:
            print("No computers are paired.")
        for d in devices:
            a2a = f"  A2A key since {d.a2a_key_created_at}" if d.a2a_key_hash else ""
            print(f"{d.id}  {d.name}  paired {d.created_at}{a2a}")
    elif args.command == "revoke":
        if not store.revoke(args.id, by=BY):
            print(f"No computer with id {args.id}.", file=sys.stderr)
            return 1
        print("Unpaired. If it is connected, it is disconnected the next time it reconnects.")
    elif args.command == "a2a-key":
        if args.revoke:
            if not store.revoke_a2a_key(args.id, by=BY):
                print(f"No computer with id {args.id} has an A2A key.", file=sys.stderr)
                return 1
            print("A2A key deleted. A2A clients can no longer send this computer tasks.")
            return 0
        created = store.create_a2a_key(args.id, by=BY)
        if created is None:
            print(f"No computer with id {args.id}.", file=sys.stderr)
            return 1
        device, key = created
        print(f"A2A key for {device.name}. A2A clients send it in the x-api-key header (or as a bearer token)"
              " to /flowdesk/a2a on this server; it replaces any earlier key:\n")
        print(key)
        print("\nThe key is shown only once.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
