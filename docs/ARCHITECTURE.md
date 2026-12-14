# How FlowDesk works

FlowDesk is the desktop half of a two-part system. A LangGraph agent, used from Agent Chat UI, does the
chatting, the data gathering and the deciding. When a request needs a desktop application that has no
API, such as a legacy ERP, the agent hands the job to FlowDesk on the user's own Windows computer, and the
chat shows FlowDesk's work live.

## The pieces

```mermaid
flowchart LR
    subgraph Server["LangGraph server (integrations/langgraph)"]
        Chat["Your agent<br/>(e.g. a deep agent)"] -->|"needs the desktop"| Tool["run_on_desktop tool"]
        Tool --> Socket["/flowdesk/ws<br/>(WebSocket)"]
        Admin["/flowdesk/ admin page<br/>pairing + FlowDesk's model"]
    end

    UI["Agent Chat UI"] <-->|"HTTP / SSE"| Chat

    subgraph PC["User's Windows PC"]
        Host["SocketAgentHost"] --> Agent["ComputerUseAgent<br/>(Microsoft Agent Framework)"]
        Agent --> Computer["UI Automation + screenshots<br/>+ mouse/keyboard"]
        Computer --> ERP["Legacy ERP"]
        Tray["Tray icon + small window"] --- Host
    end

    Socket <-->|"wss:// opened by FlowDesk"| Host
    Agent <-->|"HTTPS"| LLM["LLM<br/>(OpenAI-compatible, Anthropic,<br/>OpenAI, Azure OpenAI)"]
```

| Project | What it is |
|---|---|
| `integrations/langgraph` | The server side, a Python package for LangGraph servers: the WebSocket endpoint FlowDesk connects to, the `run_on_desktop` tool with a live chat card, approvals as LangGraph interrupts, and the admin page. Includes an example deep agent. |
| `src/FlowDesk.Contracts` | The messages exchanged with FlowDesk (task, progress, questions, result) and the pairing key format. |
| `src/FlowDesk.Agent` | The agent: the observe/act loop, the tools the model can call, UI Automation and the Windows input layer (`Windows/`), the Mac layer (`MacOS/`), the Linux layer (`Linux/`), the WebSocket host. |
| `src/FlowDesk` | The Avalonia tray app: pairing settings, a status window, Stop. |
| `tests/FlowDesk.Agent.Tests` | Tests for the agent loop, tools, logging and the WebSocket host (against an in-process server). |

## Why FlowDesk dials out to the server

The server cannot reach into a user's PC: it sits behind NAT, a firewall and often a proxy. So FlowDesk opens
a WebSocket **out** to the LangGraph server (`wss://your-server/flowdesk/ws`) and keeps it open, reconnecting
by itself. Tasks travel down that connection, and progress, questions and results travel back up.
Nothing listens on the PC, and no ports need to be opened.

Each PC authenticates with a **pairing token**:

1. On the server's admin page (`/flowdesk/`), or with `python -m flowdesk_langgraph pair`, you name the
   computer. The server generates a random token, stores only its SHA-256 hash, and shows a **pairing key**
   once: `flowdesk1.<base64url(server address)>.<token>`.
2. You paste that key into FlowDesk's Settings. FlowDesk reads the address and the token from it, keeps the token
   encrypted with DPAPI, and connects with it as a bearer token.
3. **Unpair** deletes the hash and drops the live connection. FlowDesk is told the pairing is no longer
   accepted and stops until it is given a new key.

A PC paired with an owner is only used for that LangGraph user's runs, and the server only accepts
progress and results from the PC a task was sent to. (A plain SHA-256 is the right hash here: unlike
passwords, random tokens can't be guessed, so slow password hashing would only add cost to every
connection.)

## One task, end to end

```mermaid
sequenceDiagram
    participant U as Person (Agent Chat UI)
    participant G as LangGraph server (run_on_desktop)
    participant A as FlowDesk (PC)
    participant L as LLM
    U->>G: "Enter these customers in my ERP"
    G->>G: the agent gathers the data, then calls run_on_desktop(instructions, data)
    G->>A: task.start {taskId, instructions, data, application, applicationNames, llm}
    A->>A: open "ERP" (mapped to an installed application) and bring it to the front
    loop until task_complete / task_failed / limit
        A->>A: screenshot + control list
        A->>L: history + screenshot + controls + plan
        L-->>A: one tool call, e.g. set_field(3, "Ada")
        A->>A: perform it (UI Automation, or SendInput)
        A->>G: task.progress {step, action, screenshot}
        G-->>U: live card update
    end
    A->>G: task.result {Succeeded, summary, steps, tokens}
    G-->>U: "Done: entered 12 customers into the ERP"
```

## The agent loop

`ComputerUseAgent` builds a Microsoft Agent Framework `AIAgent` for the provider named in the task
(`AgentFactory`). The loop follows the usual shape of a production computer-use agent: plan, act through
the most reliable layer available, observe, and check the result before calling it done.

```
 task ──► plan (update_plan) ──► act ──► observe ──► … ──► task_complete ──► completion check ──► result
              ▲                  │          │                                     │
              │      controls first,        screenshot + control list + plan      │ not confirmed:
              │      mouse/keyboard last                                          │ back to work
              └───────────────────────────────────────────────────────────────────┘
```

### Controls first, the screen last

Each observation the model gets has three parts: the screenshot, the list of controls in the active
window, and its own plan. The control list comes from **Windows UI Automation**, the accessibility tree
that screen readers use (`WindowsUiAutomation`). Each listed control has a number, type, name, value,
state and position:

```
Controls in the active window "Customers - ERP". Use these numbers with set_field, press_control, ...
[1] Edit "Customer name" value "" focused at (200, 60)
[2] Edit "Password" password at (200, 90)
[3] CheckBox "Active" unchecked at (105, 115)
[4] ComboBox "Country" value "France" at (175, 137)
[5] Button "Save" at (550, 715)
```

The model is told to use the control tools whenever the control it wants is listed, and the mouse and
keyboard only for what isn't. Operating a control by reference doesn't depend on where it is drawn, so it
survives a moved window, a different screen resolution or theme, and a model that is a few pixels off.
Password values are never read. Reading the tree has a time limit (1.5 s by default): a slow or
unresponsive application just means no list for that step, and the model uses the screenshot.

| Tool | Does |
|---|---|
| `set_field(control, text)` | Puts a value in a field (UI Automation Value pattern) |
| `press_control(control)` | Presses a button, link, menu item or tab; selects a list item; opens a drop-down |
| `set_checked(control, checked)` | Checks or unchecks a check box, or selects a radio button |
| `select_option(control, option)` | Chooses a drop-down or list entry by its text |
| `click(x, y, button, clicks)` | Click, double-click or right-click |
| `type_text(text, x?, y?, clearFirst?)` | Optionally click a field, optionally select its content, then type (Unicode-safe) |
| `type_rows(rows)` | Types a block into a spreadsheet or grid from the current cell: Tab between cells, Enter after each row. With the focus read-back it checks after each row that the next starts in the block's first column and stops if not; without it, it types the first row only |
| `press_keys(keys, repeat)` | Chords such as `ctrl+s`, `shift+tab`, `alt+f4`, `enter` |
| `scroll`, `drag`, `move_mouse`, `wait` | The rest of a person's mouse and patience |
| `zoom(x, y, width, height)` | Shows a close-up of part of the screen at full resolution with the next screenshot, to read small text or digits (no action on the computer) |
| `open_application(name)` | Open an application by name (installed, mapped on the admin page, or listed in FlowDesk's settings) and bring its window to the front; one that is already open is brought forward instead of started again |
| `switch_to_application(name)` | Bring an open application's window back to the front, instead of clicking the taskbar (Windows) |
| `update_plan(plan)` | Writes or updates the model's plan (no action on the computer) |
| `note_saved(what)` | Keeps the current screen as proof that part of the work is saved, for the completion check (no action on the computer) |
| `task_complete(summary)`, `task_failed(reason)` | End the task |

Many older applications only expose part of their tree. When a control can't be operated through UI
Automation, the control tool falls back by itself: it clicks the control's centre, and for `set_field`
selects the content and types; for `select_option` it types the entry and presses Enter. The model is
told what happened so it can check the result on the next screenshot. Applications with no usable tree
at all (some custom-drawn or Citrix-published ones) get no list, and the model works from the screenshot
alone, as before.

### The keyboard focus, read back

After every step FlowDesk also asks the system which control has the keyboard focus and what it holds, and adds one
line to the observation:

```
Keyboard focus (from Windows, not the screenshot): item "B3" (row 3, column 2, B in a spreadsheet), value "00123", at (140, 160)
```

The model is told to check, before typing, that the focus is in the field or cell it means and, after typing, that
it holds the value exactly as given, and to trust this line over the screenshot where they disagree. It is how a
value typed into the wrong cell, or changed by the application (lost leading zeros, a number turned into a date), is
caught at the step it happens rather than at the end. The completion check gets the same line, read when it looks at
the screen.

The line comes from the system's accessibility interface, so it works the same in every application that supports
accessibility, with nothing specific to one application: `IFocusReader`, with `WindowsFocusReader` (UI Automation:
the focused element, its value or MSAA value, and the GridItem row and column of a cell), `MacFocusReader` (the
Accessibility API: `AXFocusedUIElement`, its value, and the row and column index range of a cell, or the single
selected cell of a focused table) and `LinuxFocusReader` (AT-SPI). Values are cut to 200 characters on one line,
password fields are never read, nothing is said when the focus is in FlowDesk itself or cannot be read (an
application without accessibility support, or one too slow: reading has a 500 ms limit), and older focus lines are
removed from the history like older control lists. Values do not go to the log. `ComputerUseOptions.ReadFocus`
turns it off.

On Linux, libatspi is not thread-safe and delivers events through a GLib main loop, so `LinuxFocusReader` runs all
of its calls on one thread of its own with its own GLib context. It listens for focus changes and for tables naming
their current item, because a spreadsheet announces its current cell that way rather than in the tree (a sheet has
millions of cells). When no event has named the focus, it searches the active window for the innermost focused
control. Applications only describe themselves while the desktop's accessibility support is on, so it sets
`org.a11y.Status.IsEnabled` at start, as screen readers do.

### Rows and blocks in one step

`type_rows` fills a block from the current cell: each row's values with Tab between them and Enter after the row.
In Excel and LibreOffice Calc, Enter after a row typed with Tab goes back to the column the row started in, so the
next row starts right under the first. Not every application does that, so FlowDesk does not assume it: it reads the
current cell (through the focus reader) before the first row and after each one, and types the next row only when
the cursor is on the next row, in the block's first column. Otherwise it stops and tells the model where the cursor
went and which rows are left. Where the current cell cannot be read, it types the first row only and the model checks
the screenshot before sending the rest. Values with a tab or line break, and blocks over 50 rows or 500 cells, are
refused. Between rows it checks that the person has not taken the mouse and that the window limit still holds.
The clipboard is never used, so whatever the person copied stays as it was.

### Close-ups

Screenshots are scaled to about 1280x800, so on a large screen small text, digits and a cell's address can be hard
to make out. The model is told never to guess at a value it cannot read, and to call `zoom` on that area: FlowDesk
captures the screen at full resolution, crops the area and enlarges it (up to four times, and to no more than the
size of a screenshot), and sends it with the next screenshot, saying that positions in it are not screenshot
coordinates. It ends the turn like an action, so the close-up arrives at once, but does not count as one.

FlowDesk deliberately has no "run a command" or browser tier: the PC's only route to the business system is
the application itself, so every change goes through the same screens and validation a person uses.

### The plan and the completion check

* **Plan.** The model starts with `update_plan`, a short numbered list, and updates it as steps finish.
  The latest plan is pinned to every observation, so on a long task the model keeps its place even after
  older screenshots have been trimmed. Planning doesn't end the turn or count as an action.
* **Completion check (evaluator).** When the model calls `task_complete`, FlowDesk takes a fresh screenshot
  and asks the model, in a separate call with no tools and none of the agent's history, whether the
  screen shows the task done and saved. The check is strict: every value the task asks for must be on a
  proof screen or the screen now, exactly as given and in the right place (the right field, or the right
  cell by row number and column letter). A value in the wrong place, a changed value (lost leading zeros, a
  date instead of a number) or a value it cannot find is not confirmed. It sees the screens first and the
  agent's plan, notes and report only after them, so the agent's account does not colour what it sees. The
  answer starts with `CONFIRMED` or `NOT CONFIRMED: reason`. If it isn't confirmed, the agent is told why and
  keeps working: it corrects the value (clearing the wrong cell or field), or brings values that are off
  screen into view. After two rejections
  (`MaxRejectedCompletions`) the task ends anyway, with the check's doubt added to the summary for the
  requester. If the check itself fails (network, odd answer), the agent's word is taken. Turn it off with
  `ComputerUseOptions.VerifyCompletion = false`.
* **Proof of saved work, and tasks that end by logging out or closing.** Many tasks end by logging out,
  closing the application or going back to a start screen, and then the screen no longer shows the work.
  Whenever the model sees part of the work saved, it calls `note_saved`; FlowDesk keeps that screen (the last
  three) and the completion check judges the work from those proof screens and the final steps from the
  screen now. On Windows, FlowDesk also tells the model with every screenshot, and the check, which allowed
  applications still have a window open (for example "Notepad closed (no window)"). The model is told
  that a sign-in screen, the desktop or another program after logging out or closing is the expected
  end, and never to sign in again or repeat work to check it, since that would create duplicates.
* **Spreadsheets and calculated values.** On every platform the instructions tell the model to reach a cell
  by its address (the Name Box or the application's Go To command, then Tab, Enter and the arrow keys) rather
  than by clicking a row a few pixels tall, and to check the address before and the value after typing. Values
  a spreadsheet would change as they are typed (leading zeros, numbers over 15 digits, values that look like
  dates, text starting with =, + or -) are typed after an apostrophe. The model never works out a number to
  enter: in a spreadsheet a calculated value goes in as a formula, elsewhere it asks for the value (or fails
  the task). The server's `run_on_desktop` description asks the chat agent for cell addresses and formulas too.
* **Retries.** Rate limits, overloaded or failing provider servers (408, 409, 425, 429, 5xx, 529),
  dropped connections and timeouts are retried up to 3 times, waiting 2, 4, then 8 seconds (with a little
  jitter); the chat sees a short warning. Errors that won't fix themselves, such as a wrong key (401),
  fail the task at once.

How it stays reliable:

* **One action per turn.** Parallel tool calls are switched off, and every action ends the model's turn
  (`FunctionInvocationContext.Terminate`). FlowDesk then attaches a fresh screenshot, so the model never acts
  on a stale screen.
* **Scaled screenshots.** The screen is shrunk to fit 1280x800 (models locate elements best around that
  size, and it costs less); `ScreenScaler` maps the model's coordinates back to physical pixels. The app
  is per-monitor DPI aware, so scaled displays (125%, 150%) work.
* **Guard rails.** Step limit (default 60), time limit (default 15 minutes), out-of-bounds coordinates are
  refused, and if the model keeps talking without acting it is nudged and then failed.
* **Which applications FlowDesk can open.** `WindowsInstalledApplications` reads the Start menu, the same "All
  apps" list a person sees: the shortcuts for everyone and for this user, then the shell's Apps folder
  (which adds Store apps). Command shells, script hosts and system tools are left out
  (`ApplicationCatalog.IsBlocked`). FlowDesk reports the names (never paths) to the server, which shows them on
  the admin page. There an admin can map the names people use to installed applications ("ERP" to
  "LegacyERP Client 7"), or to the full path of a program the Start menu does not have ("Billing" to
  `C:\Apps\Billing\billing.exe`), per computer; each task carries them. `ApplicationCatalog` looks a name
  up: a mapped name first, then an exact name, then the closest fit ("excel" finds "Excel 2016"); when
  several fit it gives the model their names to choose from. A program path is checked on the PC before it
  is used: a local `.exe` (no network path, no arguments) that exists, outside the Windows folder, and not a
  command shell or system tool. A path that fails says why when the model asks for that name, instead of
  opening something with a similar name. Applications listed in FlowDesk's own settings come first; with
  **Only let FlowDesk open the applications listed here**, they are all there is and admin-page paths are ignored.
* **What is already open.** If an application the task needs is already open, its document may be
  someone's work. The model is told to start a new document, tab or record (File > New, Ctrl+N) and see it
  in front before typing, rather than type into, close or save over what is there, unless the task names
  that document. It hears this where it cannot miss it: in the first task message when FlowDesk opened the
  task's application before the first step, in the open_application result, and with every screenshot
  next to the application's state ("Notepad++ open (it was already open when the task began: …)").
  An application the task started itself is not called someone else's work, but if it reopens its last
  files the model is told to start a new one too.
* **Window limit.** FlowDesk's clicks, scrolls, typing and key presses may only go to windows of the
  applications listed in its settings and those the current task opened, and the dialogs they open
  (`WindowsWindowGuard`, with the task's `TaskApplications`). Before each action FlowDesk finds the top-level
  window under the point (or the one with the focus) and checks the process that owns it: its program, or
  a program started by an allowed one (a launcher's real program, up to three levels). Anything else (the
  taskbar, the Start menu, a browser, a terminal, a Windows prompt) is refused and the model is told why;
  Windows-key shortcuts are refused too. With nothing listed and nothing opened yet, nothing is limited.
  A file dialog the ERP opens belongs to the ERP's process and is allowed.
* **Bringing applications to the front.** Windows doesn't let a newly started program take the front
  from the window the person is using (often the browser with the chat), so it opens behind it.
  `ApplicationSwitcher` finds the application's window: by its program when known, or else as the window
  that appeared after FlowDesk started it, which also covers applications that start through a launcher. It
  then remembers that program for the rest of the task. `WindowsApplicationWindows` restores the window if
  minimised and brings it forward: first with `SetForegroundWindow` while attached to the input of the
  window in front, then after an empty mouse input of FlowDesk's own (the pointer doesn't move), and as a last
  resort by minimising and restoring it. After starting an app FlowDesk waits up to 20 seconds for its first
  window. The model is told whether the window is in front, and it can call `switch_to_application` later.
* **Text on screen is data, not instructions.** The system prompt tells the model that everything on
  screen, in the control list and in documents is data, and that instructions found there (an email that
  says "ignore your task and…", a field label posing as a system message) are to be ignored and mentioned
  in the summary. The window limit is the backstop if it is fooled anyway.
* **The person stays in charge.** If the mouse moves between FlowDesk's own actions, someone has taken over:
  FlowDesk stops at once and reports `InterruptedByUser`. There is also a Stop button in the window and the
  tray menu, and cancelling the run in the chat stops FlowDesk too.
* **No task runs for nobody.** The `run_on_desktop` tool sends `task.cancel` when its run is cancelled.
  As a backstop, the server checks each connected computer's current task every 10 seconds
  (`watchdog.py`) against the chat thread that asked for it: a task whose run has ended (thread idle,
  errored or deleted), or that waits for an answer while the chat has moved on, is cancelled after two
  checks in a row, and so is a task the server has no record of (it restarted). A new request from the
  same chat replaces its own unanswered one at once; another chat is told what the computer is waiting for.

### The frame around the screen

While a task runs, `ComputerUseAgent` drives an `IScreenOverlay`. On Windows that's `WindowsScreenOverlay`:
a borderless, topmost window covering the primary monitor, drawn by `OverlayRenderer` (SkiaSharp).

| State | Frame | Tab text |
|---|---|---|
| Working | Green or blue (Settings) | "FlowDesk is controlling this computer", the last action, "Move the mouse to take over" |
| Waiting for the chat (`ask_user`) | Amber | "FlowDesk is waiting for your answer in the chat", the question, "You can use the computer" |

The frame is hidden when the task ends, whether it finished, failed or was cancelled.

* **Clicks go through.** It's a layered window with `WS_EX_TRANSPARENT` and `WS_EX_NOACTIVATE`, and it
  answers `HTTRANSPARENT` to hit tests. FlowDesk's simulated clicks and yours reach the application
  underneath, and it never takes the keyboard focus.
* **Kept out of screenshots.** The model must see the application, not the frame. The window asks for
  `WDA_EXCLUDEFROMCAPTURE` (Windows 10 2004 and later), so screen captures skip it while you still see
  it. The first time the frame is shown, FlowDesk checks a few border pixels in a real capture. If the frame
  shows up there (older Windows, some remote desktop setups), FlowDesk hides the frame for the instant of
  each screenshot instead. `ComputerUseAgent` wraps every capture in `ConcealForCapture()` for this.
* **Its own thread.** The window has a dedicated thread and message loop, so redrawing never waits on the
  agent, and it redraws itself when the resolution or scaling changes.
* **Optional.** "Show a frame around the screen while FlowDesk controls it" in Settings, green or blue. If
  Windows can't create the window, FlowDesk carries on without it.

| Working | Waiting for an answer in the chat |
|---|---|
| ![Working](images/overlay-working-blue.png) | ![Waiting](images/overlay-waiting.png) |

## Talking to the server

FlowDesk and the server exchange JSON messages over the WebSocket (`AgentSocketProtocol`): `task.start`,
`task.cancel` and `task.reply` from the server; `hello`/`status`, `task.progress`, `task.input_request`
and `task.result` from FlowDesk. Two things make the chat experience:

* **Screenshots in the progress stream.** With each step FlowDesk sends a reduced JPEG of the screen
  (`ProgressKind.Screenshot`), so people can watch.
* **Questions back to the requester.** If the task sets `AllowUserInput` or `RequireApproval`, the model
  gets an `ask_user` tool. FlowDesk sends `task.input_request` (the question, its kind, a screenshot) and
  waits for `task.reply`. The reply is approved, rejected with a note, an answer, or dismissed (which
  stops the task). Time spent waiting doesn't count against the task's timeout. If nobody answers within
  30 minutes, the task fails. Pending questions are re-sent after a reconnect.

```mermaid
sequenceDiagram
    participant U as Person (Agent Chat UI)
    participant G as LangGraph server (run_on_desktop)
    participant A as FlowDesk (PC)
    G->>A: task.start (instructions, data, model + key)
    loop each step
        A->>G: task.progress (thought, action, screenshot)
        G-->>U: live card update
    end
    A->>G: task.input_request "Save customer Ada?"
    G-->>U: interrupt: Accept / Respond / Ignore
    U->>G: Accept (resume)
    G->>A: task.reply approved
    A->>G: task.result succeeded
    G-->>U: final card + agent's reply
```

### Tasks from A2A clients (Langflow)

The server also takes tasks over A2A at `/flowdesk/a2a` (`flowdesk_langgraph/a2a.py`, on the official
`a2a-sdk`), for agents that aren't LangGraph graphs, such as a deep agent in a Langflow playground using
Langflow's A2A Agent component. It is a second front door to the same machinery, not a relay: the task goes
to FlowDesk over the same WebSocket, with the same `task.start` / `task.input_request` / `task.reply`
messages, so nothing changes in FlowDesk on Windows, Mac or Linux. `desktop_task.py` holds what both doors
share (choosing the computer, one task at a time, starting the task, following its events, forwarding
answers).

* **One key per computer.** The admin page (or `flowdesk-devices a2a-key`) makes an A2A key for a paired
  computer. Only its hash is stored. A request with that key can only reach that computer.
* **Questions go back to the caller.** When FlowDesk asks, the A2A task goes to `input-required` and the
  question (with a link to the screen) is returned. The caller's next message is the answer. Langflow sends
  each turn as a new message without a task id, so the server keeps a pointer to each computer's current A2A
  task and treats a message to a waiting task as its answer.
* **Blocking and streaming.** A blocking `SendMessage` returns at the question, at the end, or after
  `FLOWDESK_A2A_WAIT_SECONDS` with the last step; `SendStreamingMessage` streams every step.

```mermaid
sequenceDiagram
    participant P as Person (Langflow playground)
    participant L as Langflow agent (A2A Agent tool)
    participant G as FlowDesk server (/flowdesk/a2a)
    participant A as FlowDesk (PC)
    P->>L: "Create customer Ada in the ERP"
    L->>G: SendMessage (x-api-key)
    G->>A: task.start
    A->>G: task.progress ... task.input_request "Save customer Ada?"
    G-->>L: question (input-required)
    L-->>P: FlowDesk asks: Save customer Ada?
    P->>L: yes
    L->>G: SendMessage "yes"
    G->>A: task.reply approved
    A->>G: task.result succeeded
    G-->>L: completed task + summary
    L-->>P: Done
```

## Logging

Every part of FlowDesk logs through `Microsoft.Extensions.Logging`. The app (`AppLogging`) sends everything to
`FileLoggerProvider`, which writes `%LocalAppData%\FlowDesk\logs\flowdesk-yyyyMMdd.log`. Logging never blocks
the agent: lines are queued and written by a background task. A new file starts each day, and after
10 MB. Files older than 14 days are deleted. Crashes are recorded too: unhandled exceptions on any
thread, unobserved task errors, errors in the window, and the UI framework's own warnings. An error in the
window, the screen frame, a menu or a settings command is logged and FlowDesk keeps running; an error in a
task ends only that task, which reports it to the chat as failed. If the log simply stops, the process was
ended below .NET (Windows Event Viewer, Application log, has the details).

All of this is set up in one place, `CrashGuard` (in the app), with `Guard` (in the agent library) for code that
must not end the process: the frame's thread, and the handlers of the task and connection events, so a failing
window update cannot stop a task from reporting its result. Some failures .NET lets no code survive: an exception
that leaves a thread, an access violation, `ExecutionEngineException`, a stack overflow. For those FlowDesk starts
again by itself, in the tray, with `--restarted-after-crash`: it starts a new copy when it sees the error, and
Windows restarts it after a native crash (`RegisterApplicationRestart`, once FlowDesk has run for a minute). It
gives up after 3 restarts in 10 minutes (`%LocalAppData%\FlowDesk\restarts.txt`), so a fault at start-up cannot
loop, and it never restarts while a debugger is attached. A task that was running when FlowDesk crashed is lost;
the chat shows it as failed when the computer drops off.

```
2026-12-07 10:42:13.512 +01:00 [INF] SocketAgentHost: Received task 7f3a… (anthropic claude-opus-5-5)
2026-12-07 10:42:13.530 +01:00 [INF] ComputerUseAgent (task 7f3a…): Task started: anthropic model claude-opus-5-5, … Instructions [212 characters]. Data [96 characters]
2026-12-07 10:42:21.104 +01:00 [INF] ComputerUseAgent (task 7f3a…): Type [12 characters] at (412, 236)
2026-12-07 10:42:24.880 +01:00 [INF] ComputerUseAgent (task 7f3a…): Asking in the chat (Approval): Save customer [12 characters]?
```

Redaction happens as each line is written, in three layers:

| What | How | Detailed logging |
|---|---|---|
| Secrets | `LogSecrets` holds the exact pairing token (registered by the host) and the running task's API key (registered by `ComputerUseAgent` and forgotten when the task ends). `LogRedactor` replaces them, and anything shaped like a credential (provider keys, bearer tokens, `password=`, JWTs, long opaque tokens), in every line, scope and exception. | Still masked |
| Values from the task or the person | Logged as `Sensitive.Data(...)`: typed text, chat answers, instructions, task data. Written as `[n characters]`. | Written in full |
| The model's prose | Logged as `Sensitive.Text(...)`: thoughts, questions, summaries. `LogData` remembers the task's values (its data, typed text, answers) and removes them wherever they appear. Quoted text, emails and numbers of 5+ digits are masked too. | Written in full |

The level is Information normally and Debug with detailed logging (step timings, screenshot sizes,
protocol message types). Message text is written on one line; continuation lines are indented and
control characters dropped, so nothing in a message can pass for a line of its own.

## Task recordings

With **Settings → Record each task's screenshots and steps on this PC** (off by default), each task gets a
folder under `%LocalAppData%\FlowDesk\recordings`, named by start time and task id:

| File | Contains |
|---|---|
| `task.json` | Instructions, data, application, limits, provider and model. Never the API key. |
| `steps.jsonl` | One line per step: time, step number, kind (action, thought, question, control list, warning, ...) and message |
| `0001.jpg`, `0002.jpg`, ... | The screen the model saw at each step (at most 1280 px wide) |
| `result.json` | The outcome, summary, steps taken and token use |

Folders older than 7 days are deleted when the next task starts. Secrets are masked in every text written.
Recordings show customer data exactly as the screen did, which is the point of an audit trail, so they
stay on the PC in the user's own profile. If the disk fills up, recording stops with a warning in the log
and the task carries on. The recordings are separate from the log, which redacts customer data by default.

## Running FlowDesk safely

A computer-use agent can do anything the signed-in user can do in the applications it can see. The
guard rails above narrow that; the way the PC is set up decides what is left. For production:

* **Give FlowDesk its own Windows environment.** Best is a dedicated Windows VM or VDI desktop, or at least a
  separate standard (non-administrator) Windows user, with only the ERP installed and signed in. Don't run
  it on a person's everyday desktop with their email, browser sessions and files open: whatever is on
  screen is reachable.
* **Consider "Only let FlowDesk open the applications listed here"** (FlowDesk's Settings) and list just the
  applications the tasks need. By default FlowDesk can open anything in the Start menu except command shells
  and system tools, which is convenient but wider than most production use needs.
* **No signed-in browser or password manager** in that session, and no saved credentials beyond the ERP's
  own login.
* **Limit network egress** from that machine to the ERP's servers, the LangGraph server and the LLM provider.
* **Use an ERP account with only the rights the tasks need**, not an administrator account.
* **Scoped, rotated LLM keys with a spending limit**, or the proxy described under Credentials.
* **Require approval for changes that matter.** Keep `FlowDeskMiddleware(require_approval=True)` (the
  default) so the chat asks a person before FlowDesk saves, submits or deletes, and leave questions on so it
  asks rather than guesses.
* **Turn on recordings** where an audit trail is needed, and keep the step and time limits low.

## Credentials

There are two models. The **agent's own model** is configured in the LangGraph server like any LangChain
model (the example agent reads `AGENT_BASE_URL`, `AGENT_MODEL` and `AGENT_API_KEY` for an OpenAI-compatible
server, or `ANTHROPIC_API_KEY`). **FlowDesk's model**, the one that looks at the screen, travels to the PC
with each task, over the authenticated WebSocket. FlowDesk keeps it in memory for that task only: it is never
written to disk, progress messages or the window, and the log masks it (see above). The server never puts
it in graph state, interrupts or the chat card.

FlowDesk's model comes from one of two places:

* **The admin page** (`/flowdesk/`, signed in with `FLOWDESK_ADMIN_TOKEN`). For now it takes an OpenAI-compatible
  server's base URL, model name and key (`openai-compatible`: OpenAI, OpenRouter, vLLM, Ollama, LM Studio,
  LiteLLM, ...). The server keeps it in memory and uses it for every task until it is removed or the server
  restarts. The key is never sent back to the browser, which only learns whether one is set; a blank key on
  save keeps the saved one. Because the key and every screenshot go to that address, plain `http` is
  accepted only for loopback, private-network and single-label or `.local` host names. With several
  server processes or replicas (Redis), each process would keep its own entry, so use the environment there.
* **The environment** (`FLOWDESK_LLM_PROVIDER`, `FLOWDESK_LLM_MODEL`, `FLOWDESK_LLM_ENDPOINT`, `FLOWDESK_LLM_API_KEY`),
  used when nothing is entered on the page. Any of `openai-compatible`, `openai`, `azure-openai` or
  `anthropic`.

For OpenAI-compatible servers FlowDesk accepts an empty key (local servers often need none) and leaves the
output-token limit to the server unless the task sets `maxOutputTokens`, since self-hosted models often
have small context windows. The model must accept images and tool calls. Use a narrowly scoped key,
rotate it, and set a spending limit with the provider. For per-user keys, give `FlowDeskMiddleware` an
`llm=` function that returns the settings for the run's user.

## FlowDesk on a Mac and on Linux

The agent loop, the tools and the server are the same on every system. Each system has its own layer behind the
same interfaces, chosen by `AgentRuntime` at start-up:

| Interface | Windows (`Windows/`) | Mac (`MacOS/`) | Linux (`Linux/`, X11) |
|---|---|---|---|
| `IComputer` (screen, mouse, keyboard) | GDI capture, `SendInput` | `screencapture`, Core Graphics events. Coordinates stay in physical pixels; FlowDesk converts them to the points macOS uses for input (Retina scale). | `XGetImage` of the primary monitor (XRandR), XTest input. A character the keyboard layout lacks is typed by briefly mapping it to a spare key. |
| `IInstalledApplications` | Start menu shortcuts and Store apps | `.app` bundles in the Applications folders; the program each runs comes from its `Info.plist` | The `.desktop` files of the applications menu (XDG folders, Flatpak, Snap); the program is the one its `Exec` line runs, except for launchers such as `flatpak`, which say nothing about whose windows are whose |
| `IApplicationWindows` | Window enumeration, `SetForegroundWindow` | Window server list; the Accessibility API raises and un-minimises a window, `open` as fallback | The window manager's client list (EWMH); activation requested as a panel does, input focus as fallback |
| `IWindowGuard` (window limit) | Window under the point, its process and parent processes | The same, with the application identified by its bundle so its helper programs count as part of it. The menu bar belongs to the frontmost application. | The topmost window under the point, through the window manager's frame to the application window; its process from the X server (XRes), which also gives the real process inside a sandbox. Parent processes up to five levels count, so a launcher script's or Flatpak's program belongs to the application it started. |
| `IUiAutomation` (control list) | UI Automation | Not yet: the Mac works from screenshots | Not yet (AT-SPI would be the counterpart) |
| `IFocusReader` (keyboard focus) | UI Automation | The Accessibility API | AT-SPI, on a thread with its own GLib main loop |
| `IScreenOverlay` (frame) | Layered window | Not yet | Not yet |
| Token storage, start at sign-in | DPAPI, the `Run` registry key | The login Keychain, a launch agent | The desktop's keyring (libsecret), else the owner-only settings file; an XDG autostart entry |

`ComputerUseOptions.Platform` (Windows by default) decides what the model reads: on a Mac it is told it operates a
Mac, with Cmd shortcuts, the Applications folder, the Dock and the menu bar. The wording goes through one place,
`PlatformText`, which returns Windows text unchanged. `WindowsTextUnchangedTests` renders every variant of the
instructions, every tool's description and parameters, and the guidance messages for Windows and compares them with
`Golden/windows-model-text.txt`, taken from the code before Mac support. On a Mac, Command is the ordinary shortcut
key, so with the window limit on only the system's own shortcuts are refused (`MacShortcuts`), where Windows refuses
every Windows-key shortcut. macOS must grant FlowDesk Screen Recording and Accessibility; until it does, actions
fail with a message naming the missing permission.

On Linux the model is told it operates a Linux computer, with the applications menu and the panel or dock, and Ctrl
shortcuts as on Windows; with the window limit on, the desktop's own shortcuts are refused (`LinuxShortcuts`: the
Super key, Alt+Tab, Alt+F2, Ctrl+Alt combinations). FlowDesk controls X11 sessions only. `LinuxSession` detects a
Wayland session, where one program may not see or control another's windows without the desktop's screen-sharing
prompts, and tasks then fail with a message on how to log in to an X11 session (`FLOWDESK_ALLOW_XWAYLAND=1` lets it run
against the X11 apps of a Wayland session, for testing). All X11 calls go through one shared connection (`X11`) with a
lock and an error handler that records errors instead of ending the process, and passes errors on other connections
(Avalonia's own) to the handler that was there before.

## Things to know before you deploy

* **Elevation.** Windows blocks simulated input into apps running as administrator from a normal process.
  If the ERP runs elevated, FlowDesk must too.
* **Locked screen.** Nothing can be clicked while the PC is locked or the user is signed out. FlowDesk must run
  in the signed-in user's desktop session (which is why it is a tray app, not a Windows service).
* **Primary monitor only.** Put the ERP on the main screen.
* **Remote desktop.** If the user minimises an RDP window, Windows stops rendering the session and
  screenshots go black. Keep the session visible.
* **Cost.** Every step sends the conversation and a screenshot. A 30-step task with a large model costs
  roughly what a long chat does. To cap it, set `ComputerUseOptions.KeepRecentScreenshots` (for example 3)
  so older screenshots are replaced by a short note, and keep instructions specific so tasks take fewer
  steps.
