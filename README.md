# Aura

Aura is a Windows tray app that lets your web app's AI chatbot operate desktop software that has no API,
such as a legacy ERP. The chatbot does the thinking and the scraping. When a job needs the desktop, it
sends Aura the instructions and the data. Aura then watches the screen, opens the app and types the
values in, the way a person would, using a computer-use agent built on
[Microsoft Agent Framework](https://learn.microsoft.com/agent-framework/).

* **Lives in the system tray.** Click the icon to see what it's doing; otherwise it stays out of the way.
* **No inbound ports.** Aura connects out to your ASP.NET Core web app over SignalR and reconnects by itself.
* **Any of three LLM providers.** Anthropic, OpenAI or Azure OpenAI. The web app sends the model and key
  with each task, and Aura keeps them in memory only.
* **You stay in control.** Move the mouse and Aura stops at once. There's also a Stop button, and the web
  app can cancel.

See **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)** for how the pieces fit together.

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

## Building and testing

```bash
dotnet build
dotnet test
```

The tests run on any OS. They cover the agent loop (scripted model, fake screen), coordinate scaling, key
parsing, and end-to-end runs where the sample web app runs in memory and a real Aura host connects to it
over SignalR. Only the Windows input and screen layer (`src/Aura.Agent/Windows`) needs a Windows machine
to exercise.

To make a single-file build to install on a PC:

```powershell
dotnet publish src\Aura -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Project layout

```
Aura/
├── src/
│   ├── Aura/                  Avalonia tray app (UI, settings, pairing)
│   ├── Aura.Agent/            Computer-use agent, tools, Windows input, SignalR host
│   └── Aura.Contracts/        Messages shared with the web app
├── samples/Aura.SampleWebApp/ Reference ASP.NET Core integration + test page
├── tests/Aura.Agent.Tests/    Unit and end-to-end tests
└── docs/ARCHITECTURE.md
```
