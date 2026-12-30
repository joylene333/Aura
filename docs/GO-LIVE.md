# From the test set-up to real use

For the person who runs RobilityFlow and the FlowDesk server, after the [test guide](TEST-GUIDE.md) passed. Do the steps in
this order. Each one works alone, so you can stop after any of them. Commands are for a Linux server; `flowdesk-service` works the
same on Windows and Mac.

| Step | What you get | Needed |
|---|---|---|
| 1 | Everything is on the newest version | Yes |
| 2 | The FlowDesk server starts by itself | Yes |
| 3 | The FlowDesk component is in everyone's sidebar | Yes |
| 4 | The changes in RobilityFlow are in its Git repository | Yes |
| 5 | Data in PostgreSQL, with backups | Yes, for more than a few people |
| 6 | A safe address | Yes, unless everyone is on a trusted internal network |
| 7 | New passwords and keys | Yes, if any was ever shown in a chat, picture or mail |
| 8 | Colleagues use it | Yes |
| 9 | Older flows moved, old files gone | When you have time |

## Step 1: get the newest version

1. Get the latest `main` of this repository (`git pull`).
2. **FlowDesk server:** make `flowdesk-server.zip` as in the [test guide](TEST-GUIDE.md#before-you-start), put it in the folder that **holds**
   your `server` folder, and run there:

   ```bash
   pkill -u "$USER" -f flowdesk-server
   mkdir -p before && rm -rf before/flowdesk_server && mv server/flowdesk_server before/
   python3 -m zipfile -e flowdesk-server.zip server
   cd server && source .venv/bin/activate && pip install -e ".[postgres]"
   ```

3. **Model gateway:** copy `integrations/robilityflow/backend/flowdesk_gateway.py` over the one in RobilityFlow's `api/v1` folder,
   and restart RobilityFlow's backend.
4. **FlowDesk app:** build it again from this `main` on each computer that has it.

## Step 2: the FlowDesk server starts by itself

In the `server` folder, with its environment active (`source .venv/bin/activate`):

```bash
flowdesk-service install
```

It says how it was set up, and `The FlowDesk server runs: …`. From now on use these instead of `nohup` and `pkill`:

```bash
flowdesk-service status
flowdesk-service restart
flowdesk-service stop
```

**Check:** the next time the server restarts, open the FlowDesk menu without starting anything. Your computer is online.

- "A program already answers at …": the server you started by hand still runs. Run the `pkill` line it shows, then install again.
- "Why not systemd: …" is no error: it uses your crontab instead. That works as well.
- If both are refused, your account may not run programs by itself on that server: ask its administrator.

Set `FLOWDESK_SIGNING_KEY` in the server's `.env` too, to a long random string. Without it, links to screenshots stop working at each
restart.

## Step 3: the component in everyone's sidebar

So far its code is pasted in your own flow. With a components folder everyone finds it in the sidebar, and an update is one file:

1. On RobilityFlow's server, make `/opt/robilityflow-components/flowdesk/` (or another folder RobilityFlow's backend can read) and copy
   `integrations/robilityflow/components/flowdesk/flowdesk.py` into it.
2. In RobilityFlow's backend `.env`:

   ```ini
   LANGFLOW_COMPONENTS_PATH=/opt/robilityflow-components
   ```

   A fork may have renamed Langflow's settings. Then look for `components_path` in its settings file, and use the name it reads.
3. Restart the backend. The sidebar has a **flowdesk** category with **FlowDesk Agent** in it.
4. Optional: [one line in the frontend](ROBILITYFLOW-COMPONENTS.md#the-categorys-name-and-icon) gives the category an icon of its own.

Details, and what to do if it does not show: [ROBILITYFLOW-COMPONENTS.md](ROBILITYFLOW-COMPONENTS.md).

## Step 4: commit the changes in RobilityFlow

They are only on the dev server until they are in Git. In RobilityFlow's repository, on a branch of your own:

- `flowdesk_gateway.py`, and the menu's files from the [menu guide](ROBILITYFLOW-MENU.md)
- the lines you added in `router.py` for both

Never commit `.env`. On another server, such as live, its `.env` needs its own `FLOWDESK_…` lines.

## Step 5: PostgreSQL and backups

Do set-up 5 of the [test guide](TEST-GUIDE.md#set-up-5-connect-the-database), then `flowdesk-service restart`. Paired computers, settings and
learned web tasks move over by themselves.

Ask the database team to include the `flowdesk` database in their nightly backup. Keep `FLOWDESK_DATA_KEY` somewhere else: the backup
cannot be read without it. More, and how to restore: [DATABASE.md](DATABASE.md).

## Step 6: a safe address

Screenshots, tasks and keys travel between the computers, the FlowDesk server and RobilityFlow. `http` is fine only on an internal
network you trust. For anything else use `https` for both programs. [ROBILITYFLOW-MENU.md](ROBILITYFLOW-MENU.md), Step 5, shows it with IIS.

When the address changes, change these lines and restart both programs:

| Where | Line |
|---|---|
| FlowDesk server's `.env` | `FLOWDESK_PUBLIC_URL`, and `FLOWDESK_EMBED_ORIGINS` for the menu |
| Both `.env` files | `FLOWDESK_MODEL_GATEWAY_URL` |

On each paired computer, open FlowDesk's settings and change **Server address** under **Advanced**, or pair it again.

## Step 7: new passwords and keys

Replace every one that was ever in a chat, a picture or a mail:

| What | How |
|---|---|
| FlowDesk admin token | A new long random `FLOWDESK_ADMIN_TOKEN` in the FlowDesk server's `.env`, and the same one in RobilityFlow's `.env` for the menu. Restart both |
| A computer's A2A key | **New A2A key** in the FlowDesk menu, then put it in the global variable |
| A computer's pairing key | Remove the computer, add it again, and paste the new key in FlowDesk on that computer |
| A model provider's key | At the provider, then in RobilityFlow under **Settings → Model Providers** |
| Other passwords, such as a database's | Ask whoever runs that program |

Close both `.env` files to other accounts: `chmod 600 .env`.

## Step 8: colleagues

Start with one or two people for a week. For each of them:

1. Build or copy the FlowDesk app to their computer. Windows, Mac and Linux all work.
2. They open the FlowDesk menu in RobilityFlow, add their computer, and paste the pairing key in the app.
3. They make an A2A key for it, and keep it in a global variable of their own named `FLOWDESK_A2A_KEY`.
4. They set a download folder, and the applications FlowDesk may open, in **Settings** in the same menu.
5. They set up their model in RobilityFlow's **Settings → Model Providers**.
6. They run tests D1, S1 and G1 of the test guide.

Tell them: FlowDesk uses their mouse and keyboard while it works. Moving the mouse stops it, and it asks before it saves or submits.

## Step 9: older flows and old files

**Flows.** Older flows keep working. Move them one at a time: put the FlowDesk component in place of the old block, run the flow, then
delete the old block. When no flow uses an older FlowDesk block any more, the four `FLOWDESK_LLM_…` lines can leave the
FlowDesk server's `.env`: every run then brings its own model.

**Files you can delete:**

| What | When |
|---|---|
| The trial flow, and `flowdesk_trial.py` | Now |
| `flowdesk-server.zip` | Now |
| `flowdesk_desktop_task.py`, `flowdesk_web_search.py`, `flowdesk_web_routine.py` in a components folder | Now. Flows that hold those blocks carry their code |
| The `backup` and `before` folders | After a week of real use. `backup` holds an old copy of `.env`, with its passwords |

Do not delete `server/.flowdesk` or `server/.env`: they hold the paired computers and the settings.

## Later updates

1. Do step 1 again, with `flowdesk-service stop` in place of the `pkill` line and `flowdesk-service restart` at the end.
2. If `flowdesk.py` changed, copy it to the components folder and restart RobilityFlow's backend. A flow keeps the
   code it was made with: use **Update** on its FlowDesk block, or replace the block if it shows none.

To go back, stop the service, replace `server/flowdesk_server` with the one in `before`, and restart it.
