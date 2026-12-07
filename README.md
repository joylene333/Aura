# Aura

Aura is a Windows tray app that lets an AI agent operate desktop software that has no API, such as a
legacy ERP. The agent runs on a LangGraph server and you talk to it in Agent Chat UI. It does the thinking
and gathers the data. When a job needs the desktop, it sends Aura the instructions and the data, and
Aura works the application the way a person would, using a computer-use agent built on
[Microsoft Agent Framework](https://learn.microsoft.com/agent-framework/), while the chat shows each step.

* **Lives in the system tray.** Click the icon to see what it's doing; otherwise it stays out of the way.
* **No inbound ports.** Aura connects out to the LangGraph server over a WebSocket and reconnects by itself.
* **Works from the chat.** The chat shows Aura's screen and steps live, and asks you there before Aura
  saves anything or when it needs a value.
* **One admin page.** The LangGraph server serves `/aura/`, where you pair computers and enter the model
  Aura uses: any OpenAI-compatible endpoint (OpenAI, OpenRouter, vLLM, Ollama, LM Studio, ...).
* **Controls first, the screen last.** Aura reads the active window's controls through Windows UI
  Automation and fills fields, ticks boxes, picks drop-down entries and presses buttons by reference.
  Only where an application doesn't expose a control does it fall back to clicking and typing on the
  screenshot, so small layout changes don't break a task.
* **Plans, then checks its own work.** The agent keeps a short plan it sees at every step. When it says
  it's done, a separate check of the screen must confirm the work is saved, or it goes back to work.
  Temporary provider errors (rate limits, overload, dropped connections) are retried.
* **Opens applications by name.** Ask for Excel, Outlook or Notepad and Aura finds them in the PC's Start
  menu: there's nothing to set up per application. For in-house applications people call something else
  ("the ERP"), map that name to the installed application once, on the server's admin page.
* **Stays inside your applications.** Once a task has opened an application, Aura may only click and type
  in that application's windows and its dialogs. Not the taskbar, a browser or a terminal. Command shells
  and system tools are never opened by name.
* **Optional task recordings.** Turn on recordings to keep each task's screenshots and steps on the PC
  for 7 days, for audits and troubleshooting.
* **You stay in control.** Move the mouse and Aura stops at once. There's also a Stop button, and
  cancelling the run in the chat stops Aura too.
* **You can see when Aura is in charge.** While a task runs, a green (or blue) frame goes around the screen
  with a tab at the top saying "Aura is controlling this computer", much like the border a meeting app
  draws when you share your screen. It turns amber when Aura is waiting for an answer in the chat. The
  frame lets clicks through and stays out of Aura's own screenshots. You can turn it off or change its
  colour in Settings.

![The frame Aura draws while it works](docs/images/overlay-working-green.png)

See **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)** for how the pieces fit together, and its section
**[Running Aura safely](docs/ARCHITECTURE.md#running-aura-safely)** before you put it in production: run it
in its own Windows VM or user account with only the ERP.

## Run it

You need three things running: the **LangGraph server** (the agent and Aura's admin page), **Agent Chat
UI** (the chat in your browser) and **Aura** on a Windows PC. The server and the chat can run on the same
Windows PC as Aura, or on another machine Aura can reach.

Prerequisites: Python 3.11+, Node.js 20+ (LangGraph uses it to build the chat card) and, on the Windows
PC, the [.NET 10 SDK](https://dotnet.microsoft.com/download).

### 1. Start the LangGraph server

```bash
cd integrations/langgraph
python -m venv .venv
source .venv/bin/activate              # Windows: .venv\Scripts\activate
pip install -e ".[example]" "langgraph-cli[inmem]"
cp .env.example .env                   # Windows: copy .env.example .env
```

Edit `.env`:

```ini
# The chat agent's own model, here an OpenAI-compatible server
AGENT_BASE_URL=https://api.openai.com/v1
AGENT_MODEL=gpt-4.1
AGENT_API_KEY=sk-...

# Any long random string: your password for the admin page
AURA_ADMIN_TOKEN=change-me-to-something-long
```

Then start it:

```bash
langgraph dev               # on Windows: langgraph dev --no-reload
```

On Windows, always add `--no-reload`. Auto-reload makes the server use an event loop that can't start
Node.js, which LangGraph needs to build the chat card, and startup fails with `NotImplementedError`. Without
auto-reload, restart the server yourself after changing Python code.

It serves on <http://localhost:2024>. If that port is taken it picks another and prints it; then set
`AURA_PUBLIC_URL` in `.env` to that address and restart. To let a PC elsewhere on the network connect,
run `langgraph dev --host 0.0.0.0` and set `AURA_PUBLIC_URL=http://<this machine's IP>:2024`.

### 2. Enter Aura's model and pair the PC

Open <http://localhost:2024/aura/> and sign in with your `AURA_ADMIN_TOKEN`.

* **Model Aura uses:** enter the OpenAI-compatible base URL, model and API key, then **Save**. The model
  must accept images and tool calls. `localhost` here means the PC running Aura, because Aura calls
  the model itself. This is kept in the server's memory, so after restarting the server enter it again,
  or put it in `.env` as `AURA_LLM_PROVIDER=openai-compatible`, `AURA_LLM_ENDPOINT`, `AURA_LLM_MODEL` and
  `AURA_LLM_API_KEY`.
* **Computers:** type a name and click **Create pairing key**. Copy the key; it is shown only once.

### 3. Start Aura on the Windows PC

```powershell
dotnet run --project src\Aura
```

On first run the Settings tab opens. Paste the pairing key and click **Save and connect**: the badge
turns green and the admin page shows the computer as online, with the number of applications Aura found
installed.

**Applications.** Aura opens what is in the PC's Start menu by name ("Excel", "Notepad", "Tally Prime"),
brings its window to the front, and switches to it instead of starting a second copy if it is already
open. Nothing needs setting up per application:

* **A name people use that isn't the installed name** (users say "ERP", the Start menu says "LegacyERP
  Client 7"): on the admin page, click **Names** next to the computer and add `ERP = LegacyERP Client 7`.
  The list beside it shows what Aura found installed; click one to add it.
* **A program that isn't in the Start menu** (a custom or portable `.exe`): on the same **Names** page, give
  its full path on that PC, for example `Billing = C:\Apps\Billing\billing.exe` (`%ProgramFiles%\...` works
  too). Aura opens it only if the program is there; it refuses network paths, arguments, programs in the
  Windows folder, and command shells and system tools. A program on a network share goes in Aura's own
  Settings on that PC instead, for example `Billing = \\server\apps\billing.exe`.
* **To lock a PC down,** tick **Only let Aura open the applications listed here** in Aura's Settings. Names
  and program paths from the admin page then lead nowhere.
* **If an application is already open with a document in it,** Aura leaves that document alone and starts a
  new document, tab or record for the task, unless the task says to use the open one.

Command shells, script hosts and system tools (Command Prompt, PowerShell, Terminal, Registry Editor, Task
Manager…) are never opened by name. Applications that start through a launcher or updater are handled:
Aura follows the window that appears after it starts them.

### 4. Start Agent Chat UI and send a task

```bash
git clone https://github.com/langchain-ai/agent-chat-ui
cd agent-chat-ui
npm install
NEXT_PUBLIC_API_URL=http://localhost:2024 NEXT_PUBLIC_ASSISTANT_ID=agent npm run dev
# Windows PowerShell: $env:NEXT_PUBLIC_API_URL="http://localhost:2024"; $env:NEXT_PUBLIC_ASSISTANT_ID="agent"; npm run dev
```

Open <http://localhost:3000> and ask, for example: *"Open Notepad and type these customers, one per line:
Ada Lovelace, ada@example.com; Alan Turing, alan@example.com. Don't save."* Hands off the mouse while Aura
works. The chat shows a live card with Aura's screen and steps, and asks you before anything is saved.

![Aura's live card in Agent Chat UI](docs/images/langgraph-live-card.png)

To use your own agent instead of the example, see
[`integrations/langgraph/README.md`](integrations/langgraph/README.md): add `AuraDesktopMiddleware()` to it
and two lines to `langgraph.json`.

## Logs

Aura writes a log to `%LocalAppData%\Aura\logs`, one file per day (`aura-20261207.log`), kept for 14 days.
**Settings → Open log folder** takes you there. It records startup, settings changes, the connection,
every task step by step (each click, key press and question, the model's messages, timings and token
use), the screen frame, and every error with its details, including crashes.

What is left out:

* **API keys and pairing tokens never reach the file.** The exact values in use are masked wherever they
  appear, even inside error messages from other libraries, as is anything shaped like a credential.
* **Customer data is redacted by default.** The text Aura types, answers from the chat, and the task's
  instructions and data appear as their length only, for example `Type [12 characters] at (400, 200)`.
  In the model's own messages and questions, the task's values are removed wherever they appear, along
  with quoted text, email addresses and long numbers. A detail the model reads off the screen and
  repeats in its own words can still show up.
* **Detailed logging** (Settings) writes customer data in full and adds timings for each step, for
  troubleshooting. Secrets are still masked. Turn it off again when you're done.

## Task recordings

Recordings are off by default. Turn on **Settings → Record each task's screenshots and steps on this PC**
and each task gets a folder under `%LocalAppData%\Aura\recordings` with the task (never the API key), a
line per step, the screenshot the model saw at each step, and the result. **Open recordings folder** takes
you there. Recordings older than 7 days are deleted. They show customer data as the screen did and never
leave the PC.

## Building and testing

```bash
dotnet build
dotnet test
```

The tests run on any OS. They cover the agent loop (scripted model, fake screen, fake UI Automation tree),
the control tools and their fallbacks, the window limit, the plan, the completion check, retries,
recordings, logging, coordinate scaling, key parsing, and the WebSocket host against an in-process server.
Only the Windows layer (`src/Aura.Agent/Windows`: input, screen capture, UI Automation, the window limit
and the frame) needs a Windows machine to exercise. The LangGraph package has its own tests:

```bash
cd integrations/langgraph
pip install -e ".[test,example]"
pytest
```

To make a single-file build to install on a PC:

```powershell
dotnet publish src\Aura -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Project layout

```
Aura/
├── src/
│   ├── Aura/                  Avalonia tray app (UI, settings, pairing)
│   ├── Aura.Agent/            Computer-use agent, tools, UI Automation, Windows input, WebSocket host
│   └── Aura.Contracts/        Messages exchanged with the server, pairing key format
├── integrations/langgraph/    The server side: Python package for LangGraph (tool, live chat card,
│                              admin page) + an example deep agent
├── tests/Aura.Agent.Tests/    .NET tests
└── docs/ARCHITECTURE.md
```
