# FlowDesk server

The server side of FlowDesk. FlowDesk on each computer connects **out** to it over a WebSocket, and agents send
FlowDesk tasks through it over [A2A](https://a2a-protocol.org). The test setup is a Langflow agent with the
**A2A Agent** component as its tool ([`../langflow/flowdesk-flow.json`](../langflow/flowdesk-flow.json)), but any
A2A client works.

It serves:

* `/flowdesk/` — the admin page: add computers and get their pairing key and A2A key, and see the learned web tasks;
  with `FLOWDESK_ADMIN_ADVANCED=true`, also tips and application names.
* `/flowdesk/a2a` — the A2A endpoint (A2A 1.0 and 0.3, on the official `a2a-sdk`). Its agent card is at
  `/flowdesk/a2a/.well-known/agent-card.json`.
* `/flowdesk/agents` — the list of this server's agents, for applications that offer them all
  ([below](#the-list-of-agents)).
* `/flowdesk/demo/` — a demo page: give FlowDesk desktop tasks, web searches and web routines with a computer's A2A
  key, and watch them live, with no Langflow or Robility Flow in front ([below](#demo-page)).
* `/flowdesk/ws` — where FlowDesk connects with its device token.
* `/flowdesk/screenshots/...` — signed links to FlowDesk's screen, kept for 24 hours.

```
 Langflow agent ── A2A Agent tool ──HTTP (x-api-key)──▶ FlowDesk server ◀──WebSocket (device token)── FlowDesk
 (Playground)                                          /flowdesk/a2a        /flowdesk/ws              (Windows, Mac
       ▲  question + screenshot link ◀──────────────── task.input_request ◀────────────────────────── or Linux)
       └─ the person's answer ────────────────────────▶ task.reply ─────────────────────────────────▶
          FlowDesk's summary ◀───────────────────────── task.result ◀────────────────────────────────
```

## Run it

Python 3.11 or later, on Windows, macOS or Linux:

```bash
cd integrations/server
python -m venv .venv
source .venv/bin/activate          # Windows: .venv\Scripts\activate
pip install -e .
cp .env.example .env               # Windows: copy .env.example .env
```

Set `FLOWDESK_ADMIN_TOKEN` in `.env` to any long random string (your password for the admin page), then:

```bash
flowdesk-server
```

It prints the addresses of the admin page (`/flowdesk/`) and the A2A agent (`/flowdesk/a2a`). Options: `--host`
(default: this computer only; `--help` names the address that lets other computers connect), `--port` (default `2024`), `--env-file` (default `.env`) and `--log-level`. `FLOWDESK_HOST`
and `FLOWDESK_PORT` do the same. Settings already in the environment win over the `.env` file.

### One `.env` file with RobilityFlow

When both programs run on the same machine, FlowDesk's settings can sit in RobilityFlow's `.env`, so the admin token is
written once:

```bash
flowdesk-server --env-file /path/to/RobilityFlow/.env
```

- FlowDesk takes only names that start with `FLOWDESK_` from the file. RobilityFlow's passwords and keys stay unread.
  (`AURA_`, the old name of `FLOWDESK_`, is read too.)
- A model key goes in `FLOWDESK_LLM_API_KEY`. `OPENAI_API_KEY` and similar names are read only from the real
  environment, not from the file.
- `${OTHER_NAME}` is not filled in: write each value out.
- `flowdesk-devices --env-file /path/to/RobilityFlow/.env list` uses the same settings.
- Close the file to other accounts (`chmod 600 .env` on Linux and Mac), never commit it, and give dev and live their own.
- Restart both programs after a change.

### Start it with the computer

`flowdesk-server` in a window stops with the window, and does not come back after a restart. To run it in the background,
in the folder with its `.env`:

```bash
flowdesk-service install      # sets it up and starts it
flowdesk-service status       # does it run, and where is its log
flowdesk-service restart      # after a change of .env, or an update
flowdesk-service stop
flowdesk-service remove       # it no longer starts by itself; data and .env stay
```

| System | What it uses | Starts |
|---|---|---|
| Linux | A systemd service of your own account. Where the account may not have one that runs while it is signed out, a crontab line (`@reboot`) | With the computer |
| Mac | A launch agent | When you sign in |
| Windows | An entry in your account's Run list | When you sign in |

- It needs no administrator rights. On Linux it says which of the two it used, and why.
- It starts the server again when it ends by itself, for example while the database is not up yet.
- The log is `flowdesk.log` in the same folder. At 10 MB it becomes `flowdesk.log.1`, and the one before is removed.
- Only `.env` counts, not variables set in your window. For one file with RobilityFlow on Linux or Mac, make `.env` a link to
  it: `ln -s /path/to/RobilityFlow/.env .env`.
- Stop a server you started by hand first. It says so if one is in the way.

`flowdesk-server` is a plain [Starlette](https://www.starlette.io) app run with uvicorn. To host it another way,
serve `flowdesk_server.server:app`, or call `include_flowdesk_routes(app)` on your own Starlette app.

### Where data is kept

Paired computers (as hashes of their keys), settings, learned web tasks, tips and an audit log are kept in a database: a
SQLite file in `.flowdesk` to try FlowDesk, or PostgreSQL. Setting up PostgreSQL, the move from the earlier JSON files,
encryption and backups are in [docs/DATABASE.md](../../docs/DATABASE.md).

## Pair a computer and give it an A2A key

FlowDesk's model is set in `.env` (`FLOWDESK_LLM_PROVIDER`, `FLOWDESK_LLM_ENDPOINT`, `FLOWDESK_LLM_MODEL`,
`FLOWDESK_LLM_API_KEY`). It is sent to FlowDesk with each task over the authenticated socket, never put in A2A
messages and never shown on the page. Desktop tasks need a model that accepts images; when it does not, the task
stops at once with "The model … does not accept images". Web search and web routines work with a text-only model.

On the admin page, sign in with `FLOWDESK_ADMIN_TOKEN`. It shows the model in use and the computers:

1. Type a name (and, if you like, the **folder for web routine downloads** on that computer) and click **Add
   computer**. You get two keys, each shown only once: the **pairing key**, to paste into
   FlowDesk on that PC (it asks for the key when it opens), and the computer's **A2A key**, with the three agent URLs
   (`/flowdesk/a2a`, `/flowdesk/a2a/search`, `/flowdesk/a2a/routines`) to use it with.
2. Each computer's row has its download folder (**Edit** changes it), **Watch**, **New A2A key** (replaces the key)
   and **Remove** (unpairs it; both keys stop working). The server keeps only hashes of pairing tokens and A2A keys.
3. **Settings** (top right of the Computers card) sets how FlowDesk behaves, so nobody has to open FlowDesk on the
   computer: **Allowed applications** (and "Only let FlowDesk open the applications listed here"), **Recordings and
   logs**, the **Screen frame** and its colour, **Start at sign-in**, and **Names for applications**. **For** picks
   *All computers (defaults)* or one computer; a computer follows the defaults except in a section where **Same as
   all computers** is unticked. FlowDesk gets the settings when it connects and whenever they are saved
   (`settings.apply` on its socket), and keeps the last ones it got.

* **Names for applications**: map what people call an application to what the computer has installed
   (`ERP = LegacyERP Client 7`), or to the full path of a program the menu doesn't list
   (`Billing = C:\Apps\Billing\billing.exe`, `/Applications/Billing.app`, `/opt/billing/billing`). FlowDesk checks a
   path on the computer before opening it, and never opens command shells or system tools.
* **The download folder** must be a folder of the user's own on that computer. The page refuses system, program
  and start-up folders, hidden folders, whole drives and network folders, and FlowDesk checks again on the computer
  (it knows the real folders there): if it refuses one, it saves to `Downloads/FlowDesk` and the computer's row
  says why.
* In the FlowDesk menu of another application, a user changes the settings of their own computers only; the
  settings for all computers are the admin's. The defaults are kept, encrypted, in the
  database.

The **Learned web tasks** list shows the web requests FlowDesk has learned ([below](#web-routines)), with **Forget**.
With `FLOWDESK_ADMIN_ADVANCED=true` the page also shows **Tips about applications**, and on each row **Remove A2A key**
and **Langflow + preview**.

The same from a shell:

```bash
flowdesk-devices pair "Front desk PC"     # prints the pairing key
flowdesk-devices list
flowdesk-devices a2a-key <id>             # prints the A2A key; --revoke removes it
flowdesk-devices revoke <id>              # unpairs and disconnects
```

Or the API, with `Authorization: Bearer $FLOWDESK_ADMIN_TOKEN`: `POST /flowdesk/devices {"name": "..."}` returns
`pairingKey`; `GET /flowdesk/devices` lists computers and which are online; `DELETE /flowdesk/devices/{id}` unpairs;
`POST` and `DELETE /flowdesk/devices/{id}/a2a-key` create and remove the A2A key; `GET`, `PUT` and
`DELETE /flowdesk/llm` read, set and remove the model (never returning its key).

## Use it from Langflow

The repository's main [README](../../README.md#run-it) walks through it step by step. In short: import
[`../langflow/flowdesk-flow.json`](../langflow/flowdesk-flow.json), add the computer's A2A key as a Langflow global
variable named `FLOWDESK_A2A_KEY` (type Credential), choose the Agent's model (any provider), and chat in the
Playground.

To build the flow yourself instead: add the **A2A Agent** component with **Agent URL**
`http://<server>:2024/flowdesk/a2a`, **API key** the computer's A2A key (sent in the `x-api-key` header) and
**Timeout** above `FLOWDESK_A2A_WAIT_SECONDS` (600 by default), for example 900. Switch it to **Tool mode**, connect
it to an Agent's **Tools**, and tell the agent in its instructions to show FlowDesk's questions to the person and pass
their answer back word for word.

**How a conversation goes.** Langflow sends one message per turn, without a task id. The server ties each message
to the computer's current A2A task:

* The first message starts a task. The reply comes back when FlowDesk **asks something** (a message that starts
  "FlowDesk on PC asks for approval: ..." with a link to the current screen), when it **finishes** (FlowDesk's
  summary), when it **stops or can't start** (and why, for example "FlowDesk on PC is not connected"), or after
  `FLOWDESK_A2A_WAIT_SECONDS` with "FlowDesk is still working ... Last step: ...".
* While FlowDesk waits, **the next message is the answer**: `yes` approves, other text rejects with that note (or
  answers a question), `stop` ends the task. The reply then begins "Your message was taken as the answer to
  FlowDesk's question ...", so a message meant as a new task is noticed.
* While FlowDesk works, any message checks on it (it does not start a new task), and `stop` stops it.
* **To start a new task while one is unfinished**, begin the message with `new task:`. FlowDesk asks first: "FlowDesk
  on PC is busy with a task: ... Stop that task and start your new one? Reply yes ... or no ...". `yes` stops the
  earlier task and starts the new one; `no` keeps the earlier task (its question is shown again); anything else
  drops the new task and goes to the earlier one. A client that keeps its conversation's id gets the same question
  for a message from another conversation.

**Every reply carries the step log.** After FlowDesk's message, a blocking reply lists what FlowDesk did since the
previous reply on that task, in Markdown: each step's thinking, its actions and a screenshot image, notes, and the
answers sent to FlowDesk. It ends with "Every step, live:" and a link to the task's live page. The shipped flow tells
the agent to show all of it word for word. The data parts of questions, results and "still working" replies also
carry that link as `taskPage`.

**Live pages.** `GET /flowdesk/tasks/{id}` is a timeline of one task: what was asked, every step with its
screenshot, questions, answers and the result, updated every 2 seconds while the task runs.
`GET /flowdesk/computers/{id}/watch` follows whatever task that computer is doing; the admin page's **Watch** button
opens it. Both links are signed with `FLOWDESK_SIGNING_KEY`, each for its own task or computer, and expire after 24
hours. The pages load no outside content and send no referrer.

**Langflow with a live preview.** `GET /flowdesk/computers/{id}/preview` (the admin page's **Langflow + preview**)
shows Langflow, from `FLOWDESK_LANGFLOW_URL`, in a frame on the left and that computer's watch page in a compact view
on the right: the latest screen on top, the steps below, with a bar between them to drag. It uses the watch page's
signed link. Langflow keeps its own sign-in inside the frame, so the browser must see the two as the same site: open
them with the same host name (ports may differ) and the same `http` or `https`.

A blocking call gets a completed task, or a message for every other ending, so the agent can tell the person what
happened instead of reporting a failed tool call. Clients that keep the task id, and streaming clients
(`SendStreamingMessage`), get every step and screenshot link as a status update, and the task's real state. The
endpoint speaks A2A 1.0 (`SendMessage`, `SendStreamingMessage`, `GetTask`, `CancelTask`, `SubscribeToTask`) and the
0.3 method names (`message/send`, `message/stream`, `tasks/get`, ...). A data part in the first message is passed to
FlowDesk as the task's data (`application` names the app, and `maxSteps` the most steps the task may take, 1 to
500).
The result's data part has the outcome, the summary, `stepsTaken`, a link to the task page, and `timing`: where the
task's time went (`model`, `modelTurns`, `acting`, `readingScreen`, `waitingForPeople`, as `hh:mm:ss` durations).

## Web search

`/flowdesk/a2a/search` is a second A2A agent (card at `/flowdesk/a2a/search/.well-known/agent-card.json`): it
searches the web **on the paired computer**, with FlowDesk's own hidden Edge or Chrome there, reads the top pages, and
answers with sources. No search API or key is needed. It uses the same A2A key as the computer's desktop tasks.

In Langflow, add a second **A2A Agent** component with **Agent URL** `http://<server>:2024/flowdesk/a2a/search`, the
same **API key**, and **Timeout** 120 (Langflow's default of 60 can be too short for a slow page), in **Tool mode**,
connected to the Agent's **Tools**. The shipped flow has it already, as `search_the_web`.

* Send the question as text. A data part may add `maxPages` (1 to 5 pages read; 3 by default).
* The reply is one Message: the answer in Markdown, citing [1], [2], with the numbered sources and their links. Its
  data part has `query`, `outcome` (`succeeded`, `nothingFound` or `failed`), `answer`, `sources` (number, title,
  url, snippet, read), `engine`, `durationSeconds`, `fromCache` and `timingSeconds` (where the time went:
  `browser`, `searching`, `reading`, `writing`).
* It runs beside a desktop task without disturbing it, and never asks anything. When a search engine asks to prove
  FlowDesk is a person, FlowDesk tries once more after 3 seconds, then uses the next engine (Bing, DuckDuckGo,
  Wikipedia), and tries that engine last for the next hour. If all turn it away, the answer says so.
* FlowDesk's model writes the answer, on the computer. Without one, the answer lists what was found.
* Tables are read row by row with their column headings, and the top of each page (where today's value usually is)
  is always offered to the model. "Today", "current" and "latest" get the newest value the pages show, with how they
  date it. Each source is marked as read now or the engine's summary only. Answers are reused for an hour, those
  about now for 5 minutes. Bing ranks the sites of the computer's own country first.
* A computer that is offline, or runs a FlowDesk without web search, is answered with a message saying so. A search
  gives up after `FLOWDESK_SEARCH_WAIT_SECONDS` (100 by default; FlowDesk itself stops after 75).
* The computer needs Microsoft Edge, Google Chrome or Chromium installed. Its searches come from its own internet
  connection, so its company's web filter and proxy rules apply.

## Web routines

`/flowdesk/a2a/routines` is a third A2A agent (card at `/flowdesk/a2a/routines/.well-known/agent-card.json`): it does
**work on websites** on the paired computer, in FlowDesk's own hidden Edge or Chrome, such as "open this page, choose
a category, click Search, download every PDF in the list from all its pages". It uses the same A2A key as the
computer's desktop tasks, and is used the same way: say what to do in plain words. See
[How FlowDesk works](../../docs/ARCHITECTURE.md#web-routines).

**Use it from Langflow or Robility Flow.** Add an **A2A Agent** component with **Agent URL**
`http://<server>:2024/flowdesk/a2a/routines`, the computer's **API key**, and a **Timeout** of 900 (as for desktop
tasks). In the playground, ask for example:

> Open https://example.org/documents, select the category as Reports, click Search and download the
> PDF files.

What happens:

1. **The first time** a request is made, FlowDesk **does the work with the model**, in the browser, step by step, and
   downloads the files in that same run. FlowDesk opens the address in the request before the model's first turn,
   and says "still waiting for the model" while a slow model thinks. The server keeps the steps that worked, with the
   request they came from: nothing to save or approve. Each value FlowDesk chose or typed, such as the category,
   becomes an input.
2. **The next times**, the server knows the request by its words (no model call): the same words, with the inputs'
   values free, so *…select the category as Manuals…* reuses the steps learned from *…as Reports…*. Case, spacing and
   punctuation do not matter. FlowDesk **runs the steps without the model** (about a minute for the request above).
   The learned steps are used for the computers of the person who taught them; each saves into its own folder.
3. **The same job in other words.** A request that is not known by its words, on a website FlowDesk has learned
   tasks on (the host of its first web address), is sent with up to 5 of them, the closest in words first. FlowDesk
   asks its model once whether the request is one of those jobs, and with which values ("Checking whether FlowDesk
   has done this before…"). The match counts only when every value it gives is in the request, word for word, and a
   value the learned request said is said again; then the learned steps run, and the request's words are kept with
   the task (`wordings`, at most 20), so the next request in those words is known at once, with no model call. With
   no match, the request is learned as a new one. A FlowDesk older than this is sent no tasks, and learns as before.
4. **If the site changed**: a list whose rows are no longer where the steps say is found again on the page (the list
   with the files and rows asked for, most like the old one), and the steps are updated. If the steps still fail,
   FlowDesk does the request with the model again, and the new steps replace the old ones.

* **A different job is a new request.** Other words for the same job are recognised (3. above); a different job
  on the same site, or a request on another site, is learned once too. Two values side by side (*March 2025*) cannot be told apart, so such a request is only known word for word.

* **Only runs that did the job are kept.** A list that gives nothing fails at its step with the reason ("the list was
  not found on the page", "none of its rows shows Reports"), instead of finishing with 0 files, and the steps of
  a run that collected or downloaded nothing are never kept.
* **The reply says which values the learned steps ran with.**
* **Lists of results.** When a request asks for results rather than files, the reply lists the links (the first 50
  as "- title: link", all of them in the data part's `links`), and FlowDesk saves them as `links.csv` in the
  routine's folder on the computer. The demo page shows them in a table.
* **Progress and Stop.** A streaming client sees each step as a `working` update, and the run ends `completed`,
  `failed` or `canceled`, with the result as the `result` artifact; **CancelTask** stops it. Langflow's component sends
  one blocking call: it gets the answer at the end, with the steps, or after `FLOWDESK_A2A_WAIT_SECONDS` "still
  working" with the latest steps (the next message gets the result). `stop` ends the running routine, and stopping the
  flow (its call closes) stops it on the computer.
* The reply's text is FlowDesk's summary, the folder, the files and the steps; its data part has `runId`, `outcome`
  (`succeeded`, `failed` or `cancelled`), `message`, `folder`, `files` (name, url, status `saved`, `alreadyThere` or
  `failed`, bytes, error), `links`, `log`, `failedStep`, `modelCalls`, `durationSeconds`, `usedRoutine` and
  `usedInputs` (the learned steps that ran, and their values), and `learnedRoutineId` and `learnedRoutineName` (the
  steps kept).
* A request can also come as a data part `{"prompt": "...", "folder": "manuals/2026"}`, or say `folder = manuals/2026`.
* Files go into the computer's folder for web routine downloads (set on the admin page, default
  `Downloads/FlowDesk`), in a folder named after the task or `folder`. A file already there is not fetched again.
  A run stops after 30 minutes on the computer, learning alone after 20; the server waits
  `FLOWDESK_ROUTINE_WAIT_SECONDS` (1860 by default).
* Routines never type passwords and do not open local or private addresses. Pages that need a sign-in, a captcha or
  reading pictures are not for routines: use a desktop task.
* The admin page's **Learned web tasks** list shows each learned request, the values that may change, its steps in
  words and its last run; **Forget** removes it, and the next such request is learned anew. They are kept,
  encrypted, in the database (at most 300 per owner: the least recently used make room). The admin API
  (admin token): `GET /flowdesk/routines`, `DELETE /flowdesk/routines/{id}` and `GET /flowdesk/routines/runs/{runId}`
  (with the steps so far while it runs).
* Routines saved or added by hand with earlier versions are no longer run (they have no request to be known by):
  Forget them. A FlowDesk older than this server learns each request again; one too old for requests in plain words
  (it does not list `webRoutinePrompts`) learns and does each one.

## The list of agents

`GET /flowdesk/agents`, with a computer's A2A key in `x-api-key` (or as a bearer token), says which agents this server
has, how to call them and which settings they take. An application that reads it offers every agent, and those added to
FlowDesk later, with no change of its own:

```json
{"version": 1, "agents": [
  {"id": "web_routine", "name": "Web Routine", "description": "Does work on websites on one paired computer…",
   "path": "/flowdesk/a2a/routines", "model": {"needed": "first run", "images": false}, "timeLimitMinutes": 31,
   "settings": [{"name": "folder", "label": "Folder", "type": "text", "required": false, "help": "…"}]}
]}
```

- `id` never changes, and `path` always starts with `/flowdesk/a2a` on the same server. `version` rises only for a
  change that an application made for the earlier version could misread.
- To run an agent, send an A2A message to its `path`: the request as text, and the settings that were filled in as a
  data part, by `name`. Setting types: `text`, `longText`, `number` (with `minimum` and `maximum`), `boolean` and
  `choice` (with `options`).
- `model.needed` is `every run`, `first run` or `never`; `model.images` says whether the model must read images.
- Wait at least `timeLimitMinutes` for a run.

The data part of every answer has the same fields for every agent, beside the agent's own:

| Field | What it is |
|---|---|
| `agent` | The agent's `id` |
| `status` | `succeeded`, `failed`, `cancelled`, `working` (send another message to check on it) or `needs-input` (show the text to the person and send their answer) |
| `text` | The answer in words |
| `files` | Files saved on the computer: `name`, `status` (`saved`, `alreadyThere`, `failed`), `url`, `bytes`, `title`, `error` |
| `links` | Links found, or a search's sources: `title`, `url` |
| `steps` | What FlowDesk did: `step`, `text` |

The list and the agent cards come from one description of each agent, in `flowdesk_server/agents.py`.

## Demo page

`/flowdesk/demo/` shows FlowDesk on its own, for a demo when Langflow or Robility Flow is not at hand. It is a chat
page served by this server:

1. Open `http://<server>:2024/flowdesk/demo/` and paste the computer's **A2A key** (shown when the computer is added on
   the admin page, or with **New A2A key** there). The page shows the computer's name and whether FlowDesk is connected.
2. Choose what FlowDesk should do:
   * **Do it on the desktop**: type the task. Every step appears as FlowDesk takes it, with what it sees on the
     screen. Its approvals and questions appear on the page (**Approve**, **Do not approve**, or type the answer), and
     **Stop** stops the task. The result shows FlowDesk's summary, the steps it took and the time, with a link to the
     task's live page.
   * **Search the web**: ask a question; the answer comes with its numbered sources.
   * **Run a web routine**: say what to do on which web address, as in Langflow. The steps appear as FlowDesk takes
     them, and **Stop** stops it. The result shows the files saved, already there and failed, the folder, the model
     calls (0 when learned steps did it), and whether the steps were learned or reused.
3. **Watch live** opens the computer's live page; **New chat** clears the page; **Change computer** asks for another
   key.

The page calls this server's own A2A agents (`/flowdesk/a2a`, `/flowdesk/a2a/search`, `/flowdesk/a2a/routines`)
exactly as Langflow does, so what it shows is what an agent gets. The A2A key stays in that browser tab and goes only
to this server; the page needs no admin token. `FLOWDESK_DEMO_PAGE=false` turns it off.

For a demo away from your usual servers, run everything on one laptop: `flowdesk-server` there, FlowDesk paired with
it, and the demo page at the address it prints, under `/flowdesk/demo/`. FlowDesk still needs its model
(`FLOWDESK_LLM_ENDPOINT` in `.env`), so the laptop must reach it.

## Practice tasks: how well does it work with your model?

`flowdesk-practice` has FlowDesk do eight small jobs with made-up data, and shows which came out right. Run it before and
after a change (another model, a new version of FlowDesk) to see whether the change helped.

[The practice guide](../../docs/PRACTICE-GUIDE.md) goes through it step by step, from the update to reading the result.

| Task | What FlowDesk does | How the result is judged |
| --- | --- | --- |
| `spreadsheet` | Builds a small table with formulas | The total it reports |
| `note` | Writes three lines in a text editor and copies them to a page | The text the page received |
| `form` | Fills in a web form with 10 fields | Every value the page received |
| `mail` | Reads the first two mails of a mailbox | The senders and reference numbers it reports |
| `search` | Finds a product in a shop | The price and stock number it reports |
| `article` | Finds three facts in a long article | The facts it reports |
| `popup` | Books a room on a page with a pop-up over it | The booking the page received |
| `two-apps` | Takes a table from a page to a spreadsheet, and its sum back | The sum the page received |

The pages are this server's own. Names and numbers are new in every run, so an answer cannot come from an earlier one, and the
server compares the result itself: no model judges another. FlowDesk does not ask before it saves on these pages, whatever
`FLOWDESK_A2A_REQUIRE_APPROVAL` says, as nothing on them is real; other tasks sent meanwhile still ask.

1. Make sure the computer has a browser, a spreadsheet and a text editor, and can open this server's address (the one it is
   paired with) in its browser. FlowDesk uses its mouse and keyboard during the test, so leave the computer alone meanwhile.
2. In the folder with this server's `.env` (or with `--env-file`), start with one easy task:

   ```bash
   flowdesk-practice --flow <RobilityFlow address>/api/v1/run/<flow id> --tasks popup
   ```

   The flow is Chat Input, FlowDesk Agent and Chat Output. In FlowDesk Agent, set Agent to Desktop Task, Model to "Choose a model",
   and FlowDesk's Model to the model to test. An Agent with FlowDesk Agent as its tool works too. The flow's id is in its address in the browser. The command asks for a RobilityFlow API key, or
   reads it from `FLOWDESK_PRACTICE_FLOW_KEY`; it neither shows nor keeps it.
3. Then all tasks, three times each: the same command with `--times 3` instead of `--tasks popup`.

| Instead of `--flow …` | |
| --- | --- |
| `--by-hand` | Shows each request for you to paste in the Playground, and waits for the result. Needs no API key |
| `--direct` | Sends the tasks straight to the computer, with this server's own model. Asks for the computer's A2A key |

`--spreadsheet` and `--editor` name the applications (`--spreadsheet Numbers --editor TextEdit` on a Mac, for example; Excel and
Notepad without them). `--note "test-model, new version"` is saved with the results. `flowdesk-practice --help` has the rest.

At the end you see a line for each task: how many runs were right, and the usual number of steps, time and tokens. A wrong run
says what was wrong, with a link to its steps and pictures. The results are saved in `practice-results`, and the next test shows them
beside its own. Compare only tests on the same computer. One run says little, as a model does not do the same thing every time: use
`--times 3` or more before you decide.

## Settings

See `.env.example`.

| Variable | What it is |
|---|---|
| `FLOWDESK_ADMIN_TOKEN` | Your password for the admin page and its APIs: a random one of at least 20 characters. Empty turns them off. After 20 wrong tries in a minute, an address has to wait. |
| `FLOWDESK_ADMIN_ADVANCED` | `true` also shows tips about applications and application names on the admin page (and in the RobilityFlow menu: names). Default `false`: computers only. |
| `FLOWDESK_HOST`, `FLOWDESK_PORT` | Where `flowdesk-server` listens. Default: this computer only, port `2024`. |
| `FLOWDESK_PUBLIC_URL` | The server's address **as people and FlowDesk reach it**. Screenshot links and pairing keys use it, so set it to an address the person using Langflow can open, e.g. `http://192.168.1.20:2024`. |
| `FLOWDESK_DEVICE_URL` | Where FlowDesk connects, if different from `FLOWDESK_PUBLIC_URL`. |
| `FLOWDESK_A2A_URL` | The public A2A endpoint URL for the agent card, behind a proxy. By default it comes from the request. |
| `FLOWDESK_A2A_WAIT_SECONDS` | How long a call waits for FlowDesk before answering "still working". Default 600; keep it below the client's timeout. |
| `FLOWDESK_SEARCH_WAIT_SECONDS` | How long a web search may take before the caller is told FlowDesk did not answer. Default 100. |
| `FLOWDESK_DEMO_PAGE` | `false` turns off the demo page (`/flowdesk/demo/`). Default on. |
| `FLOWDESK_ROUTINE_WAIT_SECONDS` | How long a web routine may take before the caller is told FlowDesk did not finish it. Default 1860 (FlowDesk stops a run after 30 minutes). |
| `FLOWDESK_A2A_STOP_WHEN_CALLER_LEAVES` | Stop the task on the computer when the caller hangs up on its call, which is what stopping a flow in Langflow or Robility Flow does. Default on; `false` lets the task carry on. |
| `FLOWDESK_A2A_REQUIRE_APPROVAL` | `false` stops FlowDesk asking before it saves, submits or deletes. Questions about missing values still come. Default on. |
| `FLOWDESK_LLM_PROVIDER`, `FLOWDESK_LLM_MODEL`, `FLOWDESK_LLM_API_KEY`, `FLOWDESK_LLM_ENDPOINT` | The model FlowDesk uses: `openai-compatible` (any OpenAI-compatible server; set the endpoint to its base URL; the key may be empty for a local one), `openai`, `azure-openai` or `anthropic`. |
| `FLOWDESK_MODEL_GATEWAY_URL`, `FLOWDESK_MODEL_GATEWAY_MODEL` | A calling application's model gateway (an OpenAI-compatible address that the computers can reach). An A2A message with a model token in its metadata (`flowdesk.modelToken`) then runs on it with that token, instead of the model above; the token is never stored or logged. Empty: such messages are refused, and messages without a token are unchanged. See [MODEL-GATEWAY.md](../../docs/MODEL-GATEWAY.md). |
| `FLOWDESK_SCREEN_MARKS` | What FlowDesk draws on the screenshots it sends the model: `controls` (numbered boxes on the controls it can read; the default), `grid` (also a coordinate grid where there are none) or `off`. People's screenshots are never marked. |
| `FLOWDESK_WEB_PAGES` | How FlowDesk works on web pages: `controls` (the page's control list, like any other window; the default) or `pixels` (the screenshot and the page's text read by OCR, without the control list). Try `pixels` when pages list their fields badly for your model. |
| `FLOWDESK_MAX_STEPS` | The most steps a task may take, 1 to 500, unless the A2A message's data part says otherwise. Default: FlowDesk's 60. Raise it for long tasks. |
| `FLOWDESK_SIGNING_KEY` | A long random string that signs screenshot links and live-page links. Required with more than one server process. |
| `FLOWDESK_EMBED_ORIGINS` | Addresses of applications that show the FlowDesk menu in a frame, such as RobilityFlow (`http://192.168.1.20:8080`), spaces between them. See [the FlowDesk menu guide](../../docs/ROBILITYFLOW-MENU.md). |
| `FLOWDESK_EMBED_SHARED` | `true` lets every user of the menu see and manage every computer. Default: each user sees only the computers they paired there. |
| `FLOWDESK_LANGFLOW_URL` | Where people open Langflow, for **Langflow + preview**. Default: port 7860 on the host name the admin page was opened with; it may include a path, such as the flow's own page. |
| `FLOWDESK_DATABASE_URL` | The PostgreSQL database: `postgresql://<user>:<password>@host:5432/flowdesk` (`pip install -e ".[postgres]"`). Without it, a SQLite file, `.flowdesk/flowdesk.db`. See [docs/DATABASE.md](../../docs/DATABASE.md). |
| `FLOWDESK_DATA_KEY` | Encrypts stored settings and learned web tasks: a random string of 32 characters or more. Needed with `FLOWDESK_DATABASE_URL`. |
| `FLOWDESK_DEVICE_STORE` | Where earlier versions kept paired computers (default `.flowdesk/devices.json`): their data is moved from that folder, and the SQLite file is there. |
| `FLOWDESK_REDIS_URL` | A `redis://` URL to share connections, task events and screenshots between processes (`pip install -e ".[redis]"`). Without it everything is kept in memory. |

## A FlowDesk menu in another application

RobilityFlow, or any other Langflow-based application, can show FlowDesk's computers (pairing keys, A2A keys, Watch)
under a menu of its own, without its users typing the admin token. Its backend keeps the token and asks
`POST /flowdesk/embed/links` for a one-time link for the signed-in user. The page in the frame swaps that link for a
session that reaches only that user's computers. Step-by-step guide: [docs/ROBILITYFLOW-MENU.md](../../docs/ROBILITYFLOW-MENU.md).
In flows, FlowDesk's own component calls the A2A agents with a computer's A2A key:
[docs/ROBILITYFLOW-COMPONENTS.md](../../docs/ROBILITYFLOW-COMPONENTS.md).

## Good to know

* **Nothing is answered for the person.** FlowDesk's question tells the agent not to answer it, and so do the
  instructions in the shipped flow, but whether the agent obeys is up to its model. Pick a model that follows
  instructions, and keep `FLOWDESK_A2A_REQUIRE_APPROVAL` on.
* **Stopping a flow stops FlowDesk.** Pressing Stop in Langflow or Robility Flow closes the flow's call to this
  server, and the server then stops the task on the computer. While FlowDesk waits for an answer the flow has no
  call open, so reply `stop` instead (or use FlowDesk's Stop on the computer).
* **Tips (and an optional second model).** With `FLOWDESK_ADMIN_ADVANCED=true` the admin page shows tips about
  applications that tasks get as hints; tips FlowDesk learns wait there until you approve them. A second model for
  hard looks (game boards, charts) can still be set through the API, kept in memory like the main one; the page no
  longer offers it, since FlowDesk's one model does the work (it must accept images for desktop tasks). APIs: `GET/PUT/DELETE /flowdesk/llm/vision`,
  `GET/POST /flowdesk/notes`, `PUT/DELETE /flowdesk/notes/{id}`, all with the admin token. Tips are kept in
  the database.
* **One task per computer.** A new request while FlowDesk waits for an answer is told what it is waiting for;
  while it works, a message checks on it. A task the server no longer knows (it restarted mid-task) is stopped on
  the computer, so FlowDesk never keeps working for nobody, and a new task can start.
* **If FlowDesk drops off the network,** it reconnects and carries on, and its questions are re-sent. A task gives
  up after 10 minutes without the computer, and FlowDesk gives up on an unanswered question after 30 minutes.
  `stop` ends a task at once.
* **The person at the computer can always take over:** moving the mouse, or FlowDesk's Stop button, stops the task.
* **Langflow's SSRF protection** blocks private network addresses. If Langflow refuses the server's address, add its
  host to `LANGFLOW_SSRF_ALLOWED_HOSTS` where Langflow runs.

## Tests

```bash
pip install -e ".[test]"
pytest
```

They run on SQLite. To run them on PostgreSQL, set `FLOWDESK_TEST_DATABASE_URL` to a PostgreSQL server's address with a
login that may create databases; each run makes a database of its own and removes it.

They cover the WebSocket route and pairing, the admin page and model settings, the `flowdesk-server` command, the
watchdog, and the A2A endpoint with the official A2A client (blocking, streaming, 0.3, questions, stop, busy and
offline computers). `test_task_log.py` covers the step log in replies, the live task and watch pages, the Langflow
preview page, and their signed links. `test_langflow_flow.py` checks the shipped Langflow flow, and `test_langflow_client.py` runs
Langflow's own A2A Agent component, with the flow's settings, against the server when `lfx` is installed. The Redis
broker is tested against a real `redis-server` when one is installed. In the .NET tests, `LiveServerTests` runs the
real FlowDesk host against a running server when `FLOWDESK_LIVE_URL` and `FLOWDESK_LIVE_TOKEN` are set.
