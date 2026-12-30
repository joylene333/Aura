# The FlowDesk component for RobilityFlow and Langflow

**In short:** one component, **FlowDesk Agent**, puts every FlowDesk agent in a flow: desktop tasks, web searches, web routines,
and any agent your FlowDesk server gains later. It reads the list of agents from the FlowDesk server, so it needs no
update when FlowDesk gains an agent.

It is one plain component file: no RobilityFlow code changes, and no new Python packages (the model gateway, which is
optional, is a backend file of its own). It shows each step in the component's logs as it happens, and
stopping the flow stops the work on the computer. Checked against Langflow 1.12.10 (the version RobilityFlow is based on).

## The FlowDesk component

| Setting | What it is |
|---|---|
| Computer Key | The A2A key of the computer that does the work. Keep it in a global variable |
| Agent | Which FlowDesk agent to use. The list fills in once the key is set. Open it and press **Refresh list** to see new agents |
| Instructions | What FlowDesk should do, in plain words. To answer a question FlowDesk asked, send the answer. In Tool Mode the Agent fills this in, so it is not shown |
| The agent's own settings | They change with the agent: Application and Most Steps for Desktop Task, Folder for Web Routine, and so on |
| Model | The model FlowDesk works with: **Same as the Agent**, or **Choose a model** to pick one here. It takes effect with RobilityFlow's [model gateway](ROBILITYFLOW-GATEWAY.md). Until that is set up, FlowDesk uses the model of its own server |
| Time Limit (advanced) | Minutes to wait. 0 uses the agent's own limit. When it runs out, the work is stopped on the computer |
| Show Progress (advanced) | While FlowDesk works, the Playground shows its latest steps and, for a desktop task, the computer's screen. They stay when the run ends. On by default. Turn it off where people who follow the chat should not see that screen |

The FlowDesk server's address is not a setting of the component: it is `FLOWDESK_SERVER_URL` in RobilityFlow's `.env` (Step 2).

Every agent has the same five outputs: **Result** (message), **Files** (table: name, status, url, bytes, title, error),
**Links** (table: title, url), **Steps** (table: step, text) and **Status** (`succeeded`, `failed`, `cancelled`,
`working` or `needs-input`). An output the agent does not use is empty. Using several outputs still runs the request
once. The FlowDesk server must be a version with the list of agents (`/flowdesk/agents`).

**As an Agent's tools.** Turn on **Tool Mode** and connect **Toolset** to the Agent's **Tools**. Each FlowDesk agent is a
tool of its own: `flowdesk_desktop_task`, `flowdesk_web_search`, `flowdesk_web_routine`. Press the button beside
**Actions** to switch tools on or off, reword them, or ask for approval before one runs. The Agent fills in the request
and, when the person asks for them, the agent's own settings.

**Live progress in the Playground.** While a run works, one FlowDesk message in the chat shows its latest steps and, for a
desktop task, the computer's latest screen. It is updated about once a second. When the run ends it stays in the chat, as
"FlowDesk Desktop Task, 9 steps" with the latest ones, until the chat is opened again.

- It is not saved with the chat, so the Agent does not read it later as part of the conversation.
- Everyone who follows the chat sees what is on the computer's screen, also people you share the flow's chat with.
- Screenshots come from the FlowDesk server at its `FLOWDESK_PUBLIC_URL`, by a link that expires. If RobilityFlow is opened
  with `https`, that address must be `https` too, or the browser blocks the picture.
- Programs that call the flow through `/api/v1/run` do not get the steps. Those that use the newer workflow API get
  everything the Playground gets: turn **Show Progress** off for them.

**When FlowDesk gains an agent.** The list is read again each time the flow is opened in the editor. The new agent's tool
arrives switched **off**: tick it under **Actions** to let the Agent use it. Your other choices stay.

**When the FlowDesk server is off.** The last list is kept in the flow, so the flow still opens. The component says why
the list could not be read. The list holds no key.

## Step 1: Add the component to RobilityFlow

The file is [integrations/robilityflow/components/flowdesk/flowdesk.py](../integrations/robilityflow/components/flowdesk/flowdesk.py).
Use one of these two ways.

### Way A: a components folder (no code changes)

Langflow loads extra components from a folder named in the `LANGFLOW_COMPONENTS_PATH` setting. Each sub-folder becomes
a category in the sidebar.

1. On RobilityFlow's server, make a folder, for example `/opt/robilityflow-components`, and copy the `flowdesk` folder
   into it. The file ends up as `/opt/robilityflow-components/flowdesk/flowdesk.py`.
2. In RobilityFlow's backend `.env`, add:

   ```
   LANGFLOW_COMPONENTS_PATH=/opt/robilityflow-components
   ```

   If your fork renamed Langflow's settings, look in its settings file for `components_path` and use the environment
   variable it reads. Several folders are separated with commas.
3. Restart RobilityFlow's backend. A **flowdesk** category with the component appears in the sidebar.

### The category's name and icon

Langflow gives every category it does not know the same box icon, and writes its name as **Flowdesk**. The component file
cannot change that: the list of categories is in RobilityFlow's frontend. To give FlowDesk its own icon:

1. Open `src/frontend/src/utils/styleUtils.ts` and find `SIDEBAR_CATEGORIES`. (Not there in your fork? Search the frontend's
   `src` folder for `SIDEBAR_CATEGORIES`.)
2. Add this line at the end of that list, before its closing `];`:

   ```ts
   { display_name: "FlowDesk", name: "flowdesk", icon: "monitor-check" },
   ```

   `name` is the folder's name, in small letters.
3. Build or restart the frontend the way you do after any change in it, and reload the page.

The category now has a screen with a check mark as its icon. For another one, change `monitor-check` to any Lucide icon's name,
such as `bot`, the component's own. The category moves up, next to the other categories Langflow
knows. Flows are not affected. Leave this out and everything works the same, with the box icon.

### Way B: inside RobilityFlow's own components

Copy the file into the package that holds Langflow's components in your fork. In Langflow 1.12 that is
`src/lfx/src/lfx/components/`: make a `flowdesk` folder there with it. Then list it the way the other
folders do in their `__init__.py`. Way A is simpler, and it survives updates of RobilityFlow's code.

### If your fork has no `lfx` package

The file imports from `lfx`, the package that holds Langflow's components since Langflow 1.6. Langflow 1.12 has it,
so normally nothing changes. If your fork renamed it too (there is no `lfx` folder under `src/`, and `pip show lfx`
finds nothing), replace `lfx.` with your package's name in the imports at the top of the file, for example
`robilityflow.`.

## Step 2: Set the server's address and the computer's key

1. The address goes in RobilityFlow's backend `.env` as `FLOWDESK_SERVER_URL`, for example `http://<server address>:2033`:
   how RobilityFlow's backend reaches the FlowDesk server. It is there already if you did Step 2 of the
   [menu guide](ROBILITYFLOW-MENU.md). Restart the backend after a change.
2. The key goes in RobilityFlow under **Settings → Global Variables**, as a **Credential** named `FLOWDESK_A2A_KEY`: the
   computer's A2A key, from the FlowDesk admin page or the FlowDesk menu.

- Without the address in `.env`, the component uses a **Generic** global variable named `FLOWDESK_SERVER_URL`.
- Each computer has its own key. For several computers, make one variable per computer (`FLOWDESK_A2A_KEY_FRONT_DESK`,
  …) and choose it in the component's **Computer Key**.
- Use the address RobilityFlow's backend reaches FlowDesk at, not the IIS address of Step 5 of the menu guide. IIS ends a
  request after 120 seconds by default, and FlowDesk's work often takes longer.

## Step 3: Use them in a flow

Drag **FlowDesk Agent** onto the canvas, or import one of the sample flows in
[integrations/robilityflow/flows](../integrations/robilityflow/flows). On RobilityFlow's home page, use the upload icon
beside **Projects**:

| Sample flow | What it shows |
|---|---|
| [flowdesk-web-routine.json](../integrations/robilityflow/flows/flowdesk-web-routine.json) | One block: web work typed in the chat, answered with what was done, the files and the links |
| [flowdesk-agent.json](../integrations/robilityflow/flows/flowdesk-agent.json) | An Agent with every FlowDesk agent as a tool. Choose the Agent's model before running it |
| [flowdesk-search-then-type.json](../integrations/robilityflow/flows/flowdesk-search-then-type.json) | Two blocks in a row: Web Search answers the question, and Desktop Task types the answer into a text editor on the computer |

The Agent's instructions in `flowdesk-agent.json` say when to use which tool and how to handle FlowDesk's
questions; copy them into your own agents.

## How runs behave

| | What happens |
|---|---|
| Steps | Each step FlowDesk reports appears in the component's logs as it happens, in the Playground, and in the **Steps** table at the end |
| A question or an approval | FlowDesk asks before it saves or submits, and when a value is missing. The question is the component's **Result**. Show it to the person and run the component again with their answer as the Instructions: `yes`, the value, or `stop`. The answer goes to the waiting task |
| A new task while one runs | A computer does one task at a time. While FlowDesk works on a task, a new one does not start: the Result says so at once. While FlowDesk waits for an answer, the next Instructions are taken as that answer, and the Result says so. To replace the task FlowDesk is on, start the new one with `new task:`. FlowDesk then asks whether to stop the earlier task: reply `yes` or `no` |
| Stop | Stopping the flow stops the task or the web routine on the computer |
| Time Limit | When it runs out, the work is stopped on the computer and the Result says so |
| An offline computer | The Result says FlowDesk on that computer is not connected |
| Searches | A web search runs beside a desktop task on the same computer without disturbing it |
| The model | With the [model gateway](ROBILITYFLOW-GATEWAY.md), the FlowDesk component uses the Agent's model or the one picked on it. Without it, FlowDesk uses the model in the FlowDesk server's `.env` |

## If something goes wrong

| Message | What to do |
|---|---|
| "The FlowDesk server did not accept the A2A key" | Copy the computer's A2A key again from the FlowDesk admin page or menu. A new key replaces the old one |
| "The FlowDesk server at … cannot be reached" | Check `FLOWDESK_SERVER_URL` in RobilityFlow's `.env`, and that `flowdesk-server` is running. Test from RobilityFlow's server: `curl <address>/flowdesk/a2a/.well-known/agent-card.json` |
| "There is no FlowDesk agent at …" | `FLOWDESK_SERVER_URL` points at another program. Use the FlowDesk server's own address, for example `http://<server address>:2033` |
| "There is no list of agents at …" | The FlowDesk server is older than the FlowDesk component: update it and restart it |
| The FlowDesk server "no longer lists" an agent | Open **Agent**, press **Refresh list**, and choose an agent |
| "Set FLOWDESK_SERVER_URL to the FlowDesk server's address" | Add it to RobilityFlow's `.env` and restart the backend (Step 2) |
| "FLOWDESK_A2A_KEY variable not found." | Add the global variable (Step 2), or choose another one in the component |
| "No actions available" after **Update** | The component is an older one. Copy the newest `flowdesk.py`, restart the backend and press **Update** once more: the actions come back. If not, set **Computer Key** again |
| The component is not in the sidebar | Check `LANGFLOW_COMPONENTS_PATH` points at the folder that **holds** the `flowdesk` folder, and restart the backend. Its log names any file it could not load |
| "No module named lfx" when the component loads | Your fork renamed `lfx`: see "If your fork has no `lfx` package" above |

## Earlier flows keep working

Flows that use the A2A component with FlowDesk's addresses (Step 7 of the [menu guide](ROBILITYFLOW-MENU.md)) work as
before. The component calls the same agents, with the same keys, so you can move flows over one at a time.

Earlier versions had three components: FlowDesk Desktop Task, FlowDesk Web Search and FlowDesk Web Routine. Flows that hold them
keep working too, because a flow carries the code of its components. Use the FlowDesk component in new flows.
