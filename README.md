# FlowDesk

FlowDesk is a Windows tray app (and, in preview, a Mac menu bar app and a Linux tray app; see [FlowDesk on a Mac](#flowdesk-on-a-mac)
and [FlowDesk on Linux](#flowdesk-on-linux)) that lets an AI agent operate desktop software that has no API, such as a
legacy ERP. You talk to an agent (in the test setup, a Langflow agent in its Playground, with any model provider).
It does the thinking and gathers the data. When a job needs the desktop, it sends FlowDesk the instructions and the
data over [A2A](https://a2a-protocol.org) through the FlowDesk server, and FlowDesk works the application the way a
person would, using a computer-use agent built on
[Microsoft Agent Framework](https://learn.microsoft.com/agent-framework/).

* **Lives in the system tray.** Click the icon to see what it's doing; otherwise it stays out of the way.
* **No inbound ports.** FlowDesk connects out to the FlowDesk server over a WebSocket and reconnects by itself.
* **Any agent that speaks A2A.** Agents send FlowDesk tasks at the server's `/flowdesk/a2a` with a per-computer key.
  The repository ships a ready-made Langflow flow ([`integrations/langflow`](integrations/langflow/flowdesk-flow.json))
  whose agent has FlowDesk as a tool, and a FlowDesk component for RobilityFlow and Langflow with sample flows
  ([`integrations/robilityflow`](docs/ROBILITYFLOW-COMPONENTS.md)).
* **Asks the person, never guesses.** Before FlowDesk saves anything, or when it needs a value, its question comes
  back to the chat with a picture of its screen, and the person's answer goes back to FlowDesk.
* **One simple admin page.** The FlowDesk server serves `/flowdesk/`, where you add a computer and get its pairing key
  and A2A key. The model FlowDesk uses is set in the server's `.env`: any OpenAI-compatible endpoint (OpenAI,
  OpenRouter, vLLM, Ollama, LM Studio, ...).
  OpenAI, Azure OpenAI and Anthropic can be set in the server's environment.
* **Controls first, the screen last.** FlowDesk reads the active window's controls through Windows UI
  Automation and fills fields, ticks boxes, picks drop-down entries and presses buttons by reference.
  Only where an application doesn't expose a control does it fall back to clicking and typing on the
  screenshot, so small layout changes don't break a task.
* **Plans, then checks its own work.** The agent keeps a short plan it sees at every step. When it says
  it's done, a separate check of the screen must find every value saved, exactly as given and in the right
  field or cell, or it goes back to work.
* **Careful with spreadsheets.** In Excel, LibreOffice Calc or Numbers it goes to cells by address instead of
  clicking tiny rows, keeps values like `00123` or long ID numbers exactly as given, and enters calculated
  values as formulas so the spreadsheet does the arithmetic. A whole row or block goes in with one step (Tab between
  cells, Enter after each row), and FlowDesk checks after each row that the next one starts in the right cell.
* **Knows where the keyboard is.** After each step FlowDesk asks the system which control has the keyboard focus
  and what it holds (Windows UI Automation, the Mac's Accessibility API, AT-SPI on Linux) and tells the agent, for
  example `cell "B3" (row 3, column 2), value "00123"`. So the agent checks it is in the right cell or field, and
  that a value went in exactly, without reading pixels. It works in any application that supports accessibility;
  password fields are never read.
* **Looks closer when it needs to.** When text, digits or a cell address are too small to read for sure, the agent
  asks for a close-up of that part of the screen at full resolution instead of guessing. To help the model aim,
  FlowDesk numbers the controls it can read on the model's copy of each screenshot, and can draw a coordinate grid
  on screens it can't read (games, drawings, remote desktops). The screenshots you see stay unmarked.
  Temporary provider errors (rate limits, overload, dropped connections) are retried, by FlowDesk alone and
  never behind its back: a slow local model is waited for (up to 10 minutes a call) rather than sent the same
  call again.
* **Web pages by pixels, if your model prefers.** With `FLOWDESK_WEB_PAGES=pixels` in the server's `.env`: on a
  web page FlowDesk then gives the model the screenshot and the page's text (as places to click) instead of the
  page's control list, which is often incomplete on web pages. Other windows keep their control list.
* **Clicks where the model means.** Some models give positions in pixels, others from 0 to 1000. FlowDesk finds out
  which with one small picture before a model's first task: there is nothing to set.
* **Quick at forms, and checks what it typed.** FlowDesk fills the fields of a form in one step, reads each value
  back from the field and retypes one that lost characters, checks the task's data for missing values while it
  starts, and skips its final check once every entry read back right and the save was seen. Each result says where
  the time went (the model, FlowDesk acting, reading the screen, waiting for people).
* **Notices when it's going round in circles.** If an action changes nothing on the screen, FlowDesk won't repeat
  it; after six steps that changed nothing, it asks you in the chat what to do (or stops, when nobody can be asked).
* **Opens applications by name.** Ask for Excel, Outlook or Notepad and FlowDesk finds them in the PC's Start
  menu: there's nothing to set up per application. For in-house applications people call something else
  ("the ERP"), map that name to the installed application once, on the server's admin page (with `FLOWDESK_ADMIN_ADVANCED=true`).
* **Stays inside your applications.** Once a task has opened an application, FlowDesk may only click and type
  in that application's windows and its dialogs. Not the taskbar, a browser or a terminal. Command shells
  and system tools are never opened by name.
* **Optional task recordings.** Turn on recordings to keep each task's screenshots and steps on the PC
  for 7 days, for audits and troubleshooting. Web searches and web routines are recorded too, with a picture of the
  routine's page after each step.
* **You stay in control.** Move the mouse and FlowDesk stops at once. There's also a Stop button, and
  replying `stop` in the chat stops FlowDesk too, within a fraction of a second, even halfway through typing.
* **You can see when FlowDesk is in charge.** While a task runs, a green (or blue) frame goes around the screen
  with a tab at the top saying "FlowDesk is controlling this computer", much like the border a meeting app
  draws when you share your screen. It turns amber when FlowDesk is waiting for an answer from the chat. The
  frame lets clicks through and stays out of FlowDesk's own screenshots. You can turn it off or change its
  colour on the server's admin page (**Computers → Settings**).

![The frame FlowDesk draws while it works](docs/images/overlay-working-green.png)

See **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)** for how the pieces fit together, and its section
**[Running FlowDesk safely](docs/ARCHITECTURE.md#running-flowdesk-safely)** before you put it in production: run it
in its own Windows VM or user account with only the ERP. To make an installer with obfuscated files, see
**[docs/INSTALLER.md](docs/INSTALLER.md)**.

## Run it

You need three things running: the **FlowDesk server** (FlowDesk's admin page and A2A endpoint), **Langflow** (the
agent and the chat in your browser) and **FlowDesk** on the computer it should work on. The server and Langflow can
run on that same computer, or on another machine FlowDesk can reach. Every step works on Windows, macOS and Linux.

Prerequisites: Python 3.11+ for the server, Python 3.10–3.13 for Langflow, and the
[.NET 10 SDK](https://dotnet.microsoft.com/download) to run FlowDesk from source.

### 1. Start the FlowDesk server

```bash
cd integrations/server
python -m venv .venv
source .venv/bin/activate              # Windows: .venv\Scripts\activate
pip install -e .
cp .env.example .env                   # Windows: copy .env.example .env
```

Set `FLOWDESK_ADMIN_TOKEN` in `.env` to any long random string: your password for the admin page. Then:

```bash
flowdesk-server
```

It listens on port 2024 of this computer, and prints the addresses of the admin page and the A2A agent. If that port is taken, run
`flowdesk-server --port 2030` and set `FLOWDESK_PUBLIC_URL=http://<server address>:2030` in `.env`. To let a computer
elsewhere on the network connect, start it with the `--host` that `flowdesk-server --help` names for this, and set
`FLOWDESK_PUBLIC_URL=http://<this machine's IP>:2024`. See [integrations/server](integrations/server/README.md)
for every setting.

### 2. Set FlowDesk's model, add the computer and get its keys

**The model** goes in `.env`: `FLOWDESK_LLM_PROVIDER`, `FLOWDESK_LLM_ENDPOINT`, `FLOWDESK_LLM_MODEL` and
`FLOWDESK_LLM_API_KEY`, then restart the server. Desktop tasks need a model that accepts images (a vision model) and
tool calls; web search and web routines also work with a text-only model. FlowDesk calls the
model itself, so the endpoint must be an address the computer running FlowDesk can reach.

Open the admin page it printed (`/flowdesk/`) and sign in with your `FLOWDESK_ADMIN_TOKEN`. The page shows the model in use
and your computers. Type a name and click **Add computer**: you get two keys, each shown only once.

* The **pairing key** goes into FlowDesk on that PC (next step).
* The **A2A key** goes into RobilityFlow's (or Langflow's) A2A component, with one of the agent URLs shown under it:
  desktop tasks, web search or web routines. It lets an agent send work to that one computer.

Each computer's row has **Watch** (a live page of what FlowDesk does there), **New A2A key** and **Remove**. The
**Learned web tasks** list shows the web requests FlowDesk has learned (step 7), each with **Forget**. Tips about
applications and application names are on the page too when the server runs with `FLOWDESK_ADMIN_ADVANCED=true`.

### 3. Start FlowDesk

```bash
dotnet run --project src/FlowDesk
```

(Or the app you built for a [Mac](#flowdesk-on-a-mac) or [Linux](#flowdesk-on-linux).) On first run it asks for
the pairing key: click **Paste**, then **Connect**. Once the server accepts it, FlowDesk's window opens on **Activity**, and the
admin page shows the computer as online, with the number of applications FlowDesk found installed. FlowDesk asks for a key again
only when the server refuses the one it has, such as after the computer was removed. To use another key before that: **Settings**,
**Change key**; the old one stays until the new one works.

**Set up from the server, not on each computer.** FlowDesk usually runs on a VM or a PC nobody sits at, so the only
thing done there is pairing, once. FlowDesk's window has the pairing, the log and recordings folders,
the Activity tab with **Stop**, and a read-only list of the settings it got. Everything else is on the
server's admin page:

* **Computers → Settings** (top right of the Computers card): allowed applications, recording each task, detailed
  logging, the screen frame and its colour, start at sign-in, and names for applications. **For** picks *All
  computers (defaults)* or one computer. A computer uses the defaults except in a section where you untick **Same
  as all computers** and give it its own. New computers start with the defaults.
* **Folder for web routine downloads**: set when adding a computer, and changed with **Edit** on its row. Empty
  means that computer's `Downloads/FlowDesk`. FlowDesk refuses system, program and start-up folders, hidden
  folders, whole drives and network folders; it then uses `Downloads/FlowDesk` and the row says why.
* FlowDesk gets changes at once, or when it next connects, and keeps the last settings it got, so it works the
  same while the server is away. A computer whose settings were changed in FlowDesk's own window before this
  keeps them: the first time it connects they become its own settings on the admin page.

**Applications.** FlowDesk opens what is in the PC's Start menu by name ("Excel", "Notepad", "Tally Prime"),
brings its window to the front, and switches to it instead of starting a second copy if it is already
open. Nothing needs setting up per application:

* **A name people use that isn't the installed name** (users say "ERP", the Start menu says "LegacyERP
  Client 7"): on the admin page, **Computers → Settings → Names for applications**, add
  `ERP = LegacyERP Client 7`, for all computers or for one. With a computer picked, the list beside it shows what
  FlowDesk found installed there; click one to add it.
* **A program that isn't in the Start menu** (a custom or portable `.exe`): in the same names, give
  its full path on that PC, for example `Billing = C:\Apps\Billing\billing.exe` (`%ProgramFiles%\...` works
  too). FlowDesk opens it only if the program is there; it refuses network paths, arguments, programs in the
  Windows folder, and command shells and system tools. A program on a network share, or one that needs arguments,
  goes in **Allowed applications** instead, for example `Billing = \\server\apps\billing.exe | --fast`.
* **To lock a PC down,** tick **Only let FlowDesk open the applications listed here** under **Allowed applications**.
  Names and program paths then lead nowhere.
* **If an application is already open with a document in it,** FlowDesk leaves that document alone and starts a
  new document, tab or record for the task, unless the task says to use the open one.

Command shells, script hosts and system tools (Command Prompt, PowerShell, Terminal, Registry Editor, Task
Manager…) are never opened by name. Applications that start through a launcher or updater are handled:
FlowDesk follows the window that appears after it starts them.

### 4. Start Langflow and import the FlowDesk flow

In a new terminal, outside the server's folder (Langflow is large, so give it its own environment):

```bash
python -m venv langflow-env
source langflow-env/bin/activate       # Windows: langflow-env\Scripts\activate
pip install langflow                   # or: uv pip install langflow
```

Langflow asks for a sign-in. Give it a user name and a password of your own (not `langflow`) before you start it.
These last for that terminal window only:

```bash
# Windows Command Prompt
set LANGFLOW_SUPERUSER=admin
set LANGFLOW_SUPERUSER_PASSWORD=choose-a-password
# Windows PowerShell
$env:LANGFLOW_SUPERUSER="admin"; $env:LANGFLOW_SUPERUSER_PASSWORD="<your password>"
# Mac / Linux
export LANGFLOW_SUPERUSER=admin LANGFLOW_SUPERUSER_PASSWORD=choose-a-password

langflow run
```

To keep them, put the two lines (`LANGFLOW_SUPERUSER=admin`, `LANGFLOW_SUPERUSER_PASSWORD=...`) in a file such as
`langflow.env` and run `langflow run --env-file langflow.env`. Without them Langflow stops with
"Username and password must be set".

Langflow opens on port 7860, at the address it prints; sign in with that user name and password. Then:

1. **Import the flow.** On Langflow's home page, click the upload icon (↑, "Upload a flow") beside **Projects** in the
   left sidebar and pick [`integrations/langflow/flowdesk-flow.json`](integrations/langflow/flowdesk-flow.json), or drag
   the file onto the list of flows. Then open **FlowDesk agent**.
2. **Add the A2A key.** Open **Settings → Global Variables → Add New**, choose type **Credential**, name it
   `FLOWDESK_A2A_KEY` and paste the key from step 2 as its value. The flow's A2A Agent reads it from there, so the key is never saved in
   the flow.
3. **Pick the agent's model.** Open your picture at the top right, then
   **Settings**, go to **Model Providers**, click **+** next to any provider (OpenAI, Anthropic, Google, Ollama,
   OpenRouter, an OpenAI-compatible server, ...) and enter its API key. Then, in the flow's **Agent** node, choose a
   model under **Language Model**. It must support tool calls. This is the agent's own model; FlowDesk uses the one
   from the admin page.
4. **Set the FlowDesk server's address.** Change **Agent URL** in the **A2A Agent (FlowDesk)** node to
   `http://<server>:<port>/flowdesk/a2a`, and in the **A2A Agent (FlowDesk web search)** node to
   `http://<server>:<port>/flowdesk/a2a/search`.

![The FlowDesk flow in Langflow](docs/images/langflow-flow.png)

### 5. Send a task

Open **Playground** and ask, for example: *"Open Notepad and type these customers, one per line: Ada Lovelace,
ada@example.com; Alan Turing, alan@example.com. Don't save."* Hands off the mouse while FlowDesk works.

When FlowDesk needs a go-ahead before saving, or a value it doesn't have, the agent shows its question with a picture
of FlowDesk's screen. Reply `yes`, say what to do instead, or reply `stop`. When FlowDesk finishes, the agent shows
its summary. A long task answers "FlowDesk is still working" after 10 minutes; any message then checks on it. To
start something else while a task is unfinished, begin with `new task:`; FlowDesk asks before it stops the earlier
task.

| FlowDesk asks before saving | Finished |
|---|---|
| ![FlowDesk's question in the Langflow Playground](docs/images/langflow-question.png) | ![FlowDesk's summary](docs/images/langflow-done.png) |

*Captured from the Langflow Playground with the flow above, talking to `flowdesk-server` and the real FlowDesk host.
The screen and the models were test stand-ins, so the "ERP" is a drawn form.*

**See every step.** Each reply from FlowDesk also lists what it did since its last reply: every step's thinking and
actions with a screenshot, and the answers it was given. The agent shows all of it in the Playground. Each reply
ends with a link to the task's **live page**, a timeline of the whole task that updates itself as FlowDesk works.
On the admin page, **Watch** beside a computer opens a live page that follows whatever task that computer is doing.
Both links work for 24 hours.

| Steps in the Playground | The live page |
|---|---|
| ![FlowDesk's steps and screenshots in the Langflow Playground](docs/images/langflow-steps.png) | ![FlowDesk's live task page](docs/images/flowdesk-task-page.png) |

**Watch the screen next to the chat.** On the admin page (with `FLOWDESK_ADMIN_ADVANCED=true`), **Langflow + preview** beside a computer opens Langflow
with a live preview of that computer on the right: its latest screen, what FlowDesk is doing, and every step below.
Use Langflow there as usual (open the flow, then **Playground**). Drag the bar between them to resize the preview,
or hide it with **›**. The preview follows whatever task the computer is on, so open it before you send the task.

![Langflow's Playground with the live FlowDesk preview beside it](docs/images/langflow-preview.png)

The page opens Langflow at `FLOWDESK_LANGFLOW_URL` (default: port 7860 on the host name
you opened the admin page with). Open the admin page with the same host name as Langflow, or the browser won't keep you signed in
to Langflow inside the page. Langflow and the server must also both be `http` or both `https`.

Good to know:

* **The agent should never answer FlowDesk's questions itself.** The flow's instructions and FlowDesk's question both
  say so, but it is up to the agent's model to obey. Use a model that follows instructions well.
* **Screenshot links** use `FLOWDESK_PUBLIC_URL`, so set it to an address the person using Langflow can open.
* **Langflow refuses private addresses** other than its own computer (its SSRF protection). If Langflow runs in Docker or
  calls the server by a private IP, set `LANGFLOW_SSRF_ALLOWED_HOSTS` to the server's host before `langflow run`.
* **Timeouts.** The flow's A2A Agent waits up to 900 seconds; keep the server's `FLOWDESK_A2A_WAIT_SECONDS` (600)
  below that.
* **Any other A2A client works too:** point it at `http://<server>:2024/flowdesk/a2a` with the computer's A2A key in
  the `x-api-key` header. See [integrations/server](integrations/server/README.md#use-it-from-langflow).

### 6. Search the web

The flow's agent has a second tool, `search_the_web`, that searches the web **on the paired computer**, in a hidden
Edge or Chrome of FlowDesk's own: no search API, no key, nothing to pay for. Ask in the Playground, for example:
*"What is the latest stable version of Python, and when was it released?"* The agent answers from the pages FlowDesk
read, with numbered sources and their links.

* It runs beside a desktop task without disturbing it, and it never asks you anything.
* If a search engine asks to prove FlowDesk is a person, FlowDesk tries once more, then uses the next engine
  (Bing, then DuckDuckGo, then Wikipedia). An engine that did so is tried last for the next hour.
* FlowDesk starts its browser when it connects, so the first search does not wait for it. FlowDesk's log shows
  where each search's time went ("Web search time: …").
* The computer needs Microsoft Edge, Google Chrome or Chromium. FlowDesk uses its own browser profile there, never
  yours, and the searches come from that computer's own internet connection.
* FlowDesk's model writes the answer, from the pages only: if they do not say, the answer says so.
  Without a model, you get the list of results.
* Tables are read row by row, each value with its column's heading, so prices and results keep what they are. For
  "today", "current" or "latest", the answer gives the newest value the pages show and how they date it, and a
  repeated question about now is searched again after 5 minutes (other answers are kept for an hour).
* Bing is asked for the sites of the computer's country (its "Country or region" on Windows, its region on Mac, LANG
  on Linux), also behind a company proxy or VPN that leaves from another country.
* The flow's agent is told to search for anything that can change over time (winners, results, news, prices,
  versions), even when it thinks it knows, and has the **Current Date** tool. Small models otherwise answer such
  questions from memory, out of date, without calling the tool. If you build your own flow, give its agent the
  same instruction.

Any A2A client can use it: `http://<server>:2024/flowdesk/a2a/search`, with the computer's A2A key. See
[integrations/server](integrations/server/README.md#web-search).

### 7. Web routines: website tasks, without a model after the first time

Some web tasks are the same few steps every time: open a page, choose a category, click Search, download every PDF
in the list from all its pages. FlowDesk does them in its own hidden Edge or Chrome on the paired computer, and
remembers how, so the next time it needs **no model call**, on any website.

1. In Langflow or Robility Flow, add an **A2A Agent** component with **Agent URL**
   `http://<server>:2024/flowdesk/a2a/routines`, the computer's A2A key, and a **Timeout** of 900, as for desktop
   tasks.
2. In the playground, say what to do, for example: *Open https://example.org/documents, select the category
   as Reports, click Search and download the PDF files.*
3. The first time, FlowDesk does it with the model and downloads the files. The server keeps the steps that worked,
   with the request they came from. There is nothing to save or approve.
4. The next time the same request is made, on any paired computer, the server knows it by its words and FlowDesk
   runs the steps **without the model**, also with other values (*…select the category as Manuals…*): the values the
   first request named become the parts that may change. If the site has changed, FlowDesk first finds a list that
   moved by itself; if the steps still do not work, it does the request with the model again and keeps the new steps.

* The files go into that computer's **folder for web routine downloads**, set on the admin page's Computers card
  (default `Downloads/FlowDesk`), in a folder named after the task. A file already there is not downloaded again.
* A run that finds nothing fails at its step with the reason ("the list was not found on the page"), and its steps
  are never kept. The admin page's **Learned web tasks** list shows each learned request with its steps in words;
  **Forget** one to have it learned anew.
* The same job in other words (*Go to https://…, pick Manuals as the category and get all the PDFs*) is recognised
  with one short model call against the tasks learned on the same website; the learned steps run, and those words
  are known from then on with no model call. A different job is learned once too.
* A routine is a list of steps from a fixed set (open, fill, choose, click, wait, collect links, download), never
  code. Routines never type passwords, and do not open addresses on the computer's own network. Pages behind a
  sign-in or a captcha are not for routines: use a desktop task.
* A routine can also list results rather than download files (*list the results with their links*): it keeps one
  link a row, the row's title link, and the answer lists them (title and link). They are also saved as `links.csv`
  in the routine's folder on the computer.

See [integrations/server](integrations/server/README.md#web-routines) and
[How FlowDesk works](docs/ARCHITECTURE.md#web-routines). To use web routines from an agent in RobilityFlow, see
[Agent instructions: web routines](docs/WEB-ROUTINE-AGENT.md): the tool settings and instructions to paste.

### Show FlowDesk without Langflow: the demo page

When Langflow or Robility Flow is not at hand (for a demo, say), open `http://<server address>:2024/flowdesk/demo/` and
paste the computer's A2A key. Type a task, ask a question or give it web work: FlowDesk's steps and screenshots
appear live, its approvals and questions are answered on the page, and **Stop** stops it. For a demo on one laptop,
run the FlowDesk server and FlowDesk there and pair FlowDesk with it; FlowDesk still needs to reach
its model. See [integrations/server](integrations/server/README.md#demo-page).

## FlowDesk on a Mac

FlowDesk also runs on macOS 12 or later, in the menu bar. This is a preview: it is built and unit-tested, but
test it on your own Mac with your applications before you rely on it. It works like the Windows version, with
these differences:

* **Applications** are the ones in the Applications folders (`/Applications`, `~/Applications` and the
  system's), by the name Finder shows ("Microsoft Excel", "Numbers"). A name such as "Excel" finds Microsoft Excel,
  as on Windows. Terminals, script tools and system tools (Terminal, iTerm, Script Editor, Automator, Shortcuts,
  Activity Monitor, System Settings, Keychain Access…) are never opened by name. On the admin page, a program
  path for a Mac is an application bundle, for example `Billing = /Applications/Billing.app`.
* **Shortcuts** use Command: the agent is told it is on a Mac and presses Cmd+N, Cmd+S and Cmd+A. With the window
  limit on, only the system's own shortcuts are refused (Spotlight, Cmd+Tab, Mission Control, log out, force
  quit, screenshots), not Command shortcuts in general.
* **Controls.** FlowDesk lists the active window's controls (fields, buttons, check boxes, pop-ups) through the
  Accessibility API, as on Windows, and reads which control has the keyboard focus, with the Accessibility
  permission below. Safari, Firefox, Chromium browsers and Electron apps describe their pages too, so a web form's
  fields are listed with their labels. The frame around the screen is not on the Mac yet.
* **Permissions.** On first start macOS asks for **Screen Recording** and **Accessibility** for FlowDesk. Turn both
  on in **System Settings → Privacy & Security**, then quit and reopen FlowDesk. Until then tasks fail with a message
  that says which permission is missing.
* **Settings** are in `~/.config/FlowDesk`; the device token is kept in your login Keychain. **Start at sign-in**
  (on the admin page, on by default) adds a launch agent (`~/Library/LaunchAgents/com.flowdesk.agent.plist`). Logs are in
  **Settings → Open log folder**.

To build the app from Visual Studio on Windows:

1. Publish `src/FlowDesk` to a folder with target runtime **osx-arm64** (Apple Silicon, M1 and later) or **osx-x64**
   (Intel), deployment mode **Self-contained**, and **Produce single file** off.
2. Copy the publish folder and `build/macos/make-app.sh` to the Mac.
3. On the Mac, in Terminal: `bash make-app.sh /path/to/publish` (or put the script inside the publish folder and
   run `bash make-app.sh` there).

The script wraps the build into `FlowDesk.app` next to the publish folder. It makes the program runnable again
(copying from Windows loses that), clears the quarantine macOS puts on copied files, makes the icon, and signs the
app ad hoc so macOS opens it and remembers its permissions. It needs no .NET on the Mac, only Apple's command line
tools for signing (`xcode-select --install` if it asks). If Terminal reports `$'\r': command not found`, the script
was saved with Windows line endings: run `sed -i '' 's/\r$//' make-app.sh` and try again.

Starting the published `FlowDesk` program directly from Terminal also works for a quick test, but macOS then gives
the Screen Recording and Accessibility permissions to Terminal instead of FlowDesk, it shows in the Dock, and it quits
when the Terminal window closes. Use the app for anything else.

On a Mac with the .NET SDK, `build/macos/package.sh` (or `build/macos/package.sh x64` for an Intel Mac) publishes and
wraps in one step, into `artifacts/macos-arm64/FlowDesk.app`.

Move `FlowDesk.app` to `/Applications` before you grant the permissions, because macOS ties them to the app's
location and signature. To give it to other people, sign it with your Developer ID and notarize it.

For development, `dotnet run --project src/FlowDesk` works too; macOS then asks for the permissions for your
terminal app instead.

## FlowDesk on Linux

FlowDesk also runs on Linux desktops that use an **X11 (Xorg) session**: GNOME, KDE Plasma, Xfce, Cinnamon, MATE and
others. This is a preview: the Linux layer is tested against a real X11 desktop (a virtual screen with a window manager,
LibreOffice and a text editor), but test it on your own machine with your applications before you rely on it. It works
like the Windows version, with these differences:

* **X11 sessions only, for now.** In a Wayland session (the default on recent Ubuntu and Fedora) the desktop does not let
  one program see or control another's windows without screen-sharing prompts, so FlowDesk refuses tasks with a message
  that says what to do: log out, pick the Xorg session at the login screen (on Ubuntu, the gear button, then
  **Ubuntu on Xorg**) and log in again.
* **Applications** are the ones in the applications menu, read from the `.desktop` files the desktop itself uses
  (`/usr/share/applications`, `~/.local/share/applications`, Flatpak and Snap apps included), by the name the menu shows
  ("LibreOffice Calc", "Text Editor"). Terminals, shells, script runners and system tools (Terminal, Konsole, Settings,
  System Monitor, Disks, Software…) are never opened by name, and neither is anything that runs in a terminal. On the
  admin page, a program path for Linux is a program or a `.desktop` file, for example `Billing = /opt/billing/billing`.
* **Shortcuts** use Ctrl, as on Windows. With the window limit on, the desktop's own shortcuts are refused: the Super
  key, Alt+Tab, Alt+F2, Ctrl+Alt combinations (terminal, log out, lock, workspaces).
* **Controls.** FlowDesk lists the active window's controls through AT-SPI, as on Windows, so fields are filled by
  number. Chromium browsers (Chrome, Edge, Brave) and Electron apps describe their pages on Linux only when started
  with `--force-renderer-accessibility`, which FlowDesk adds when it starts one; a browser that was already open
  stays as it was, and FlowDesk works from the screenshot there (close it and let FlowDesk open it, or add the flag
  to its menu entry). Firefox needs nothing. The frame around the screen is not on Linux yet.
* **The keyboard focus** is read through AT-SPI, the desktop's accessibility service (`at-spi2-core`, installed with
  every major desktop). FlowDesk turns the desktop's accessibility support on when it starts, as a screen reader does;
  applications that were already open may only describe themselves once restarted. GTK and Qt applications, Firefox,
  Chromium and Electron apps support it. LibreOffice does with its GTK look (the `libreoffice-gtk3` package, which
  GNOME and Xfce installs have); with its plain X11 look it describes nothing, and FlowDesk then works from the screen.
* **Settings** are in `~/.config/FlowDesk` (readable only by you). The device token is kept in the desktop's keyring
  (GNOME Keyring, KWallet) when there is one, else in the settings file. **Start at sign-in** (on the admin page,
  on by default) adds `~/.config/autostart/flowdesk.desktop`. Logs are in `~/.local/share/FlowDesk/logs`.
* **The tray icon** needs a desktop that shows tray icons (StatusNotifier). KDE, Xfce, Cinnamon and MATE do, and so
  does Ubuntu's GNOME; on other GNOME desktops install the *AppIndicator and KStatusNotifierItem Support* extension.

To build it, from Visual Studio publish `src/FlowDesk` with target runtime **linux-x64** (or **linux-arm64**),
deployment mode **Self-contained**, or from a command line:

```bash
dotnet publish src/FlowDesk -c Release -r linux-x64 --self-contained -o artifacts/linux-x64
```

Copy the folder to the Linux machine and start `./FlowDesk` from the desktop (not over SSH). If copying lost the
program's permissions, run `chmod +x FlowDesk` first. It needs the X11 input and window libraries that desktops
normally have; on a minimal system, `sudo apt install libxtst6 libxrandr2 libxres1 libsecret-1-0` (Debian, Ubuntu) or
`sudo dnf install libXtst libXrandr libXres libsecret` (Fedora). To read text on the screen (games, remote desktops,
apps that list no controls), install Tesseract: `sudo apt install tesseract-ocr` or `sudo dnf install tesseract`.
Windows and macOS read screen text with their own built-in engines; on Windows, the OCR language follows the
languages installed in Windows settings. Windows' engine is called directly from FlowDesk (Windows 10 version 2004 or
later), so it works where group policy blocks PowerShell.

## Upgrading from Aura

FlowDesk was called Aura. Everything set up under the old name keeps working, so you can upgrade
without pairing computers again:

1. **Update the FlowDesk server first.** It still accepts computers on the old address (`/aura/ws`),
   reads `AURA_*` environment variables when the `FLOWDESK_*` one is not set (and logs a warning),
   keeps its data in `.aura` until there is a store in `.flowdesk`, and sends `/aura/` to the
   new admin page `/flowdesk/`. Pairing keys and tokens issued before the rename stay valid.
2. **Then update FlowDesk on each PC.** On first start it moves its settings, including the pairing
   token, from `%AppData%\Aura` to `%AppData%\FlowDesk`, and replaces the old start-at-sign-in entry.
   Uninstall or delete the old Aura app afterwards.
3. **On the server**, the Python package is now `flowdesk_server` (install name `flowdesk-server`), started with
   `flowdesk-server`, and the CLI is `flowdesk-devices`. Rename the `AURA_*` variables to `FLOWDESK_*` when
   convenient.

Logs and recordings start fresh in `%LocalAppData%\FlowDesk`; the old ones stay in `%LocalAppData%\Aura`
until you delete the folder.

## Logs

FlowDesk writes a log to `%LocalAppData%\FlowDesk\logs`, one file per day (`flowdesk-20261207.log`), kept for 14 days.
**Settings → Open log folder** takes you there. It records startup, settings changes, the connection,
every task step by step (each click, key press and question, the model's messages, timings and token
use), the screen frame, and every error with its details, including crashes.

What is left out:

* **API keys and pairing tokens never reach the file.** The exact values in use are masked wherever they
  appear, even inside error messages from other libraries, as is anything shaped like a credential.
* **Customer data is redacted by default.** The text FlowDesk types, answers from the chat, and the task's
  instructions and data appear as their length only, for example `Type [12 characters] at (400, 200)`.
  In the model's own messages and questions, the task's values are removed wherever they appear, along
  with quoted text, email addresses and long numbers. A detail the model reads off the screen and
  repeats in its own words can still show up.
* **Detailed logging** (admin page, **Computers → Settings**) writes customer data in full and adds timings for each step, for
  troubleshooting. Secrets are still masked. Turn it off again when you're done.

## Task recordings

Recordings are off by default. Turn on **Record each task's screenshots and steps on the computer** (admin page,
**Computers → Settings**, for all computers or one) and each task gets a folder under `%LocalAppData%\FlowDesk\recordings` with the task (never the API key), a
line per step, the screenshot the model saw at each step, and the result. Web searches and web routines are recorded
too, in folders named `…-web-search-…` and `…-web-routine-…`: the request (never the API key), a line per step, a
picture of the routine's page in FlowDesk's hidden browser after each step, and the result. **Open recordings
folder** takes you there. Recordings older than 7 days are deleted. They show customer data as the screen and the
pages did and never leave the PC.

## Watching web searches and web routines

Web searches and web routines run in FlowDesk's hidden browser, beside any desktop task. FlowDesk's **Activity** tab
lists them as they run, each line marked with the run's short id (`[3f9a1c2b]`): when it started and what was asked,
each step, "Still waiting for the model (N min)…" while a slow model thinks, and a closing summary with the outcome,
the time, how it was done (with the model, or the learned steps without it), the model calls, and the files and
their folder. **Stop** in the window or the tray menu stops them too. In the log, every line of a run carries
`(web routine 3f9a1c2b)` or `(web search …)`, including how long each model call took.

## Building and testing

```bash
dotnet build
dotnet test
```

The window has tests of its own, which draw it in memory: `FLOWDESK_WINDOW_PICTURES=<folder> dotnet test tests/FlowDesk.App.Tests`
also saves a picture of each of its states, light and dark.

The tests run on any OS. They cover the agent loop (scripted model, fake screen, fake UI Automation tree),
the control tools and their fallbacks, the window limit, the plan, the completion check, retries,
recordings, logging, coordinate scaling, key parsing, and the WebSocket host against an in-process server.
Only the Windows layer (`src/FlowDesk.Agent/Windows`: input, screen capture, UI Automation, the window limit
and the frame) needs a Windows machine to exercise, and the Mac layer (`src/FlowDesk.Agent/MacOS`) a Mac.
The Linux layer (`src/FlowDesk.Agent/Linux`) has tests that drive a real X11 desktop: screen capture, mouse,
typing (including characters the keyboard lacks), the window list, the window limit, opening applications from
the menu, and a whole task in LibreOffice Calc with a scripted model. They move the mouse and type, so they run
only when asked for, ideally on a virtual screen:

```bash
Xvfb :99 -screen 0 1280x800x24 & DISPLAY=:99 openbox &
DISPLAY=:99 FLOWDESK_X11_TESTS=1 dotnet test   # needs mousepad, xterm, wmctrl and LibreOffice Calc
```

Any screen size works (1280x800, 1600x1000 and 1920x1080 are tested): a test that finds a place in screen pixels
converts it to the screenshot pixels the model answers in, as FlowDesk shrinks a screen larger than 1280x800.

The keyboard focus tests read the focused text field in Mousepad and the current cell in LibreOffice Calc through a
real AT-SPI bus. They need `at-spi2-core` (and `libreoffice-gtk3` for the Calc one) and a D-Bus session:

```bash
DISPLAY=:99 FLOWDESK_X11_TESTS=1 FLOWDESK_ATSPI_TESTS=1 dbus-run-session -- dotnet test
```

Web search's browser tests use a real Edge, Chrome or Chromium against local pages built like the search engines'
(captcha page included); real search engines are not reached:

```bash
FLOWDESK_BROWSER_TESTS=1 dotnet test                                                   # the installed Edge or Chrome
FLOWDESK_BROWSER_TESTS=1 FLOWDESK_BROWSER_PATH=/usr/bin/chromium dotnet test           # or a Chromium program
```

The same variables run the web routine tests against a local document library page (categories, pages, a broken
file).

`WindowsTextUnchangedTests` compares everything the model reads on Windows with a saved reference, so Mac
and Linux support cannot change it unnoticed. The server has its own tests, including one that checks the shipped
Langflow flow:

```bash
cd integrations/server
pip install -e ".[test]"
pytest
```

To make a single-file build to install on a PC:

```powershell
dotnet publish src\FlowDesk -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Project layout

```
FlowDesk/
├── src/
│   ├── FlowDesk/                  Avalonia tray app (UI, settings, pairing)
│   ├── FlowDesk.Agent/            Computer-use agent, tools, UI Automation, Windows, Mac and Linux input, WebSocket host
│   └── FlowDesk.Contracts/        Messages exchanged with the server, pairing key format
├── integrations/server/       The FlowDesk server: WebSocket for FlowDesk, A2A endpoint, admin page
├── integrations/langflow/     A Langflow flow whose agent uses FlowDesk as a tool
├── build/macos/               Makes FlowDesk.app for a Mac
├── tests/FlowDesk.Agent.Tests/    .NET tests
└── docs/ARCHITECTURE.md
```
