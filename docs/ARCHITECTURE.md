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
(`AgentFactory`) and gives it these tools:

| Tool | Does |
|---|---|
| `click(x, y, button, clicks)` | Click, double-click or right-click |
| `type_text(text, x?, y?, clearFirst?)` | Optionally click a field, optionally select its content, then type (Unicode-safe) |
| `press_keys(keys, repeat)` | Chords such as `ctrl+s`, `shift+tab`, `alt+f4`, `enter` |
| `scroll`, `drag`, `move_mouse`, `wait` | The rest of a person's mouse and patience |
| `open_application(name)` | Start an app from the PC's allow-list (offered only if the list isn't empty) |
| `task_complete(summary)`, `task_failed(reason)` | End the task |

How it stays reliable:

* **One action per turn.** Parallel tool calls are switched off, and every action ends the model's turn
  (`FunctionInvocationContext.Terminate`). Aura then attaches a fresh screenshot, so the model never acts
  on a stale screen.
* **Scaled screenshots.** The screen is shrunk to fit 1280x800 (models locate elements best around that
  size, and it costs less); `ScreenScaler` maps the model's coordinates back to physical pixels. The app
  is per-monitor DPI aware, so scaled displays (125%, 150%) work.
* **Guard rails.** Step limit (default 60), time limit (default 15 minutes), out-of-bounds coordinates are
  refused, and if the model keeps talking without acting it is nudged and then failed.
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

## Credentials

The LLM key travels with each task, over TLS, and Aura keeps it in memory for that task only. It is never
written to disk, progress messages or the window, and the log masks it (see above). The sample web app
does not store it with the task record. Use a narrowly scoped key, rotate it, and set a spending limit with the provider.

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
