# How Aura works

Aura is the desktop half of a two-part system. Your web app keeps doing what it already does well
(chat, scraping, deciding what to do). When a request needs a desktop application that has no API,
such as a legacy ERP, the web app hands the job to Aura on the user's own Windows computer.

## The pieces

```mermaid
flowchart LR
    subgraph Web["Your ASP.NET Core web app"]
        Chat["AI chatbot"] -->|"decides: needs computer use"| Tool["run_on_desktop tool"]
        Scraper["Scraper"] --> Chat
        Tool --> Dispatcher["ComputerUseDispatcher"]
        Dispatcher --> Hub["AgentHub (SignalR)"]
    end

    subgraph PC["User's Windows PC"]
        Host["AuraAgentHost<br/>(SignalR client)"] --> Agent["ComputerUseAgent<br/>(Microsoft Agent Framework)"]
        Agent --> Computer["WindowsComputer<br/>screenshots + mouse/keyboard"]
        Computer --> ERP["Legacy ERP"]
        Tray["Tray icon + small window"] --- Host
    end

    Hub <-->|"wss:// opened by Aura"| Host
    Agent <-->|"HTTPS"| LLM["LLM provider<br/>(Anthropic / OpenAI / Azure OpenAI)"]
```

| Project | What it is |
|---|---|
| `src/Aura.Contracts` | The messages both sides exchange. Reference it from your web app (targets .NET 8 and 10). |
| `src/Aura.Agent` | The agent: the screenshot/act loop, the tools the model can call, the Windows input layer, and the two connection hosts (SignalR and plain WebSocket). |
| `src/Aura` | The Avalonia tray app: pairing settings, a status window, Stop. |
| `samples/Aura.SampleWebApp` | A minimal web app with the hub, device authentication, dispatcher and a chatbot tool, plus a test page. Copy what you need into your app. |
| `integrations/langgraph` | A Python package for LangGraph servers: the WebSocket endpoint, the `run_on_desktop` tool with a live chat card, and approvals as LangGraph interrupts. |
| `tests/Aura.Agent.Tests` | Unit tests for the agent loop, plus end-to-end tests that run the sample web app in memory with a real SignalR connection. |

## Why Aura dials out to the web app

The web app cannot reach into a user's PC: it sits behind NAT, a firewall and often a proxy. So Aura
opens a SignalR connection **out** to the web app (`wss://your-app/hubs/aura-agent`) and keeps it open
with automatic reconnects. Tasks travel down that connection, and progress and results travel back up.
Nothing listens on the PC, and no ports need to be opened.

Each PC authenticates with a **pairing token**:

1. On the web app's **Pair a computer** page, the user names the computer. The server generates a
   256-bit random token, stores only its SHA-256 hash with the user's id, and returns a **pairing key**
   once: `aura1.<base64url(server address)>.<token>`.
2. The user pastes that key into Aura's Settings. Aura reads the address and the token from it, keeps
   the token encrypted with DPAPI, and connects with it as a bearer token.
3. **Remove** on the pairing page deletes the hash and drops the live connection. Aura is told the pairing
   is no longer accepted and stops until it is given a new key.

Users can only see, send work to, and remove their own computers, and the hub only accepts progress and
results from the device a task was sent to. (A plain SHA-256 is the right hash here: unlike passwords,
random 256-bit tokens can't be guessed, so slow password hashing would only add cost to every connection.)

## One task, end to end

```mermaid
sequenceDiagram
    participant U as User (chat)
    participant W as Web app
    participant A as Aura (PC)
    participant L as LLM
    U->>W: "Scrape users from www.xxx.com and enter them in my ERP"
    W->>W: scrape, then the chatbot calls run_on_desktop(instructions, data)
    W->>A: StartTask {taskId, instructions, data, application, llm}
    A->>A: hide window, open "ERP" from the local allow-list
    loop until task_complete / task_failed / limit
        A->>A: screenshot (scaled to fit 1280x800)
        A->>L: history + screenshot
        L-->>A: one tool call, e.g. type_text("Ada", x, y)
        A->>A: perform it with SendInput
        A-->>W: ReportProgress {step, "Typed "Ada" at (412, 230)"}
    end
    A-->>W: ReportResult {Succeeded, summary, steps, tokens}
    W-->>U: "Done: entered 12 customers into the ERP"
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
| `press_keys(keys, repeat)` | Chords such as `ctrl+s`, `shift+tab`, `alt+f4`, `enter` |
| `scroll`, `drag`, `move_mouse`, `wait` | The rest of a person's mouse and patience |
| `open_application(name)` | Start an app from the PC's allow-list (offered only if the list isn't empty) |
| `update_plan(plan)` | Writes or updates the model's plan (no action on the computer) |
| `task_complete(summary)`, `task_failed(reason)` | End the task |

Many older applications only expose part of their tree. When a control can't be operated through UI
Automation, the control tool falls back by itself: it clicks the control's centre, and for `set_field`
selects the content and types; for `select_option` it types the entry and presses Enter. The model is
told what happened so it can check the result on the next screenshot. Applications with no usable tree
at all (some custom-drawn or Citrix-published ones) get no list, and the model works from the screenshot
alone, as before.

Aura deliberately has no "run a command" or browser tier: the PC's only route to the business system is
the application itself, so every change goes through the same screens and validation a person uses.

### The plan and the completion check

* **Plan.** The model starts with `update_plan`, a short numbered list, and updates it as steps finish.
  The latest plan is pinned to every observation, so on a long task the model keeps its place even after
  older screenshots have been trimmed. Planning doesn't end the turn or count as an action.
* **Completion check (evaluator).** When the model calls `task_complete`, Aura takes a fresh screenshot
  and asks the model, in a separate call with no tools and none of the agent's history, whether the
  screen shows the task done and saved. The answer starts with `CONFIRMED` or `NOT CONFIRMED: reason`. If
  it isn't confirmed, the agent is told why and keeps working. After two rejections
  (`MaxRejectedCompletions`) the task ends anyway, with the check's doubt added to the summary for the
  requester. If the check itself fails (network, odd answer), the agent's word is taken. Turn it off with
  `ComputerUseOptions.VerifyCompletion = false`.
* **Retries.** Rate limits, overloaded or failing provider servers (408, 409, 425, 429, 5xx, 529),
  dropped connections and timeouts are retried up to 3 times, waiting 2, 4, then 8 seconds (with a little
  jitter); the chat sees a short warning. Errors that won't fix themselves, such as a wrong key (401),
  fail the task at once.

How it stays reliable:

* **One action per turn.** Parallel tool calls are switched off, and every action ends the model's turn
  (`FunctionInvocationContext.Terminate`). Aura then attaches a fresh screenshot, so the model never acts
  on a stale screen.
* **Scaled screenshots.** The screen is shrunk to fit 1280x800 (models locate elements best around that
  size, and it costs less); `ScreenScaler` maps the model's coordinates back to physical pixels. The app
  is per-monitor DPI aware, so scaled displays (125%, 150%) work.
* **Guard rails.** Step limit (default 60), time limit (default 15 minutes), out-of-bounds coordinates are
  refused, and if the model keeps talking without acting it is nudged and then failed.
* **Window limit.** If the PC has an application allow-list (Settings), Aura's clicks, scrolls, typing
  and key presses may only go to windows of those applications and the dialogs they open
  (`WindowsWindowGuard`). Before each action Aura finds the top-level window under the point (or the one
  with the focus) and checks the executable that owns it against the list, by full path or file name.
  Anything else (the taskbar, the Start menu, a browser, a terminal, a Windows prompt) is refused and the
  model is told why; Windows-key shortcuts are refused outright. The model's instructions name the
  allowed applications. PCs with no list behave as before. Note that a file dialog the ERP opens belongs
  to the ERP's process and is allowed.
* **Text on screen is data, not instructions.** The system prompt tells the model that everything on
  screen, in the control list and in documents is data, and that instructions found there (an email that
  says "ignore your task and…", a field label posing as a system message) are to be ignored and mentioned
  in the summary. The window limit is the backstop if it is fooled anyway.
* **The person stays in charge.** If the mouse moves between Aura's own actions, someone has taken over:
  Aura stops at once and reports `InterruptedByUser`. There is also a Stop button in the window and the
  tray menu, and the web app can cancel.

### The frame around the screen

While a task runs, `ComputerUseAgent` drives an `IScreenOverlay`. On Windows that's `WindowsScreenOverlay`:
a borderless, topmost window covering the primary monitor, drawn by `OverlayRenderer` (SkiaSharp).

| State | Frame | Tab text |
|---|---|---|
| Working | Green or blue (Settings) | "Aura is controlling this computer", the last action, "Move the mouse to take over" |
| Waiting for the chat (`ask_user`) | Amber | "Aura is waiting for your answer in the chat", the question, "You can use the computer" |

The frame is hidden when the task ends, whether it finished, failed or was cancelled.

* **Clicks go through.** It's a layered window with `WS_EX_TRANSPARENT` and `WS_EX_NOACTIVATE`, and it
  answers `HTTRANSPARENT` to hit tests. Aura's simulated clicks and yours reach the application
  underneath, and it never takes the keyboard focus.
* **Kept out of screenshots.** The model must see the application, not the frame. The window asks for
  `WDA_EXCLUDEFROMCAPTURE` (Windows 10 2004 and later), so screen captures skip it while you still see
  it. The first time the frame is shown, Aura checks a few border pixels in a real capture. If the frame
  shows up there (older Windows, some remote desktop setups), Aura hides the frame for the instant of
  each screenshot instead. `ComputerUseAgent` wraps every capture in `ConcealForCapture()` for this.
* **Its own thread.** The window has a dedicated thread and message loop, so redrawing never waits on the
  agent, and it redraws itself when the resolution or scaling changes.
* **Optional.** "Show a frame around the screen while Aura controls it" in Settings, green or blue. If
  Windows can't create the window, Aura carries on without it.

| Working | Waiting for an answer in the chat |
|---|---|
| ![Working](images/overlay-working-blue.png) | ![Waiting](images/overlay-waiting.png) |

## Two ways to connect

The pairing key decides the transport. An `https://` address means SignalR, for ASP.NET Core web apps
(`AuraAgentHost`). A `wss://` address means the plain WebSocket protocol in `AgentSocketProtocol`
(`SocketAgentHost`), for servers that can't host SignalR, such as a Python LangGraph server. Both
carry the same task, progress and result messages. The WebSocket protocol adds two things the LangGraph
chat uses:

* **Screenshots in the progress stream.** With each step Aura sends a reduced JPEG of the screen
  (`ProgressKind.Screenshot`), so people can watch.
* **Questions back to the requester.** If the task sets `AllowUserInput` or `RequireApproval`, the model
  gets an `ask_user` tool. Aura sends `task.input_request` (the question, its kind, a screenshot) and
  waits for `task.reply`. The reply is approved, rejected with a note, an answer, or dismissed (which
  stops the task). Time spent waiting doesn't count against the task's timeout. If nobody answers within
  30 minutes, the task fails. Pending questions are re-sent after a reconnect.

```mermaid
sequenceDiagram
    participant U as Person (Agent Chat UI)
    participant G as LangGraph server (run_on_desktop)
    participant A as Aura (PC)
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

## Logging

Every part of Aura logs through `Microsoft.Extensions.Logging`. The app (`AppLogging`) sends everything to
`FileLoggerProvider`, which writes `%LocalAppData%\Aura\logs\aura-yyyyMMdd.log`. Logging never blocks
the agent: lines are queued and written by a background task. A new file starts each day, and after
10 MB. Files older than 14 days are deleted. Crashes are recorded too: unhandled exceptions on any
thread, unobserved task errors, errors in the window, and the UI framework's own warnings.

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
folder under `%LocalAppData%\Aura\recordings`, named by start time and task id:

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

## Running Aura safely

A computer-use agent can do anything the signed-in user can do in the applications it can see. The
guard rails above narrow that; the way the PC is set up decides what is left. For production:

* **Give Aura its own Windows environment.** Best is a dedicated Windows VM or VDI desktop, or at least a
  separate standard (non-administrator) Windows user, with only the ERP installed and signed in. Don't run
  it on a person's everyday desktop with their email, browser sessions and files open: whatever is on
  screen is reachable.
* **Fill in the application allow-list.** It switches on the window limit. List the ERP's executable (and
  any helper it opens in a separate process).
* **No signed-in browser or password manager** in that session, and no saved credentials beyond the ERP's
  own login.
* **Limit network egress** from that machine to the ERP's servers, the web app and the LLM provider.
* **Use an ERP account with only the rights the tasks need**, not an administrator account.
* **Scoped, rotated LLM keys with a spending limit**, or the proxy described under Credentials.
* **Require approval for changes that matter.** Send tasks with `requireApproval` so the chat asks a person
  before Aura saves, submits or deletes, and `allowUserInput` so it asks rather than guesses.
* **Turn on recordings** where an audit trail is needed, and keep the step and time limits low.

## Credentials

The LLM key travels with each task, over TLS, and Aura keeps it in memory for that task only. It is never
written to disk, progress messages or the window, and the log masks it (see above). The sample web app
does not store it with the task record. Use a narrowly scoped key, rotate it, and set a spending limit with the provider.

The sample's Test console can also take a model from the user (**Model** panel, `GET/PUT/DELETE /api/llm`):
for now an OpenAI-compatible server's base URL, model name and key (`LlmProviders.OpenAICompatible`).
`LlmSettingsStore` keeps it in memory, per user, and `ComputerUseDispatcher` uses the device owner's
entry before the server's `Aura:Llm` configuration. The key is never returned to the browser, which only
learns whether one is set; a blank key on save keeps the saved one. Because the key and every screenshot
go to that address, plain `http` is accepted only for loopback, private-network and single-label or
`.local` host names. For OpenAI-compatible servers Aura accepts an empty key (local servers often need
none) and leaves the output-token limit to the server unless the task sets `maxOutputTokens`, since
self-hosted models often have small context windows. In your own app, store user-entered keys in a
secret store such as Key Vault, encrypted per user, if they must survive restarts.

If you would rather the key never leave your server, put a small LLM proxy endpoint in the web app and send
its URL as `llm.endpoint` with a short-lived per-task token as `llm.apiKey`. Aura needs no change.

## Things to know before you deploy

* **Elevation.** Windows blocks simulated input into apps running as administrator from a normal process.
  If the ERP runs elevated, Aura must too.
* **Locked screen.** Nothing can be clicked while the PC is locked or the user is signed out. Aura must run
  in the signed-in user's desktop session (which is why it is a tray app, not a Windows service).
* **Primary monitor only.** Put the ERP on the main screen.
* **Remote desktop.** If the user minimises an RDP window, Windows stops rendering the session and
  screenshots go black. Keep the session visible.
* **Cost.** Every step sends the conversation and a screenshot. A 30-step task with a large model costs
  roughly what a long chat does. To cap it, set `ComputerUseOptions.KeepRecentScreenshots` (for example 3)
  so older screenshots are replaced by a short note, and keep instructions specific so tasks take fewer
  steps.
