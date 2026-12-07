# Aura

Aura is a Windows tray app that lets your web app's AI chatbot operate desktop software that has no API,
such as a legacy ERP. The chatbot does the thinking and the scraping. When a job needs the desktop, it
sends Aura the instructions and the data. Aura then watches the screen, opens the app and types the
values in, the way a person would, using a computer-use agent built on
[Microsoft Agent Framework](https://learn.microsoft.com/agent-framework/).

* **Lives in the system tray.** Click the icon to see what it's doing; otherwise it stays out of the way.
* **No inbound ports.** Aura connects out to your web app and reconnects by itself: over SignalR to an
  ASP.NET Core app, or over a plain WebSocket to anything else, such as a LangGraph server.
* **Works from a LangGraph chat.** With [`integrations/langgraph`](integrations/langgraph), a deep agent
  in Agent Chat UI hands work to Aura. The chat shows Aura's screen and steps live, and asks you there
  before Aura saves anything or when it needs a value.
* **Any of three LLM providers.** Anthropic, OpenAI or Azure OpenAI. The web app sends the model and key
  with each task, and Aura keeps them in memory only.
* **Controls first, the screen last.** Aura reads the active window's controls through Windows UI
  Automation and fills fields, ticks boxes, picks drop-down entries and presses buttons by reference.
  Only where an application doesn't expose a control does it fall back to clicking and typing on the
  screenshot, so small layout changes don't break a task.
* **Plans, then checks its own work.** The agent keeps a short plan it sees at every step. When it says
  it's done, a separate check of the screen must confirm the work is saved, or it goes back to work.
  Temporary provider errors (rate limits, overload, dropped connections) are retried.
* **Stays inside your applications.** If the PC has an application allow-list, Aura may only click and
  type in those applications' windows and their dialogs. Not the taskbar, a browser or a terminal.
* **Optional task recordings.** Turn on recordings to keep each task's screenshots and steps on the PC
  for 7 days, for audits and troubleshooting.
* **You stay in control.** Move the mouse and Aura stops at once. There's also a Stop button, and the web
  app can cancel.
* **You can see when Aura is in charge.** While a task runs, a green (or blue) frame goes around the screen
  with a tab at the top saying "Aura is controlling this computer", much like the border a meeting app
  draws when you share your screen. It turns amber when Aura is waiting for an answer in the chat. The
  frame lets clicks through and stays out of Aura's own screenshots. You can turn it off or change its
  colour in Settings.

![The frame Aura draws while it works](docs/images/overlay-working-green.png)

See **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)** for how the pieces fit together, and its section
**[Running Aura safely](docs/ARCHITECTURE.md#running-aura-safely)** before you put it in production: run it
in its own Windows VM or user account with only the ERP, and fill in the application allow-list.

## Try it on one Windows PC (10 minutes)

Prerequisites: Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

1. **Start the sample web app** (it stands in for your real one):

   ```powershell
   cd samples\Aura.SampleWebApp
   dotnet user-secrets init
   dotnet user-secrets set "Aura:Llm:ApiKey" "<your Anthropic API key>"
   dotnet run
   ```

   The default model is `claude-opus-5-5`. To use OpenAI or Azure OpenAI instead, also set
   `Aura:Llm:Provider` (`openai` or `azure-openai`), `Aura:Llm:Model` (for Azure, the deployment name)
   and, for Azure, `Aura:Llm:Endpoint` (`https://<resource>.openai.azure.com`).

   **Or enter a model on the page instead.** Skip the `user-secrets` line, and once the app runs, fill in
   **Model** at the top of the Test console: an OpenAI-compatible server's base URL (OpenAI, OpenRouter,
   vLLM, Ollama, LM Studio, LiteLLM, ...), the model name and the API key, then **Save**. Your tasks use it
   instead of the server's configuration. The server keeps it in memory for your account only. It is
   never written to disk or shown again, and a restart forgets it. Plain `http` is accepted only for
   localhost and the local network, and `localhost` means the PC running Aura, since that is what calls
   the model. The model must accept images and tool calls.

2. **Pair your computer.** Open <http://localhost:5180/pair.html>, name the computer and click
   **Create pairing key**. Copy the key (it starts with `aura1.` and is shown only once).

3. **Start Aura** in another terminal:

   ```powershell
   dotnet run --project src\Aura
   ```

   On first run the Settings tab opens. Paste the pairing key, and under applications add
   `Notepad = notepad.exe` for a first test (later your ERP, for example
   `ERP = C:\Program Files\LegacyERP\erp.exe`). Click **Save and connect**: the badge turns green and
   the pairing page shows the computer as online.

4. **Send a task.** Open the **Test console** (<http://localhost:5180>), choose your computer, type `Notepad` in "Open first",
   and press **Send to computer**. Hands off the mouse: Aura hides its window, opens Notepad and types the
   sample customers, while the test page shows each step.

## Connecting your real web app

1. Reference `src/Aura.Contracts` (or copy its three files) from your web app.
2. Copy from `samples/Aura.SampleWebApp`:
   * `AgentHub.cs`: the SignalR hub Aura connects to. Map it with `app.MapHub<AgentHub>("/hubs/aura-agent")`.
   * `DeviceStore.cs`, `wwwroot/pair.html` and the `/api/pairing` endpoints: the "Pair a computer" page.
     It issues a pairing key once, stores only a SHA-256 hash of the token, lists the user's computers and
     revokes them (which disconnects Aura at once). Move the store into your database.
   * `DeviceTokenAuthentication.cs`: authenticates each PC by its token.
   * `CurrentUser.cs`: the sample has no sign-in; replace it with your signed-in user, and require sign-in
     on the pairing and task endpoints. Every endpoint already checks that the device belongs to that user.
   * `DeviceRegistry.cs`, `TaskStore.cs`: which PCs are online, and the task log (persist this one).
   * `ComputerUseDispatcher.cs`: the single call that sends a task to a user's PC.
   * `ChatbotComputerUseTool.cs`: hand this tool to your chatbot agent so it can decide on its own to use
     the desktop once the scraping is done.
3. Register the services and JSON settings as in the sample's `Program.cs` (enums travel as strings).

Your chatbot then needs good instructions more than anything else. Tell it to write numbered steps that
name the screen, each field and how to save, and to pass the scraped records as JSON.

## Connecting a LangGraph server (Agent Chat UI, deep agents)

If your chatbot is a LangGraph agent, you don't need any of the above. Install the Python package in
[`integrations/langgraph`](integrations/langgraph), add `AuraDesktopMiddleware()` to your agent, and add
two lines to `langgraph.json`. Its README covers the setup, pairing and deployment.

![Aura's live card in Agent Chat UI](docs/images/langgraph-live-card.png)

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
recordings, logging, coordinate scaling, key parsing, and end-to-end runs where the sample web app runs in
memory and a real Aura host connects to it over SignalR. Only the Windows layer (`src/Aura.Agent/Windows`:
input, screen capture, UI Automation, the window limit and the frame) needs a Windows machine to
exercise. The LangGraph package has its own tests (`cd integrations/langgraph && pytest`).

To make a single-file build to install on a PC:

```powershell
dotnet publish src\Aura -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Project layout

```
Aura/
├── src/
│   ├── Aura/                  Avalonia tray app (UI, settings, pairing)
│   ├── Aura.Agent/            Computer-use agent, tools, Windows input, SignalR and WebSocket hosts
│   └── Aura.Contracts/        Messages shared with the web app
├── samples/Aura.SampleWebApp/ Reference ASP.NET Core integration + test page
├── integrations/langgraph/    Python package for LangGraph servers + live chat card
├── tests/Aura.Agent.Tests/    Unit and end-to-end tests
└── docs/ARCHITECTURE.md
```
