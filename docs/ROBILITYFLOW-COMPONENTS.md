# FlowDesk components for RobilityFlow and Langflow

**In short:** one component, **FlowDesk**, puts every FlowDesk agent in a flow: desktop tasks, web searches, web routines,
and any agent your FlowDesk server gains later. Use it in new flows. It reads the list of agents from the FlowDesk
server, so it needs no update when FlowDesk gains an agent.

The three earlier components (**FlowDesk Desktop Task**, **FlowDesk Web Search** and **FlowDesk Web Routine**) stay for
flows that use them.

All four are plain component files: no RobilityFlow code changes, and no new Python packages (the model gateway, which is
optional, is a backend file of its own). They show each step in the
component's logs as it happens, and stopping the flow stops the work on the computer. Checked against Langflow 1.12.10
(the version RobilityFlow is based on).

## The FlowDesk component

| Setting | What it is |
|---|---|
| Computer Key | The A2A key of the computer that does the work. Keep it in a global variable |
| Agent | Which FlowDesk agent to use. The list fills in once the key is set. Open it and press **Refresh list** to see new agents |
| Request | What to do, in plain words. To answer a question FlowDesk asked, send the answer |
| The agent's own settings | They change with the agent: Application and Most Steps for Desktop Task, Folder for Web Routine, and so on |
| Model | The model FlowDesk works with: **Same as the Agent**, or **Choose a model** to pick one here. It takes effect with RobilityFlow's [model gateway](ROBILITYFLOW-GATEWAY.md). Until that is set up, FlowDesk uses the model of its own server |
| Time Limit (advanced) | Minutes to wait. 0 uses the agent's own limit. When it runs out, the work is stopped on the computer |
| Show Progress in Chat (advanced) | While FlowDesk works, the Playground shows its latest steps. On by default |
| Show Screenshots in Chat (advanced) | Also shows the computer's latest screen while a desktop task runs. Off by default: everyone who follows the chat sees what is on that screen |
| FlowDesk Server (advanced) | Leave it empty: the address comes from `FLOWDESK_SERVER_URL` in RobilityFlow's `.env` |

Every agent has the same five outputs: **Result** (message), **Files** (table: name, status, url, bytes, title, error),
**Links** (table: title, url), **Steps** (table: step, text) and **Status** (`succeeded`, `failed`, `cancelled`,
`working` or `needs-input`). An output the agent does not use is empty. Using several outputs still runs the request
once. The FlowDesk server must be a version with the list of agents (`/flowdesk/agents`).

**As an Agent's tools.** Turn on **Tool Mode** and connect **Toolset** to the Agent's **Tools**. Each FlowDesk agent is a
tool of its own: `flowdesk_desktop_task`, `flowdesk_web_search`, `flowdesk_web_routine`. Press the button beside
**Actions** to switch tools on or off, reword them, or ask for approval before one runs. The Agent fills in the request
and, when the person asks for them, the agent's own settings.

**Live progress in the Playground.** While a run works, one FlowDesk message in the chat shows its latest steps and is
updated about once a second. It goes away when the run ends, and the answer stays.

- It is not saved with the chat, so the Agent does not read it later as part of the conversation.
- After **Stop** the work ends on the computer, but the Playground no longer listens, so the message stays until you open the
  chat again.
- Screenshots come from the FlowDesk server at its `FLOWDESK_PUBLIC_URL`, by a link that expires. If RobilityFlow is opened
  with `https`, that address must be `https` too, or the browser blocks the picture.
- Programs that call the flow through `/api/v1/run` do not get the steps. Those that use the newer workflow API get
  everything the Playground gets: turn **Show Progress in Chat** off for them.

**When FlowDesk gains an agent.** The list is read again each time the flow is opened in the editor. The new agent's tool
arrives switched **off**: tick it under **Actions** to let the Agent use it. Your other choices stay.

**When the FlowDesk server is off.** The last list is kept in the flow, so the flow still opens. The component says why
the list could not be read. The list holds no key.

## The three earlier components

| Component | FlowDesk agent it calls | Input | Outputs |
|---|---|---|---|
| FlowDesk Desktop Task | `/flowdesk/a2a` | **Task**: step-by-step instructions | **Result** (message), **Steps** (table: step, text, link) |
| FlowDesk Web Search | `/flowdesk/a2a/search` | **Question** | **Answer** (message with citations), **Sources** (table: number, title, url, snippet, read) |
| FlowDesk Web Routine | `/flowdesk/a2a/routines` | **Request**: web work in plain words, with the address | **Result** (message), **Files** (table: name, status, url, bytes, title, error), **Links** (table: title, url), **Steps** (table: step, text) |

Each of these three also has **FlowDesk Server** and **A2A Key**. Some inputs only show under the component's advanced
settings:

| Input | Component | Default | What it does |
|---|---|---|---|
| FlowDesk Server | all | The global variable or environment variable `FLOWDESK_SERVER_URL` | The FlowDesk server's address. An agent's address (…/flowdesk/a2a) works too |
| A2A Key | all | (choose a global variable) | The computer's A2A key from the FlowDesk admin page or menu. It chooses the computer |
| Application | Desktop Task | empty | The application to use, as named on the computer |
| Most Steps | Desktop Task | 0 (the server's setting) | The most steps the task may take, 1 to 500 |
| Pages to Read | Web Search | 0 (FlowDesk's choice) | How many of the top pages to read, 1 to 5 |
| Folder | Web Routine | empty | A folder inside the computer's download folder for the files |
| Time Limit | all | 30 minutes (Web Search: 120 seconds) | How long to wait. When it runs out, the work is stopped on the computer |

## Step 1: Add the components to RobilityFlow

The files are in [integrations/robilityflow/components/flowdesk](../integrations/robilityflow/components/flowdesk).
Use one of these two ways.

### Way A: a components folder (no code changes)

Langflow loads extra components from a folder named in the `LANGFLOW_COMPONENTS_PATH` setting. Each sub-folder becomes
a category in the sidebar.

1. On RobilityFlow's server, make a folder, for example `/opt/robilityflow-components`, and copy the `flowdesk` folder
   into it. The files end up in `/opt/robilityflow-components/flowdesk/`.
2. In RobilityFlow's backend `.env`, add:

   ```
   LANGFLOW_COMPONENTS_PATH=/opt/robilityflow-components
   ```

   If your fork renamed Langflow's settings, look in its settings file for `components_path` and use the environment
   variable it reads. Several folders are separated with commas.
3. Restart RobilityFlow's backend. A **flowdesk** category with the components appears in the sidebar.

### Way B: inside RobilityFlow's own components

Copy the files into the package that holds Langflow's components in your fork. In Langflow 1.12 that is
`src/lfx/src/lfx/components/`: make a `flowdesk` folder there with them. Then list them the way the other
folders do in their `__init__.py`. Way A is simpler, and it survives updates of RobilityFlow's code.

### If your fork has no `lfx` package

The files import from `lfx`, the package that holds Langflow's components since Langflow 1.6. Langflow 1.12 has it,
so normally nothing changes. If your fork renamed it too (there is no `lfx` folder under `src/`, and `pip show lfx`
finds nothing), replace `lfx.` with your package's name in the imports at the top of each file, for example
`robilityflow.`.

## Step 2: Set the two global variables

In RobilityFlow, **Settings → Global Variables**:

| Name | Type | Value |
|---|---|---|
| `FLOWDESK_SERVER_URL` | Generic | How RobilityFlow's backend reaches the FlowDesk server, for example `http://localhost:2033` |
| `FLOWDESK_A2A_KEY` | Credential | The computer's A2A key, from the FlowDesk admin page or the FlowDesk menu |

- If RobilityFlow's backend `.env` already has `FLOWDESK_SERVER_URL` (from Step 2 of the
  [menu guide](ROBILITYFLOW-MENU.md)), the components use it, and the global variable can be left out.
- Each computer has its own key. For several computers, make one variable per computer (`FLOWDESK_A2A_KEY_FRONT_DESK`,
  …) and choose it in the component's **A2A Key**.
- Use the address RobilityFlow's backend reaches FlowDesk at, not the IIS address of Step 5 of the menu guide. IIS ends a
  request after 120 seconds by default, and FlowDesk's work often takes longer.

## Step 3: Use them in a flow

Drag a FlowDesk component onto the canvas, or import one of the sample flows in
[integrations/robilityflow/flows](../integrations/robilityflow/flows). On RobilityFlow's home page, use the upload icon
beside **Projects**:

| Sample flow | What it shows |
|---|---|
| [flowdesk-web-routine.json](../integrations/robilityflow/flows/flowdesk-web-routine.json) | One component: web work typed in the chat, answered with what was done, the files and the links |
| [flowdesk-agent.json](../integrations/robilityflow/flows/flowdesk-agent.json) | An Agent whose tools are the three FlowDesk components. Choose the Agent's model before running it |
| [flowdesk-search-then-type.json](../integrations/robilityflow/flows/flowdesk-search-then-type.json) | A chain: Web Search answers the question, and Desktop Task types the answer into a text editor on the computer |

**The three earlier components as an Agent's tools.** Turn on **Tool Mode** on each and connect it to the Agent's
**Tools**. Each component is one tool: `flowdesk_desktop_task`, `flowdesk_web_search` and `flowdesk_web_routine`. The Agent fills in the Task,
Question or Request. The tables stay available to other blocks only when the component is used as a block, not as a
tool. The Agent's instructions in `flowdesk-agent.json` say when to use which tool and how to handle FlowDesk's
questions; copy them into your own agents.

## How runs behave

| | What happens |
|---|---|
| Steps | Each step FlowDesk reports appears in the component's logs as it happens, with the FlowDesk component also in the Playground, and in the **Steps** table at the end |
| A question or an approval | FlowDesk asks before it saves or submits, and when a value is missing. The question is the component's **Result**. Show it to the person and run the component again with their answer as the Task: `yes`, the value, or `stop`. The answer goes to the waiting task |
| A new task while one runs | A computer does one task at a time. While FlowDesk works on a task, a new one does not start: the Result says so at once. While FlowDesk waits for an answer, the next Task is taken as that answer, and the Result says so. To replace the task FlowDesk is on, start the new one with `new task:`. FlowDesk then asks whether to stop the earlier task: reply `yes` or `no` |
| Stop | Stopping the flow stops the task or the web routine on the computer |
| Time Limit | When it runs out, the work is stopped on the computer and the Result says so |
| An offline computer | The Result says FlowDesk on that computer is not connected |
| Searches | A web search runs beside a desktop task on the same computer without disturbing it |
| The model | With the [model gateway](ROBILITYFLOW-GATEWAY.md), the FlowDesk component uses the Agent's model or the one picked on it. Without it, and always for the three earlier components, FlowDesk uses the model in the FlowDesk server's `.env` |

## If something goes wrong

| Message | What to do |
|---|---|
| "The FlowDesk server did not accept the A2A key" | Copy the computer's A2A key again from the FlowDesk admin page or menu. A new key replaces the old one |
| "The FlowDesk server at … cannot be reached" | Check FlowDesk Server, and that `flowdesk-server` is running. Test from RobilityFlow's server: `curl <address>/flowdesk/a2a/.well-known/agent-card.json` |
| "There is no FlowDesk agent at …" | FlowDesk Server points at another program. Use the FlowDesk server's own address, for example `http://localhost:2033` |
| "There is no list of agents at …" | The FlowDesk server is older than the FlowDesk component: update it and restart it |
| The FlowDesk server "no longer lists" an agent | Open **Agent**, press **Refresh list**, and choose an agent |
| "FLOWDESK_SERVER_URL variable not found." (or the key's) | Add the global variable (Step 2), or choose another one in the component |
| The components are not in the sidebar | Check `LANGFLOW_COMPONENTS_PATH` points at the folder that **holds** the `flowdesk` folder, and restart the backend. Its log names any file it could not load |
| "No module named lfx" when the components load | Your fork renamed `lfx`: see "If your fork has no `lfx` package" above |

## Earlier flows keep working

Flows that use the A2A component with FlowDesk's addresses (Step 7 of the [menu guide](ROBILITYFLOW-MENU.md)) work as
before. The components call the same three agents, with the same keys, so you can move flows over one at a time.
