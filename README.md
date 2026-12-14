# FlowDesk

FlowDesk is a Windows tray app (and, in preview, a Mac menu bar app and a Linux tray app; see [FlowDesk on a Mac](#flowdesk-on-a-mac)
and [FlowDesk on Linux](#flowdesk-on-linux)) that lets an AI agent operate desktop software that has no API, such as a
legacy ERP. The agent runs on a LangGraph server and you talk to it in Agent Chat UI. It does the thinking
and gathers the data. When a job needs the desktop, it sends FlowDesk the instructions and the data, and
FlowDesk works the application the way a person would, using a computer-use agent built on
[Microsoft Agent Framework](https://learn.microsoft.com/agent-framework/), while the chat shows each step.

* **Lives in the system tray.** Click the icon to see what it's doing; otherwise it stays out of the way.
* **No inbound ports.** FlowDesk connects out to the LangGraph server over a WebSocket and reconnects by itself.
* **Works from the chat.** The chat shows FlowDesk's screen and steps live, and asks you there before FlowDesk
  saves anything or when it needs a value.
* **Also from Langflow, over A2A.** Other agents, such as a deep agent in a Langflow playground using the A2A
  Agent component, can send FlowDesk tasks at `/flowdesk/a2a` with a per-computer key, and get FlowDesk's
  questions back to show the person. See [Use it from Langflow](integrations/langgraph/README.md#use-it-from-langflow-or-any-a2a-client).
* **One admin page.** The LangGraph server serves `/flowdesk/`, where you pair computers and enter the model
  FlowDesk uses: any OpenAI-compatible endpoint (OpenAI, OpenRouter, vLLM, Ollama, LM Studio, ...).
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
  asks for a close-up of that part of the screen at full resolution instead of guessing.
  Temporary provider errors (rate limits, overload, dropped connections) are retried.
* **Opens applications by name.** Ask for Excel, Outlook or Notepad and FlowDesk finds them in the PC's Start
  menu: there's nothing to set up per application. For in-house applications people call something else
  ("the ERP"), map that name to the installed application once, on the server's admin page.
* **Stays inside your applications.** Once a task has opened an application, FlowDesk may only click and type
  in that application's windows and its dialogs. Not the taskbar, a browser or a terminal. Command shells
  and system tools are never opened by name.
* **Optional task recordings.** Turn on recordings to keep each task's screenshots and steps on the PC
  for 7 days, for audits and troubleshooting.
* **You stay in control.** Move the mouse and FlowDesk stops at once. There's also a Stop button, and
  cancelling the run in the chat stops FlowDesk too.
* **You can see when FlowDesk is in charge.** While a task runs, a green (or blue) frame goes around the screen
  with a tab at the top saying "FlowDesk is controlling this computer", much like the border a meeting app
  draws when you share your screen. It turns amber when FlowDesk is waiting for an answer in the chat. The
  frame lets clicks through and stays out of FlowDesk's own screenshots. You can turn it off or change its
  colour in Settings.

![The frame FlowDesk draws while it works](docs/images/overlay-working-green.png)

See **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)** for how the pieces fit together, and its section
**[Running FlowDesk safely](docs/ARCHITECTURE.md#running-flowdesk-safely)** before you put it in production: run it
in its own Windows VM or user account with only the ERP.

## Run it

You need three things running: the **LangGraph server** (the agent and FlowDesk's admin page), **Agent Chat
UI** (the chat in your browser) and **FlowDesk** on a Windows PC. The server and the chat can run on the same
Windows PC as FlowDesk, or on another machine FlowDesk can reach.

Prerequisites: Python 3.11+, Node.js 20+ (LangGraph uses it to build the chat card) and, on the Windows
PC, the [.NET 10 SDK](https://dotnet.microsoft.com/download).

### 1. Start the LangGraph server

```bash
cd integrations/langgraph
python -m venv .venv
source .venv/bin/activate              # Windows: .venv\Scripts\activate
pip install -e ".[example,a2a]" "langgraph-cli[inmem]"
cp .env.example .env                   # Windows: copy .env.example .env
```

Edit `.env`:

```ini
# The chat agent's own model, here an OpenAI-compatible server
AGENT_BASE_URL=https://api.openai.com/v1
AGENT_MODEL=gpt-4.1
AGENT_API_KEY=sk-...

# Any long random string: your password for the admin page
FLOWDESK_ADMIN_TOKEN=change-me-to-something-long
```

Then start it:

```bash
langgraph dev               # on Windows: langgraph dev --no-reload
```

On Windows, always add `--no-reload`. Auto-reload makes the server use an event loop that can't start
Node.js, which LangGraph needs to build the chat card, and startup fails with `NotImplementedError`. Without
auto-reload, restart the server yourself after changing Python code.

It serves on <http://localhost:2024>. If that port is taken it picks another and prints it; then set
`FLOWDESK_PUBLIC_URL` in `.env` to that address and restart. To let a PC elsewhere on the network connect,
run `langgraph dev --host 0.0.0.0` and set `FLOWDESK_PUBLIC_URL=http://<this machine's IP>:2024`.

### 2. Enter FlowDesk's model and pair the PC

Open <http://localhost:2024/flowdesk/> and sign in with your `FLOWDESK_ADMIN_TOKEN`.

* **Model FlowDesk uses:** enter the OpenAI-compatible base URL, model and API key, then **Save**. The model
  must accept images and tool calls. `localhost` here means the PC running FlowDesk, because FlowDesk calls
  the model itself. This is kept in the server's memory, so after restarting the server enter it again,
  or put it in `.env` as `FLOWDESK_LLM_PROVIDER=openai-compatible`, `FLOWDESK_LLM_ENDPOINT`, `FLOWDESK_LLM_MODEL` and
  `FLOWDESK_LLM_API_KEY`.
* **Computers:** type a name and click **Create pairing key**. Copy the key; it is shown only once.

### 3. Start FlowDesk on the Windows PC

```powershell
dotnet run --project src\FlowDesk
```

On first run the Settings tab opens. Paste the pairing key and click **Save and connect**: the badge
turns green and the admin page shows the computer as online, with the number of applications FlowDesk found
installed.

**Applications.** FlowDesk opens what is in the PC's Start menu by name ("Excel", "Notepad", "Tally Prime"),
brings its window to the front, and switches to it instead of starting a second copy if it is already
open. Nothing needs setting up per application:

* **A name people use that isn't the installed name** (users say "ERP", the Start menu says "LegacyERP
  Client 7"): on the admin page, click **Names** next to the computer and add `ERP = LegacyERP Client 7`.
  The list beside it shows what FlowDesk found installed; click one to add it.
* **A program that isn't in the Start menu** (a custom or portable `.exe`): on the same **Names** page, give
  its full path on that PC, for example `Billing = C:\Apps\Billing\billing.exe` (`%ProgramFiles%\...` works
  too). FlowDesk opens it only if the program is there; it refuses network paths, arguments, programs in the
  Windows folder, and command shells and system tools. A program on a network share goes in FlowDesk's own
  Settings on that PC instead, for example `Billing = \\server\apps\billing.exe`.
* **To lock a PC down,** tick **Only let FlowDesk open the applications listed here** in FlowDesk's Settings. Names
  and program paths from the admin page then lead nowhere.
* **If an application is already open with a document in it,** FlowDesk leaves that document alone and starts a
  new document, tab or record for the task, unless the task says to use the open one.

Command shells, script hosts and system tools (Command Prompt, PowerShell, Terminal, Registry Editor, Task
Manager…) are never opened by name. Applications that start through a launcher or updater are handled:
FlowDesk follows the window that appears after it starts them.

### 4. Start Agent Chat UI and send a task

```bash
git clone https://github.com/langchain-ai/agent-chat-ui
cd agent-chat-ui
npm install
NEXT_PUBLIC_API_URL=http://localhost:2024 NEXT_PUBLIC_ASSISTANT_ID=agent npm run dev
# Windows PowerShell: $env:NEXT_PUBLIC_API_URL="http://localhost:2024"; $env:NEXT_PUBLIC_ASSISTANT_ID="agent"; npm run dev
```

Open <http://localhost:3000> and ask, for example: *"Open Notepad and type these customers, one per line:
Ada Lovelace, ada@example.com; Alan Turing, alan@example.com. Don't save."* Hands off the mouse while FlowDesk
works. The chat shows a live card with FlowDesk's screen and steps, and asks you before anything is saved.

![FlowDesk's live card in Agent Chat UI](docs/images/langgraph-live-card.png)

To use your own agent instead of the example, see
[`integrations/langgraph/README.md`](integrations/langgraph/README.md): add `FlowDeskMiddleware()` to it
and two lines to `langgraph.json`.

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
* **Screen only, for now.** FlowDesk works from screenshots with the mouse and keyboard. The control list (UI
  Automation on Windows) and the frame around the screen are not on the Mac yet. It does read which control has the
  keyboard focus, and its value, through the Accessibility API (with the Accessibility permission below).
* **Permissions.** On first start macOS asks for **Screen Recording** and **Accessibility** for FlowDesk. Turn both
  on in **System Settings → Privacy & Security**, then quit and reopen FlowDesk. Until then tasks fail with a message
  that says which permission is missing.
* **Settings** are in `~/.config/FlowDesk`; the device token is kept in your login Keychain. **Start FlowDesk when
  I log in to this Mac** adds a launch agent (`~/Library/LaunchAgents/com.flowdesk.agent.plist`). Logs are in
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
* **Screen only, for now.** FlowDesk works from screenshots with the mouse and keyboard. The control list (UI
  Automation on Windows) and the frame around the screen are not on Linux yet.
* **The keyboard focus** is read through AT-SPI, the desktop's accessibility service (`at-spi2-core`, installed with
  every major desktop). FlowDesk turns the desktop's accessibility support on when it starts, as a screen reader does;
  applications that were already open may only describe themselves once restarted. GTK and Qt applications, Firefox,
  Chromium and Electron apps support it. LibreOffice does with its GTK look (the `libreoffice-gtk3` package, which
  GNOME and Xfce installs have); with its plain X11 look it describes nothing, and FlowDesk then works from the screen.
* **Settings** are in `~/.config/FlowDesk` (readable only by you). The device token is kept in the desktop's keyring
  (GNOME Keyring, KWallet) when there is one, else in the settings file. **Start FlowDesk when I log in to this
  desktop** adds `~/.config/autostart/flowdesk.desktop`. Logs are in `~/.local/share/FlowDesk/logs`.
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
`sudo dnf install libXtst libXrandr libXres libsecret` (Fedora).

## Upgrading from Aura

FlowDesk was called Aura. Everything set up under the old name keeps working, so you can upgrade
without pairing computers again:

1. **Update the LangGraph server first.** It still accepts computers on the old address (`/aura/ws`),
   reads `AURA_*` environment variables when the `FLOWDESK_*` one is not set (and logs a warning),
   keeps using `.aura/devices.json` until there is a `.flowdesk/devices.json`, and sends `/aura/` to the
   new admin page `/flowdesk/`. Pairing keys and tokens issued before the rename stay valid.
2. **Then update FlowDesk on each PC.** On first start it moves its settings, including the pairing
   token, from `%AppData%\Aura` to `%AppData%\FlowDesk`, and replaces the old start-at-sign-in entry.
   Uninstall or delete the old Aura app afterwards.
3. **Update your own agent code**: the Python package is now `flowdesk_langgraph` (install name
   `flowdesk-langgraph`), the middleware `FlowDeskMiddleware`, and the CLI `flowdesk-devices`. Rename the
   `AURA_*` variables to `FLOWDESK_*` when convenient.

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
* **Detailed logging** (Settings) writes customer data in full and adds timings for each step, for
  troubleshooting. Secrets are still masked. Turn it off again when you're done.

## Task recordings

Recordings are off by default. Turn on **Settings → Record each task's screenshots and steps on this PC**
and each task gets a folder under `%LocalAppData%\FlowDesk\recordings` with the task (never the API key), a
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

The keyboard focus tests read the focused text field in Mousepad and the current cell in LibreOffice Calc through a
real AT-SPI bus. They need `at-spi2-core` (and `libreoffice-gtk3` for the Calc one) and a D-Bus session:

```bash
DISPLAY=:99 FLOWDESK_X11_TESTS=1 FLOWDESK_ATSPI_TESTS=1 dbus-run-session -- dotnet test
```

`WindowsTextUnchangedTests` compares everything the model reads on Windows with a saved reference, so Mac
and Linux support cannot change it unnoticed. The LangGraph package has its own tests:

```bash
cd integrations/langgraph
pip install -e ".[test,example,a2a]"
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
├── integrations/langgraph/    The server side: Python package for LangGraph (tool, live chat card,
│                              admin page) + an example deep agent
├── build/macos/               Makes FlowDesk.app for a Mac
├── tests/FlowDesk.Agent.Tests/    .NET tests
└── docs/ARCHITECTURE.md
```
