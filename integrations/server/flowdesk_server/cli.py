"""Pair, list and unpair computers:

    flowdesk-devices pair "Front desk PC" --server wss://flowdesk.example.com
    flowdesk-devices list
    flowdesk-devices revoke <id>
    flowdesk-devices a2a-key <id> [--revoke]

Uses the same store as the server (FLOWDESK_DEVICE_STORE, default .flowdesk/devices.json) and the same settings file:
give --env-file before the command when the server is started with one.
"""

from __future__ import annotations

import argparse
import sys

from .config import default_device_store, env, load_env_file
from .devices import DeviceStore, pairing_key


def main(argv: list[str] | None = None) -> int:
    settings = argparse.ArgumentParser(add_help=False)
    settings.add_argument("--env-file", default=".env", help="The FlowDesk server's settings file, if it has one (default .env).")
    for note in load_env_file(settings.parse_known_args(argv)[0].env_file):  # before the defaults below are read from it
        print(f"Note: {note}", file=sys.stderr)
    parser = argparse.ArgumentParser(prog="flowdesk-devices", parents=[settings],
                                     description="Manage computers paired with this FlowDesk server.")
    parser.add_argument("--store", default=default_device_store())
    sub = parser.add_subparsers(dest="command", required=True)

    pair = sub.add_parser("pair", help="Pair a computer and print the key to paste into FlowDesk.")
    pair.add_argument("name")
    pair.add_argument("--server", default=env("DEVICE_URL") or env("PUBLIC_URL") or "http://localhost:2024",
                      help="Address FlowDesk connects to; http(s) is turned into ws(s).")

    sub.add_parser("list", help="List paired computers.")
    revoke = sub.add_parser("revoke", help="Unpair a computer.")
    revoke.add_argument("id")
    a2a = sub.add_parser("a2a-key", help="Create (or replace) the key A2A clients use to send a computer tasks.")
    a2a.add_argument("id")
    a2a.add_argument("--revoke", action="store_true", help="Delete the computer's A2A key instead.")

    args = parser.parse_args(argv)
    store = DeviceStore(args.store)

    if args.command == "pair":
        server = args.server.rstrip("/").replace("https://", "wss://", 1).replace("http://", "ws://", 1)
        device, token = store.pair(args.name)
        print(f"Paired {device.name} (id {device.id}). Paste this key into FlowDesk > Settings > Pairing key:\n")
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
        if not store.revoke(args.id):
            print(f"No computer with id {args.id}.", file=sys.stderr)
            return 1
        print("Unpaired. If it is connected, it is disconnected the next time it reconnects.")
    elif args.command == "a2a-key":
        if args.revoke:
            if not store.revoke_a2a_key(args.id):
                print(f"No computer with id {args.id} has an A2A key.", file=sys.stderr)
                return 1
            print("A2A key deleted. A2A clients can no longer send this computer tasks.")
            return 0
        created = store.create_a2a_key(args.id)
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
