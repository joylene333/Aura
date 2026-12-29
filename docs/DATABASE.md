# FlowDesk's database

**In short:** the FlowDesk server keeps the paired computers, their settings, the learned web tasks, the tips and an audit
log in PostgreSQL. Without a database address it uses a SQLite file, which is enough to try FlowDesk on one computer.
Data from an earlier version's JSON files moves in by itself at the first start, and no computer is paired again.

The computers themselves (Windows, Mac or Linux) need no change: only the server uses the database.

## Set up PostgreSQL

Do this once. The database can be on the same PostgreSQL server as RobilityFlow's, but it must be a separate one with
its own login. FlowDesk refuses a database that holds another program's tables.

### 1. Create the login and the database

A database administrator runs this in `psql`. Replace the password with a long random one. Letters and digits only
keeps the address in step 2 simple.

```sql
CREATE ROLE flowdesk LOGIN PASSWORD '<a long random password>';
CREATE DATABASE flowdesk OWNER flowdesk;
REVOKE ALL ON DATABASE flowdesk FROM PUBLIC;
```

The last line keeps other logins, RobilityFlow's included, out of FlowDesk's database. To keep FlowDesk's login out of
RobilityFlow's database too, run the lines below, with that database's name and login. First check that no other program
relies on the open access they remove.

```sql
GRANT CONNECT, TEMPORARY ON DATABASE <robilityflow database> TO <robilityflow login>;
REVOKE CONNECT ON DATABASE <robilityflow database> FROM PUBLIC;
```

### 2. Add two settings

In the `.env` file the FlowDesk server reads (it can be [RobilityFlow's](../integrations/server/README.md#one-env-file-with-robilityflow)):

```ini
FLOWDESK_DATABASE_URL=postgresql://flowdesk:<password>@<database address>:5432/flowdesk
FLOWDESK_DATA_KEY=<a random string of 32 characters or more>
```

Make the key with:

```bash
python3 -c "import secrets; print(secrets.token_urlsafe(32))"
```

**Keep a copy of `FLOWDESK_DATA_KEY` somewhere safe, apart from the database's backups.** Without it the stored settings
and learned web tasks cannot be read.

If the password has special characters, write them as codes: `@` is `%40`, `/` is `%2F`, `:` is `%3A`, `#` is `%23` and
`%` is `%25`.

### 3. Install the PostgreSQL package and start

In the server's folder, with its Python environment on:

```bash
pip install -e ".[postgres]"
flowdesk-server
```

The start text says `Data is kept in the PostgreSQL database flowdesk on <database address>:5432`. When there was data to move, the
log says what moved: `Moved FlowDesk's data from its JSON files to …: 2 computers, 5 web routines, …`.

**Check:** open the admin page. The computers are there and connect by themselves.

### When the database is on another machine

The connection must be encrypted and the server's certificate checked. FlowDesk asks for that by itself
(`sslmode=verify-full`). If the certificate comes from your organisation's own authority, name its certificate file:

```ini
FLOWDESK_DATABASE_URL=postgresql://flowdesk:<password>@db.example.org:5432/flowdesk?sslmode=verify-full&sslrootcert=/etc/ssl/our-ca.pem
```

A test network without certificates needs both `?sslmode=disable` in the address and
`FLOWDESK_DATABASE_ALLOW_UNVERIFIED=true`. Do not use that for real data.

## What is stored

| Table | What it holds | Protection |
|---|---|---|
| `computers` | Name, owner, download folder, own settings, application names | Pairing token and A2A key as hashes only. Settings and names encrypted |
| `web_routines` | Learned web tasks: the request, its other wordings, inputs, steps and last run | Encrypted |
| `default_settings` | The settings for all computers | Encrypted |
| `app_notes` | Tips about applications | Not encrypted: they hold no task data or keys |
| `audit_log` | Who paired or removed a computer, made a key or changed settings, and when. Kept for 180 days | Never holds a key or a request |

`revisions`, `server_info` and `flowdesk_schema_version` are FlowDesk's own bookkeeping. Provider keys, model tokens,
screenshots and the progress of running tasks are never stored.

## Moving from the JSON files

At the first start with an empty database, the server copies `devices.json`, `web-routines.json`,
`computer-settings.json` and `app-notes.json` from its folder (`.flowdesk`).

- It copies all of the data or none of it. If something is wrong, it says so and does not start; the files stay as they were.
- The files are then renamed to end in `.imported`. Delete them once everything is confirmed. Until then they are the way
  back: stop the server, remove `.imported` from their names, and start the earlier version.
- If FlowDesk ran on its SQLite file first, that file's data moves to PostgreSQL the same way. Set the address whenever
  the database is ready.

## Learned web tasks belong to someone

A learned web task is used only for the person who taught it: the owner of the computer it was learned on. Tasks learned on
computers paired on the admin page are used by those computers. Tasks learned before this version stay everyone's. When a
person's request changes one of those, they get a copy of their own, so their words never reach others. With
`FLOWDESK_EMBED_SHARED=true`, everyone manages every computer and shares every task.

## Everyday jobs

| Job | How |
|---|---|
| See the audit log | `flowdesk-devices audit --days 30` |
| Change the data key | Set `FLOWDESK_DATA_KEY=<new>,<old>` and restart. Everything is encrypted again with the new key. Then remove the old one |
| The data key is lost | Stop the server, set a new key and run `flowdesk-devices forget-encrypted`. Computers stay paired and A2A keys keep working. Settings and learned web tasks are gone |
| Change the database password | Change it in PostgreSQL and in the `.env`, then restart |
| Back up | `pg_dump` the `flowdesk` database, and keep the data key elsewhere |

Add `--env-file /path/to/.env` right after `flowdesk-devices` when the server is started with one.

## When the database is slow or down

Connected computers stay connected, and work that is already known goes on, because the server also keeps what it needs in
memory. Changes, such as pairing a computer, answer that the database does not respond and that nothing was changed. If a
web task was just learned, its result says its steps could not be saved. The server reconnects by itself.

| Message at start | What to do |
|---|---|
| "FlowDesk's database did not answer … Connection refused" | Check the host and port, and that PostgreSQL runs |
| "password authentication failed" | Check the password in the address, and the codes for its special characters |
| "Set FLOWDESK_DATA_KEY" | Add the key (step 2) |
| "FLOWDESK_DATA_KEY is not the key …" | Put the earlier key back, or see "The data key is lost" |
| "belongs to another program" | The address points at another program's database. Give FlowDesk its own |
| "PostgreSQL needs one more package" | `pip install -e ".[postgres]"` |

## Without PostgreSQL

With no `FLOWDESK_DATABASE_URL`, the server uses `.flowdesk/flowdesk.db`, a SQLite file with the same tables and
encryption. If `FLOWDESK_DATA_KEY` is not set, it makes a key in `.flowdesk/data.key`. Only the account that runs the server
can read both files.
