# How to test FlowDesk with your model

`flowdesk-practice` has FlowDesk do eight small jobs with made-up data on a computer, and shows which came out right. Run it once
to see how well your model does, and again after each change to see whether the change helped.

This guide writes `<RobilityFlow address>` and `<FlowDesk address>` for the two addresses in your browser, with their ports.

| Task | What FlowDesk does |
| --- | --- |
| `spreadsheet` | Builds a small table with formulas |
| `note` | Writes three lines in a text editor and copies them to a page |
| `form` | Fills in a web form with 10 fields |
| `mail` | Reads the first two mails of a mailbox |
| `search` | Finds a product in a shop |
| `article` | Finds three facts in a long article |
| `popup` | Books a room on a page with a pop-up over it |
| `two-apps` | Takes a table from a page to a spreadsheet, and its sum back |

## Part 1: update the FlowDesk server

Only the server needs the update. The FlowDesk app and the FlowDesk Agent block stay as they are.

1. In this repository's folder, run:

   ```bash
   git checkout main
   git pull
   git archive --format=zip -o flowdesk-server.zip HEAD:integrations/server
   ```

2. Copy `flowdesk-server.zip` to the server, into the folder that **holds** the `server` folder.
3. Open a terminal there and run:

   ```bash
   pkill -u "$USER" -f flowdesk-server
   mkdir backup-practice
   mv server/flowdesk_server backup-practice/
   python3 -m zipfile -e flowdesk-server.zip server
   cd server
   source .venv/bin/activate
   pip install -e ".[postgres]"
   nohup flowdesk-server > flowdesk.log 2>&1 &
   ```

   For a later update, use another name than `backup-practice`.
   Replace only `flowdesk_server`, as above, never the whole `server` folder. If that happened, see
   [If the whole `server` folder was replaced](#if-the-whole-server-folder-was-replaced).
4. In the same terminal and folder, run `flowdesk-practice --list`.

**Pass:** you see the 8 tasks.

## Part 2: make the flow

1. In RobilityFlow, make a new flow: **Chat Input → FlowDesk Agent → Chat Output**. Connect Chat Input to **Instructions**, and
   **Result** to Chat Output. Leave Tool Mode off.
2. In the FlowDesk Agent block, set:

   | Field | Value |
   | --- | --- |
   | Computer Key | The key of the computer to test on |
   | Agent | Desktop Task |
   | Model | Choose a model |
   | FlowDesk's Model | The model to test |

3. Save the flow. In its Playground, send `Open Notepad and type hello`. Go on only when that works.
4. Copy the flow's id: the long code after `/flow/` in the browser's address.
5. Create an API key in RobilityFlow's **Settings**, and copy it. Never put it in a chat, a file or a picture.

**Pass:** Notepad opens and shows the text, and you have the flow's id and an API key.

## Part 3: run the test

1. On the computer, check that FlowDesk is running, and that its browser opens `<FlowDesk address>`. Close the spreadsheet, the
   text editor and any private windows: FlowDesk takes pictures of the screen.
2. On the server, in the `server` folder, start one task. The first line is needed in every new terminal:

   ```bash
   source .venv/bin/activate
   flowdesk-practice --flow <RobilityFlow address>/api/v1/run/<flow id> --tasks popup
   ```

3. Paste the API key when asked. Nothing shows while you paste it.
4. Leave the computer's mouse and keyboard alone: moving the mouse stops the task.
5. Do the same with `--tasks mail`.
6. Then run every task three times. Allow a few hours: each of the 24 runs may take up to 15 minutes.

   ```bash
   flowdesk-practice --flow <RobilityFlow address>/api/v1/run/<flow id> --times 3 --note "the model's name"
   ```

Ctrl+C stops the test. The runs that were finished are kept.

On a Mac or Linux computer, name its applications too, for example `--spreadsheet Numbers --editor TextEdit`. Without them, the
tasks ask for Excel and Notepad.

## Part 4: read the result

```text
Task   Right  Steps  Time  Tokens in  Right before  Time before
popup    3/3     11  1:40     61,200           1/3         3:05
mail     1/3     24  4:10    150,300           1/3         4:20
All      4/6         17:30   634,500           2/6        22:15
```

(These numbers are only an example.)

- **Right** is how many runs were right. `1/3` means one of three.
- **Steps**, **Time** and **Tokens in** are the usual numbers for one run. In the last line, time and tokens are the sum.
- **Right before** and **Time before** are from the last test. They show from the second test on.
- **WRONG** says what was wrong. The test itself works: FlowDesk or the model got that job wrong.
- **but it said it was done** means the job was wrong and FlowDesk reported it as done.
- The link under a wrong run shows its steps and pictures. Cover it before you share a picture of the result.

The results are saved in the folder `practice-results`. Compare only tests on the same computer, and run each task at least three
times before you decide: a model does not do the same thing every time.

## If something goes wrong

| You see | Do this |
| --- | --- |
| `flowdesk-practice: command not found` | In the `server` folder, run `source .venv/bin/activate` and try again. Still not found: run `pip install -e ".[postgres]"` there, which adds the command, and look for an error in what it prints |
| `it did not reach a computer as a desktop task` | Check that FlowDesk is running on the computer, and the four fields in part 2. Try the flow in its Playground |
| `refused the admin token` or `FLOWDESK_ADMIN_TOKEN is not set` | Run the command in the `server` folder, where `.env` is, or add `--env-file` with the settings file's path |
| `The FlowDesk server at … does not answer` | Look at `cat flowdesk.log`. If the server runs, add `--server <FlowDesk address>` |
| `does not know the practice tasks` | The old server is still running. Do part 1 again |
| `The answer was: it answered with status 401` or `403` | RobilityFlow refused the API key. Make a new one, or use `--by-hand` in place of `--flow …`: it shows each request for you to paste in the Playground |
| The practice page does not open on the computer | Open `<FlowDesk address>` in its browser. If that fails too, the computer cannot reach the server |
| `FlowDesk asked instead of working on` | The model asked a question the task already answers. It counts as wrong. You need not do anything |
| `not finished after 15 minutes` | The task was stopped. `--minutes 30` gives each more time (at most 120) |

## If the whole `server` folder was replaced

Part 1 replaces only the code. If the whole folder was replaced, its settings (`.env`), its data (`.flowdesk`) and its installed
packages (`.venv`) went with it. To set it up again, on the server:

1. In the folder that holds `server`, look for the old data. `.flowdesk` holds the paired computers and the settings:

   ```bash
   ls -d server/.flowdesk backup/.flowdesk backup/.env
   ```

   If only `backup/.flowdesk` is there ([the test guide](TEST-GUIDE.md) makes that copy), put it back:
   `cp -r backup/.flowdesk server/`. Computers paired after the copy was made are missing. With PostgreSQL, they are in the
   database and nothing is lost.
2. Link RobilityFlow's `.env`, with its real path:

   ```bash
   pkill -u "$USER" -f flowdesk-server
   cd server
   ln -s /full/path/to/RobilityFlow/.env .env
   grep -o '^FLOWDESK_[A-Z_]*' .env
   ```

   If `ln` says `File exists`, run `mv .env old.env` and then `ln` again. If FlowDesk has a settings file of its own, copy that
   one to `server/.env` instead.
3. The last command shows the names of the settings, not their values. Check that these are there:

   | Setting | Needed |
   | --- | --- |
   | `FLOWDESK_ADMIN_TOKEN`, `FLOWDESK_PUBLIC_URL`, `FLOWDESK_SIGNING_KEY` | Always |
   | `FLOWDESK_HOST` | So that other computers can reach the server |
   | `FLOWDESK_PORT` | When the port is not 2024 |
   | `FLOWDESK_EMBED_ORIGINS` | For the FlowDesk menu in RobilityFlow |
   | `FLOWDESK_MODEL_GATEWAY_URL` | To use RobilityFlow's models |
   | `FLOWDESK_DATABASE_URL`, `FLOWDESK_DATA_KEY` | With PostgreSQL |

   Copy missing lines from `backup/.env` or `old.env`. FlowDesk reads only the names that start with `FLOWDESK_`.
4. Install and start:

   ```bash
   python3 -m venv .venv
   source .venv/bin/activate
   pip install -e ".[postgres]"
   nohup flowdesk-server > flowdesk.log 2>&1 &
   sleep 5
   cat flowdesk.log
   flowdesk-practice --list
   ```

5. Only when the old data is gone: add each computer again on the admin page, paste its new pairing key into FlowDesk on that
   computer, and put its new A2A key in the FlowDesk Agent block's **Computer Key**.

**Pass:** you see the 8 tasks, and the admin page shows your computer as online.

## How to go back

In the folder that holds `server`:

```bash
pkill -u "$USER" -f flowdesk-server
mv server/flowdesk_server backup-practice/new
mv backup-practice/flowdesk_server server/
cd server && source .venv/bin/activate
nohup flowdesk-server > flowdesk.log 2>&1 &
```
