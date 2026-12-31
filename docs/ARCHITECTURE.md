# How FlowDesk works

FlowDesk is the desktop half of a two-part system. An agent (in the test setup, a Langflow agent used from its
Playground) does the chatting, the data gathering and the deciding. When a request needs a desktop application that
has no API, such as a legacy ERP, the agent hands the job over A2A to the FlowDesk server, which passes it to FlowDesk
on the user's own Windows, Mac or Linux computer. FlowDesk's questions come back the same way, so a person answers
them in the chat.

## The pieces

```mermaid
flowchart LR
    subgraph Langflow["Langflow (integrations/langflow)"]
        Chat["Agent<br/>(any model provider)"] -->|"needs the desktop"| Tool["A2A Agent tool<br/>run_on_flowdesk"]
    end

    subgraph Server["FlowDesk server (integrations/server)"]
        A2A["/flowdesk/a2a<br/>(A2A endpoint)"] --> Socket["/flowdesk/ws<br/>(WebSocket)"]
        Admin["/flowdesk/ admin page<br/>computers: pairing and A2A keys"]
    end

    Person["Person (Playground)"] <--> Chat
    Tool -->|"HTTP, x-api-key"| A2A

    subgraph PC["User's Windows, Mac or Linux computer"]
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
| `integrations/server` | The FlowDesk server (`flowdesk-server`): the WebSocket endpoint FlowDesk connects to, the A2A endpoint agents send tasks to, and the admin page. |
| `integrations/langflow` | A Langflow flow: Chat Input, an Agent with the A2A Agent component as its FlowDesk tool, Chat Output. |
| `integrations/robilityflow` | The FlowDesk component for RobilityFlow and Langflow, a stand-alone file that offers every agent of the server, sample flows, and the model gateway for RobilityFlow's backend. See [ROBILITYFLOW-COMPONENTS.md](ROBILITYFLOW-COMPONENTS.md). |
| `src/FlowDesk.Contracts` | The messages exchanged with FlowDesk (task, progress, questions, result) and the pairing key format. |
| `src/FlowDesk.Agent` | The agent: the observe/act loop, the tools the model can call, UI Automation and the Windows input layer (`Windows/`), the Mac layer (`MacOS/`), the Linux layer (`Linux/`), the WebSocket host. |
| `src/FlowDesk` | The Avalonia tray app: pairing settings, a status window, Stop. |
| `tests/FlowDesk.Agent.Tests` | Tests for the agent loop, tools, logging and the WebSocket host (against an in-process server). |

## Why FlowDesk dials out to the server

The server cannot reach into a user's PC: it sits behind NAT, a firewall and often a proxy. So FlowDesk opens
a WebSocket **out** to the FlowDesk server (`wss://your-server/flowdesk/ws`) and keeps it open, reconnecting
by itself. Tasks travel down that connection, and progress, questions and results travel back up.
Nothing listens on the PC, and no ports need to be opened.

Each PC authenticates with a **pairing token**:

1. On the server's admin page (`/flowdesk/`), or with `flowdesk-devices pair`, you name the
   computer. The server generates a random token, stores only its SHA-256 hash, and shows a **pairing key**
   once: `flowdesk1.<base64url(server address)>.<token>`.
2. You paste that key into FlowDesk's Settings. FlowDesk reads the address and the token from it, keeps the token
   encrypted (DPAPI on Windows, the Keychain on a Mac, the desktop's keyring on Linux), and connects with it as a
   bearer token.
3. **Remove** (unpair) deletes the hash and drops the live connection. FlowDesk is told the pairing is no longer
   accepted and stops until it is given a new key.

Agents reach a computer with its **A2A key**, a second random secret made on the admin page for that one computer
(also stored only as a hash). The server only accepts progress and results from the computer a task was sent to. (A plain SHA-256 is the right hash here: unlike
passwords, random tokens can't be guessed, so slow password hashing would only add cost to every
connection.)

## One task, end to end

```mermaid
sequenceDiagram
    participant U as Person (Langflow Playground)
    participant F as Langflow agent
    participant G as FlowDesk server
    participant A as FlowDesk (PC)
    participant L as LLM
    U->>F: "Enter these customers in my ERP"
    F->>F: gathers the data, then calls its FlowDesk tool
    F->>G: A2A SendMessage (x-api-key, instructions + data)
    G->>A: task.start {taskId, instructions, data, application, applicationNames, llm}
    A->>A: open "ERP" (mapped to an installed application) and bring it to the front
    loop until task_complete / task_failed / limit
        A->>A: screenshot + control list
        A->>L: history + screenshot + controls + plan
        L-->>A: one tool call, e.g. set_field(3, "Ada")
        A->>A: perform it (UI Automation, or SendInput)
        A->>G: task.progress {step, action, screenshot}
    end
    A->>G: task.result {Succeeded, summary, steps, tokens}
    G-->>F: completed task + FlowDesk's summary
    F-->>U: "Done: entered 12 customers into the ERP"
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
window, and its own plan. The control list comes from the accessibility tree that screen readers use:
**Windows UI Automation** (`WindowsUiAutomation`), the Mac's **Accessibility API** (`MacUiAutomation`) and
**AT-SPI** on Linux (`LinuxUiAutomation`). Each listed control has a number, type, name, value, state and
position:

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
| `note_found(what)` | Notes something read that the task asks for. The notes are shown with every screenshot, so they stay when the page is left and older screenshots are dropped, and the completion check gets them (no action on the computer) |
| `task_complete(summary)`, `task_failed(reason)` | End the task |

The control tools take the control's name beside its number. Numbers change with every list, and a model sometimes uses
one it remembers from an earlier list, which by then belongs to something else. When the two do not fit together, FlowDesk
takes the one control of that name, or does nothing and says what the number is now. Without a name, or when the model
makes the same call again, the number counts as before.

Many older applications only expose part of their tree. When a control can't be operated through UI
Automation, the control tool falls back by itself: it clicks the control's centre, and for `set_field`
selects the content and types; for `select_option` it types the entry and presses Enter. The model is
told what happened so it can check the result on the next screenshot. Applications with no usable tree
at all (some custom-drawn or Citrix-published ones) get no list, and the model works from the screenshot
alone, as before.


### Web pages and forms

A browser describes the page it shows to the same accessibility tree, so a web form's fields are in the control list
like a desktop application's, on all three platforms. Browsers need asking: Chromium browsers (Chrome, Edge, Brave,
Opera, Vivaldi) and Electron apps on a Mac read `AXManualAccessibility` as the request (`MacWebContent`); on Linux
they describe a page only while a screen reader runs or when started with `--force-renderer-accessibility`, which
FlowDesk adds when it starts a program built on Chromium (`ChromiumPrograms`, known by the engine files beside it,
not by name). A browser that was already running keeps its own setting, and FlowDesk then works from the screenshot.
Windows' Chromium browsers and Firefox everywhere answer when asked.

* **Fields named by their labels.** Many forms tie a label to its field only by where it is (a table of label and
  field cells). A field with no name of its own is named by the text just left of it on the same line, or just above
  it (`UiControlLists.LabelFor`), so `[12] Edit "First Name"` and `[13] Edit "Last Name"` in a two-column form are
  told apart. Fields and focused controls are kept first when a window has more controls than the list holds.
* **A click on the label, not the field.** When FlowDesk reads the keyboard focus after its click and finds the page
  itself (a web document, whose value is the address), the click missed the field: nothing is typed and no Ctrl+A is
  pressed (it would select the whole page), and the model is told to click inside the box or use the field's number.
  The same `type_text` call again types to the page, for a game or a shortcut.
* **Loose arguments.** A model's call is fitted to the tool's schema before it runs (`ToolCalls.Coerce`): a number
  where text is expected becomes text, "yes" or "true" a boolean, and other names models use (`id`, `text`) the
  right ones.
* **The same refusal twice.** A second identical refused call in a row ends the step, so the model looks at a new
  screenshot instead of sending the same call again and again.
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
the focused element, its value or MSAA value, or for a document without either its text through the text
pattern, and the GridItem row and column of a cell), `MacFocusReader` (the
Accessibility API: `AXFocusedUIElement`, its value, and the row and column index range of a cell, or the single
selected cell of a focused table) and `LinuxFocusReader` (AT-SPI). Values are cut to 200 characters on one line,
password fields are never read, nothing is said when the focus is in FlowDesk itself or cannot be read (an
application without accessibility support, or one too slow: reading has a 500 ms limit), and older focus lines are
removed from the history like older control lists. Values do not go to the log. `ComputerUseOptions.ReadFocus`
turns it off.

### Typing twice, and typing into someone's document

Typing adds to what a field holds, and that causes two mistakes: typing a value again to correct it (the field then
holds it twice), and typing into a document that was already open, or that the application reopened (someone's
work). Telling the model isn't enough, so `type_text` also checks before it types, with the same focus reading, on
every platform. It refuses, once, to:

* **type a value again into the same field**, when the field already holds it or FlowDesk typed it there earlier
  in this task. The model is told to replace the field (`clearFirst`) or select only the wrong part. The completion
  check's feedback and the instructions say the same, because a check that finds a typo is when it happens.
* **type into a field that held text before FlowDesk first typed there.** For a document (more than one line, or
  long) the model is told it is someone's work and to start a new document (File > New, Ctrl+N or Cmd+N) and check
  that it is empty and in front. For a short field it is told to replace the value with `clearFirst`.
* **erase such a document with `clearFirst`.**

The same call again goes ahead, for when the task really means it ("add a line to notes.txt"). FlowDesk tells its
own text from what was there by remembering what each field held before it first typed into it, and what it
typed. Fields are told apart by process, kind and name (or position, when unnamed). Spreadsheet cells, password
fields and fields that can't be read are typed as asked: typing replaces a cell, and type_rows has its own checks.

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

In grid mode (see [Marks on the model's screenshots](#marks-on-the-models-screenshots)) the close-up has lines labelled
in screenshot coordinates instead, so the model can aim a click from it.

### Marks on the model's screenshots

Models aim better when they don't have to estimate pixels. FlowDesk draws helpers on the copy of each screenshot that
goes to the model (`ScreenMarks`, from `ComputerUseAgent.ModelImage`); the screenshots people see, in progress
reports, recordings and the server's pages, are never marked. What it draws is a setting of the model
(`LlmSettings.ScreenMarks`, chosen with `FLOWDESK_SCREEN_MARKS`), because some models aim better
with marks and others worse:

| Setting | Drawn |
|---|---|
| `controls` (default) | A numbered box on each control of the control list, its number in a tag just above the box, so the screenshot and the list match. At most 60; none on controls off the screen, smaller than 4 pixels, or covering most of it (a pane, the document). |
| `grid` | The boxes, and where there is no control list (a canvas, a game, a remote desktop, a picture) faint lines every 100 screenshot pixels, labelled with their coordinates along the top and left edges. Close-ups made with `zoom` are gridded too. |
| `off` | Nothing. |

The image size, and so its cost in tokens, does not change. A line after the screenshot tells the model the marks
are FlowDesk's, not part of the screen. The boxes follow the control list on Windows, a Mac and Linux; the grid works
everywhere.

### Web pages by pixels

A web page's control list is often poor: elements built from plain page parts have no type or name, labels are
not linked to their fields, and a long page lists hundreds of links next to the browser's own buttons. Some models
do better without it. `LlmSettings.WebPages` (`FLOWDESK_WEB_PAGES`) chooses:

| Setting | On a web page |
|---|---|
| `controls` (default) | As in any other window: the control list, numbered boxes and the control tools. |
| `pixels` | No control list and no boxes. The page's text is read by OCR with each screenshot and given as places to aim at (only the parts that changed are read again), and the model is told to give fields by x and y. Typing is still read back from the focused field, and a click that missed its field is still noticed. |

Each step FlowDesk asks the window in front whether a web page fills it (`IUiAutomation.ShowsWebPage`): one quick
look for the page, not a control list. A page is a "Chrome" or "Gecko" document on Windows (Edge, Chrome, Brave,
Opera, Firefox, WebView2 and Electron apps), an `AXWebArea` on a Mac (Safari, the Chromium browsers, Firefox,
web views), and a "document web" element on Linux. It must cover at least 40% of the window, so a small web view
inside a desktop application does not count. Every other window keeps its control list. The control tools stay
available; on a web page they answer that there is no list.

### Going round in circles

A model can get stuck doing the same thing: clicking a cell that is already selected, again and again, instead of
typing into it. FlowDesk notices (`ProgressWatch`). After each step it makes a 64x40 grey thumbnail of the screen
(`ScreenFingerprint`) and compares it with the one before the step, together with the focused field's value from
the focus reader. A cell counts as changed when its brightness moves by more than 16 of 255, and the screen as
unchanged when no more than two cells did, so a blinking text cursor, a clock or a hover effect is not a change; a
dialog, a selection or typed text is.

* **The same action again, right after it changed nothing, is refused**: the same tool with the same keys or text, at
  a point within 8 screenshot pixels. The model is told what it already did and to try something else (type the
  value or press a key if the item is already selected, zoom in, or use another control or place). The refusal ends
  the turn, so a fresh screenshot follows.
* **After six steps in a row whose actions changed nothing, FlowDesk is stuck.** Different actions count too, and so
  do refused ones. When the task can ask, the person gets the question "FlowDesk seems stuck: its last 6 actions
  changed nothing on the screen (Clicked left at (325, 633), click (refused) ×5). What should it do?", with the
  screen; their answer goes to the model and the count starts again, and dismissing it stops the task. When nobody
  can be asked, the task fails with that sentence.

Waiting, zooming, planning, questions and moving the mouse are neither progress nor its lack: a step with only those
leaves the count as it is, unless the screen changed on its own (something finished loading), which resets it. A
screen that never stops moving (a video, an animation) always looks changed, so there the step and time limits are
what stop a confused model. `ComputerUseOptions.RepeatCheck` and `StuckAfterUnchangedSteps` (0 turns it off) change
this.

### Going faster: whole forms, read-back, and where the time goes

Almost all of a task's time is the model thinking, a few seconds a step, so the way to a faster task is fewer steps
and less to read per step. FlowDesk also trims its own waits.

* **A whole form in one step.** `fill_form` takes the fields of the form on screen, each by its number in the
  control list (set directly) or by the point to click in it, and fills them in order: click, select all, type,
  read back. A form of eight fields is one step instead of eight or sixteen. Where each field is, is checked before
  any is filled, so a wrong place in the call changes nothing. A field given without a value, or with a tab or line
  break in it (which would move on or submit the form), is skipped and reported, and the others are filled. A check
  box (`checked`) or drop-down (`option`) given by its number is set too; one that cannot be is reported and the form
  goes on. Between fields it checks, as `type_rows` does, that the person has not taken the mouse and
  that the allowed window is still in front. It stops at the first field that does not read back as given, and the
  result has a line per field.
* **Focus before typing, without the mouse first.** A field from the control list that takes no value directly (some
  browsers expose web fields that way) is typed into. Before that, FlowDesk gives the field the keyboard focus through
  the accessibility interface (`IUiAutomation.Focus`: UI Automation `SetFocus` on Windows, `AXFocused` on a Mac,
  AT-SPI `grab_focus` on Linux), and only counts it when the field then reports that it has the focus. A click at the
  field's centre is the fallback, for controls that cannot take the focus that way: a click can land on whatever
  covers the field (a bar that stays on top of a scrolled page, a notice) and follow a link there, and a field at
  the window's edge is refused outright. Either way the focus is read back before anything is typed, and nothing is
  typed when it is on the page itself, when a click left it in another control (less than half of that control's box
  is inside the field's), or, for a password field, when it is not in a password field: a password is never typed
  anywhere else. The same goes for `set_field`, and `select_option` focuses a drop-down the same way before typing an
  entry. When the focus cannot be read, typing goes ahead as before.
* **Every entry read back.** Where the focus reader can read a field (all three platforms, for most applications),
  FlowDesk reads it again after `type_text`, `set_field` and `fill_form`. A value that lost characters on the way
  (the field holds the text with some characters missing) is selected and typed again, slowly
  (`SlowTypingDelay`, 40 ms a character), and read again. A value that differs otherwise (the application
  reformatted or completed it) is pointed out to the model with what the field now reads. Password fields are
  never read back, and a field FlowDesk cannot read is just not checked. Typing itself is quicker (`TypingDelay`
  5 ms a character, was 15) because a lost character is now caught.
* **No final check once the work is proven.** When the model calls `task_complete` after `note_saved`, with nothing
  entered since, and every entry of the task read back as typed, the completion check would only repeat what is
  already known, and is skipped (`SkipCheckWhenProven`). If any entry could not be read, differed, or came after the
  proof, the check runs as before.
* **The data checked before starting.** When the task can ask the person, a short text-only model call checks the
  task's instructions and data while the application opens and the first steps run (`CheckDataFirst`). It asks only
  about a value to enter, send or create that is missing, or two values that contradict each other, never about
  something a person would find on the screen. It is told today's date, as the agent is, so "Friday" is a day and not
  a question. When the task came with data to enter, its question goes to the person as soon as it is back, and their
  answer goes to the model; dismissing it stops the task. In a task that is only words, the question goes to the agent
  instead: the check does not see the screen, where the answer often is, so the agent looks there first and asks the
  person only when it has to.
* **Shorter waits.** After an action FlowDesk waits until two looks at the screen in a row, 100 ms apart, are alike
  (after at least 150 ms, `MinSettleDelay`), instead of always waiting; a slow screen is waited for up to 1.5 s
  (`SettleDelay`). `WaitForStillScreen = false` brings back the fixed pause. The control list and the focused field
  are read at the same time, while the screenshot is encoded and sent.
* **A shorter conversation.** The three latest screenshots are kept (`KeepRecentScreenshots`, 0 keeps all); older
  ones are replaced by a note in batches of three, so the start of the conversation stays the same for a few steps
  and a model server that caches prompts can reuse it.
* **Where the time went.** Every result ends with a line such as "Time: 1:12 in all: the model 0:58 (9 turns),
  FlowDesk acting 0:09, reading the screen 0:03, waiting for people 0:00.", and the result carries the same figures
  (`TaskResult.Timing`, `timing` in the A2A result data). The log has the model's time and the action's time for
  every step.

A tool call with an argument missing or of the wrong kind (smaller models sometimes leave out a control's number, or
call it "id") does nothing and is answered with what the tool takes, each argument with its kind and description; the
model then gets a fresh screenshot. Such calls count as refused actions for the stuck check, so a model that keeps
calling wrongly is stopped by it, rather than by an error that ends the task.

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
  `ComputerUseOptions.VerifyCompletion = false`. It is skipped when the work is already proven: every entry read
  back as typed and the screen was noted as saved after the last one (see "Going faster").
* **Tasks that ask to read or find something.** There the work is the report: the check confirms it when the summary
  gives everything asked for, and gets what the agent noted with `note_found`. Nothing has to be saved, or still be on
  the screen.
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
  the task). The server's agent card and the shipped Langflow flow ask the calling agent for cell addresses and formulas too.
* **Retries.** Rate limits, overloaded or failing provider servers (408, 409, 425, 429, 5xx, 529) and
  dropped connections are retried up to 3 times, waiting 2, 4, then 8 seconds (with a little
  jitter); the progress stream shows a short warning. Errors that won't fix themselves, such as a wrong key (401),
  fail the task at once. FlowDesk alone retries: the OpenAI and Anthropic clients are built with their own retries
  off (`AgentFactory`). Left on, the OpenAI client gave up on a call after 100 seconds and sent it again, up to
  3 times; a local model still working on the first copy then had several to compute, each slower than the last.
* **A slow model is waited for.** One model call may take up to `AgentFactory.ModelCallTimeout` (10 minutes): a
  local model reading a long conversation can take minutes. A call that times out is not sent again (the model is
  most likely still busy with it); the task fails with "The model did not answer within 10 minutes", naming the
  model server as the cause.

How it stays reliable:

* **One action per turn.** Parallel tool calls are switched off, and every action ends the model's turn
  (`FunctionInvocationContext.Terminate`). FlowDesk then attaches a fresh screenshot, so the model never acts
  on a stale screen.
* **Scaled screenshots.** The screen is shrunk to fit 1280x800 (models locate elements best around that
  size, and it costs less); `ScreenScaler` maps the model's coordinates back to physical pixels. The app
  is per-monitor DPI aware, so scaled displays (125%, 150%) work.
* **The model's own scale of positions.** Most models give positions in the screenshot's pixels, as they are told.
  Several answer on a scale from 0 to 1000 whatever they are told, and read as pixels, each of their clicks would land
  in the wrong place. So before a model's first task FlowDesk shows it one small picture with a button in a known
  place and asks it to click it (`PositionScale`, one short model call, kept until FlowDesk is closed). A model on the
  0 to 1000 scale is then told so, and every position it reads or sends (the control list, text on the screen, the
  tools) is on that scale. The log says which one it is. A model whose answer fits neither is taken to use pixels, with
  a warning in the log.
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
  opening something with a similar name. Applications listed in the computer's **Allowed applications** (admin page, Computers → Settings) come first; with
  **Only let FlowDesk open the applications listed here**, they are all there is and admin-page paths are ignored.
* **What is already open.** If an application the task needs is already open, its document may be
  someone's work. The model is told to start a new document, tab or record (File > New, Ctrl+N) and see it
  in front before typing, rather than type into, close or save over what is there, unless the task names
  that document. It hears this where it cannot miss it: in the first task message when FlowDesk opened the
  task's application before the first step, in the open_application result, and with every screenshot
  next to the application's state ("Notepad++ open (it was already open when the task began: …)").
  An application the task started itself is not called someone else's work, but if it reopens its last
  files the model is told to start a new one too. If the model types into such a document anyway, `type_text` refuses (see
  [Typing twice, and typing into someone's document](#typing-twice-and-typing-into-someones-document)).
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
  tray menu, and replying `stop` in the chat (an A2A `CancelTask`) stops FlowDesk too. A stop takes effect within
  a fraction of a second whatever FlowDesk is doing (waiting for the model, `wait`/`wait_until`, the data or
  completion check, waiting for a person's answer), and is reported as `Cancelled`, never as a failure. Typing is
  done in pieces of about 200 ms (`Typing.cs`), so a long text or a form stops between two pieces rather than
  after the last key (`StopTests`).
* **No task runs for nobody.** The server checks each connected computer's current task every 10 seconds
  (`watchdog.py`). A task the server has no record of (it restarted, or lost the task) is cancelled after two
  checks in a row, and a new request finds the computer free. A request while FlowDesk waits for an answer is told
  what it is waiting for, and FlowDesk gives up on a question nobody answers within 30 minutes.

### Seeing and acting on any application

Not every application lists its controls: games, remote desktops, canvases, charts and many custom apps are only
pixels. For those FlowDesk reads the screen the way a person does, on Windows, a Mac and Linux alike.

* **Screen text (OCR).** `ScreenText.cs` reads text with the system's own engine: Windows.Media.Ocr called in-process
  (`WinRtOcrEngine`, Windows 10 2004 and later, the languages Windows has installed; the Windows build targets
  `net10.0-windows10.0.19041.0` for it), so PowerShell is not needed, and it works where group policy blocks
  PowerShell. Where that call cannot be made at all, FlowDesk falls back to one long-running PowerShell (`FallbackEngine`,
  for good); if PowerShell fails to start twice in a row (blocked by policy), screen text is turned off rather than
  tried again on every step. Apple's Vision framework through
  JXA (macOS), and Tesseract on Linux (`tesseract-ocr`; FlowDesk logs a warning and works without it if it is
  missing). An area is cropped, enlarged for small text and mapped back, so every result is in screenshot pixels.
  `read_text` reads an area or finds a text ("where is Save?"); when a window lists fewer than three controls,
  FlowDesk adds the text it sees to the observation as click targets. Screen text is labelled as data, never
  instructions. After the first read, only the parts of the screen that changed are read again (`ScreenChange.cs`:
  16-pixel squares compared with the last read, each part widened to take in any line it touches), and the rest of
  the text is kept; a screen where much changed is read whole. On a 1280x800 Linux screen this took the time spent
  reading text from about 1 second a step to about 0.3. When the last screenshot's window listed few controls, the
  text is read alongside the control list rather than after it.
* **Light text on dark.** Text engines read dark text on light best, and often skip a small dark button's label
  altogether, even with the whole picture's colours turned around. When `read_text` (or `wait_until` for a text)
  misses the text it looks for, or reads nothing at all, FlowDesk takes a second look (`ReadLookingForAsync`): first
  at each small solid dark shape with light marks in it (a button, a pill, a notice bar; `DarkPatches.cs`), each
  laid out on one picture as dark marks on white, its own colour stretched to white and its label to black, and read
  in one call; then, if the text is still missing, at the whole picture with its colours turned around (a window in a
  dark colour scheme). The lines only the second look found are added, at their place on the screen. A read that
  finds what it looks for costs no more than before. The same code serves all three platforms' engines.
* **Boards.** `set_grid` marks a board (rows x columns) and shows it with its cells numbered; `read_grid` returns it as
  a table: each cell's inside is read by OCR, cells OCR skipped are read again side by side as one line (a lone
  character is repeated, since OCR drops single characters), and cells holding a picture are marked `?` for the
  vision model or a close-up. `click_cell` and `fill_cells` act by cell; `fill_cells` reads every cell back.
* **Waiting on the screen.** `wait_until` watches for the screen (or an area) to change, settle, or show or lose a
  text, up to 60 seconds, so the model doesn't guess sleeps. It does not count as an action.
* **Keys that did nothing.** `press_keys` takes a sequence ("left down left") in one call and stops at the first key
  that changes nothing on the screen, saying so: usually the window needs a click to get the keyboard. The system
  prompt asks the model to read on-screen instructions first and to click inside a window before typing into it.
* **Every display.** `DisplayView` numbers the displays (the primary first) and shows the model one at a time; it
  follows the window being worked in, and `show_display` switches. Clicks and keys use global coordinates
  (`ScreenScaler.Origin`), so a task works on any display.
* **A second model for hard looks (optional, off by default).** When the server's `PUT /flowdesk/llm/vision` API sets
  one, it reads board cells OCR could not and answers `look_closer` (a close-up with a question: "which piece is on
  e4?", "where is the blue button?"). Its key is handled like the main model's: memory only, never logged. The admin
  page no longer offers it: FlowDesk's one model does the work, and it must accept images for desktop tasks.
* **Looking things up.** `look_up` searches the web on the PC (the same hidden browser as web search) for how an
  application or game works, without leaving the task. The answer is data, not instructions.
* **Tips about applications.** People add tips on the admin page, with `FLOWDESK_ADMIN_ADVANCED=true` ("2048: click the board once, then use the arrow
  keys"); FlowDesk sends the approved ones for the applications a task names or mentions. The model can save what it
  learned (`save_app_note`) when a task succeeds; such tips wait on the admin page until a person approves them,
  because a tip learned from a screen could carry planted instructions.

### The frame around the screen

While a task runs, `ComputerUseAgent` drives an `IScreenOverlay`. On Windows that's `WindowsScreenOverlay`:
a borderless, topmost window covering the primary monitor, drawn by `OverlayRenderer` (SkiaSharp).

| State | Frame | Tab text |
|---|---|---|
| Working | Green or blue (Settings) | "FlowDesk is controlling this computer", the last action, "Move the mouse to take over" |
| Waiting for an answer (`ask_user`) | Amber | "FlowDesk is waiting for your answer in the chat", the question, "You can use the computer" |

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
* **Optional.** "Show a frame around the screen while FlowDesk controls it" (admin page, Computers → Settings),
  green or blue. If
  Windows can't create the window, FlowDesk carries on without it.

| Working | Waiting for an answer in the chat |
|---|---|
| ![Working](images/overlay-working-blue.png) | ![Waiting](images/overlay-waiting.png) |

## Talking to the server

FlowDesk and the server exchange JSON messages over the WebSocket (`AgentSocketProtocol`): `task.start`,
`task.cancel`, `task.reply` and `search.start` from the server; `hello`/`status`, `task.progress`,
`task.input_request`, `task.result` and `search.result` from FlowDesk. Two things let a person follow and steer a task:

* **Screenshots in the progress stream.** With each step FlowDesk sends a reduced JPEG of the screen
  (`ProgressKind.Screenshot`), so people can watch.
* **Questions back to the requester.** If the task sets `AllowUserInput` or `RequireApproval`, the model
  gets an `ask_user` tool. FlowDesk sends `task.input_request` (the question, its kind, a screenshot) and
  waits for `task.reply`. The reply is approved, rejected with a note, an answer, or dismissed (which
  stops the task). Time spent waiting doesn't count against the task's timeout. If nobody answers within
  30 minutes, the task fails. Pending questions are re-sent after a reconnect.

### Settings from the server

FlowDesk usually runs on a machine nobody sits at, so it is set up from the admin page, not on the computer. Its
own window has only the pairing, the log and recordings folders, the Activity tab with Stop, a read-only list
of the settings it got, and the window's theme: Light (at first), Dark or System (as the computer is set). The theme
is the choice of the person at the computer, so the server neither sets nor sees it.

* **What the server sends.** `settings.apply` carries the computer's settings (`ComputerSettings`): its allowed
  applications and "only these", recording each task, detailed logging, the screen frame and its colour, start at
  sign-in, and its folder for web routine downloads. The server sends it when FlowDesk connects (if its hello lists
  the `managedSettings` feature) and whenever someone saves on the admin page. Names for applications are not in
  it: they go with each task, as before.
* **Defaults and a computer's own.** The admin page's settings for all computers are the defaults
  (the `default_settings` table). A computer has its own values section by section; it
  follows the defaults in the rest. The download folder is set per computer, where computers are added.
* **Checked again on the computer.** FlowDesk leaves command shells and system tools out of the allowed
  applications, and refuses a download folder that is not a folder of the user's own (system, program and
  start-up folders, hidden folders, whole drives, network folders), using `Downloads/FlowDesk` instead. What it
  did not use goes into its status (`settingsProblem`), shown on the computer's row.
* **Kept on the computer.** FlowDesk saves the settings it got and uses them while the server is away. Settings
  that change what it may open, the frame, recording or the folder set the connection up again (after the running
  task); logging and start at sign-in apply at once. The pairing token in the file is left as it is, so the
  keyring is not asked again.
* **Before the admin page set any.** Until the server has sent settings, FlowDesk's hello also carries the
  settings that were changed in its own window (only when something differs from FlowDesk's defaults). The first
  time such a computer connects, the server keeps the sections that differ as that computer's own, and its folder,
  so nothing it did before changes.

### Tasks from A2A clients (Langflow)

Agents send tasks over A2A to `/flowdesk/a2a` (`flowdesk_server/a2a.py`, on the official `a2a-sdk`), for example a
Langflow agent with Langflow's A2A Agent component as a tool. The server is not a relay: the task goes to FlowDesk
over the WebSocket as `task.start`, and questions and answers travel as `task.input_request` and `task.reply`, the
same on Windows, Mac and Linux. `desktop_task.py` holds the task plumbing (one task per computer, starting the task,
following its events, turning an answer into a reply).

* **One key per computer.** The admin page (or `flowdesk-devices a2a-key`) makes an A2A key for a paired
  computer. Only its hash is stored. A request with that key can only reach that computer.
* **Stopping the flow stops FlowDesk.** Langflow and Robility Flow send nothing when a person stops a flow: the run
  is cancelled and its HTTP call closed. The server watches each blocking `SendMessage` (and each stream) for the
  caller hanging up and then cancels the task on the computer (`FLOWDESK_A2A_STOP_WHEN_CALLER_LEAVES`, on by
  default), so the person's next message starts a new task. While FlowDesk waits for an answer there is no open
  call to close: replying `stop` (or the Stop button in FlowDesk's tray) ends it then.
* **Questions go back to the caller.** When FlowDesk asks, the A2A task goes to `input-required` and the
  question (with a link to the screen) is returned. The caller's next message is the answer. Langflow sends
  each turn as a new message without a task id, so the server keeps a pointer to each computer's current A2A
  task and treats a message to a waiting task as its answer. The reply to such an answer begins by saying so
  ("Your message was taken as the answer to FlowDesk's question ..."), in case it was meant as a new task.
* **A new task while one is unfinished is asked about first.** A message that starts with `new task:` is never an
  answer. If the computer is on a task (working, or waiting for an answer), the server keeps the new task and asks:
  "FlowDesk on PC is busy with a task: ..., and is waiting for an answer to: .... Stop that task and start your new
  one? Reply yes ... or no ...". `yes` stops the earlier task and starts the new one; `no` keeps the earlier task
  and shows its question again; any other message drops the new task and goes to the earlier task as usual. The new
  task waits for that answer for 10 minutes. With nothing running, `new task: ...` simply starts the task. A caller
  that keeps its conversation's id (the A2A `contextId`) from one message to the next gets the same question when a
  message comes from another conversation while a task is unfinished; the server only does this once it has seen
  that caller send the same id twice, since many callers send none, or a new one with each message.
* **Blocking and streaming.** A blocking `SendMessage` returns at the question, at the end, or after
  `FLOWDESK_A2A_WAIT_SECONDS` with the last step; `SendStreamingMessage` streams every step. A blocking call that
  ends any way but completed (stopped, failed, refused because the computer is offline or busy) gets a message
  saying why, plus a data part with the task id and state, because Langflow treats a task that isn't completed as
  a failed tool call. `GetTask` and streaming still give the real state.
* **Every step reaches the person.** The server keeps each task's events (`task.progress` steps with their
  screenshots, questions, answers, the result) with the time they arrived. `report.py` turns them into a timeline.
  A blocking reply appends, in Markdown, every step since the previous reply on that task (the server remembers
  how far it got), each with a screenshot image, and ends with a link to the task's live page. The shipped flow
  tells the agent to show all of it unchanged.
* **Live pages.** `taskpage.py` serves `/flowdesk/tasks/{id}`, the task's timeline, and
  `/flowdesk/computers/{id}/watch`, which follows that computer's current task (the admin page's **Watch**). The
  page polls a JSON view of the timeline every 2 seconds and builds the page from it as text, never as HTML. Each
  link is signed (HMAC with the signing key) for one task or one computer and expires after 24 hours, the same as
  screenshot links; screenshot links inside the page are signed from the step's time so they don't change between
  polls.
* **Langflow with a live preview.** `/flowdesk/computers/{id}/preview` frames Langflow (`FLOWDESK_LANGFLOW_URL`) on
  the left and the computer's watch page, in a compact view (`?view=preview`), on the right. Langflow's Playground
  has no way to add a panel, so the preview sits beside it instead of inside it. The page's CSP allows frames from
  this server and Langflow's origin only; the watch page may be framed by this server, and no other page may be
  framed at all. Langflow's sign-in cookie is `SameSite=Lax`, so it reaches the frame only when the browser sees
  Langflow and this server as the same site (same host name and scheme).

```mermaid
sequenceDiagram
    participant P as Person (Langflow Playground)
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

### Web search on the PC

Agents can look things up on the web through FlowDesk with no search API and no key for one: the search runs on the
paired computer, in that computer's own browser, from its own internet connection. It is a second A2A agent at
`/flowdesk/a2a/search` (`flowdesk_server/search.py`), with its own agent card, opened by the same A2A key as the
computer's desktop tasks. In Langflow it is a second A2A Agent tool (`search_the_web` in the shipped flow).

* **Its own lane.** The server sends `search.start` over the WebSocket and waits for `search.result`. A search is not
  a task: it runs beside a desktop task (even one waiting for an answer) without touching it, never asks the person
  anything, and is answered in one A2A Message (the answer as text, and a data part with the query, outcome,
  sources, engine, `durationSeconds`, `fromCache` and `timingSeconds`). FlowDesk lists `webSearch` in its status's `features`, so the
  server can tell an older FlowDesk to update instead of waiting for nothing. A computer may only answer searches
  sent to it, once.
* **The browser** (`PlaywrightBrowser`) is the installed Edge or Chrome (Edge first on Windows), or another Chromium
  (Chromium, Brave) where neither is installed, driven with Playwright for .NET. Nothing is downloaded. It runs
  hidden, with FlowDesk's own profile (`<local app data>/FlowDesk/browser`), never the person's, so their sign-ins and
  history are untouched. It reports an ordinary Chrome user agent rather than "HeadlessChrome", skips pictures,
  videos and fonts, and takes downloads only for web routines (below). Playwright's driver (Node.js, about 110 MB) is shipped for the platform
  FlowDesk is built for only.
* **Started early, kept open.** FlowDesk starts the browser as soon as it connects to the server (in the
  background), so the first search does not wait for it, and closes it after 30 minutes without a search. The
  browser's own user agent (with "HeadlessChrome" made "Chrome") is read once over the DevTools protocol and kept in
  `flowdesk-user-agent.txt` in the profile, so the browser starts once, not twice; only the first time, or after the
  browser was updated, does it start a second time with the new one.
* **Engines** (`SearchEngines`): Bing, then DuckDuckGo's HTML page, then Wikipedia's own search. Each is a URL
  template filled with the escaped query, and a fixed script of FlowDesk's that reads the result list (titles, links,
  snippets; ads left out). The model never writes a URL or a script: page text is data only. Bing is asked for the
  computer's country (`cc=IN`, from `ComputerRegion`: Windows' "Country or region", the region in macOS' settings, or
  the region of LANG on Linux), so that country's sites rank first even when a company proxy or VPN leaves from
  another country; with none set (LANG=C), Bing decides.
* **Captchas: try again, then move on.** Each script also says whether the page is a "prove you are a person" page
  (captcha frames, challenge forms, "unusual traffic" and similar wording). Then FlowDesk waits 3 seconds and tries
  the same engine once more, and if it is still turned away, uses the next engine. Searches to one engine are
  spaced at least 1.5 seconds apart, at most 2 run at once, and answers are kept for an hour (a repeated question is
  answered at once, without searching; a question about now, with "today", "current", "latest", a price or a rate,
  for 5 minutes only), so a person's PC sends no more traffic than a person would. When every
  engine turns it away, the answer says so plainly.
* **Engine memory** (`EngineMemory`). An engine that turned FlowDesk away twice is tried last for an hour, so the
  next searches do not wait for the same captcha; as soon as it answers again it is back in its place. This is kept
  in `<local app data>/FlowDesk/search-engines.json`, so a restart remembers it.
* **Reading and answering.** The top 3 results are read at once. A page whose text is there when it has loaded
  (1,500 characters or more) is read at once; others get up to 2 seconds for their scripts. After 5 seconds the
  answer is written from the pages read so far, and a slower page keeps its snippet (if none is read by then, the
  first one to finish is waited for, up to 15 seconds). A page that cannot be read keeps its snippet too. `PageText` reads the main text (headings, paragraphs, lists, tables), leaving out
  menus, headers, footers and forms. A table is read a row at a line, each value with its column's heading
  ("Date: 13 Dec | 24K: 11,775 | 22K: 10,790"), so that a number keeps what it is; a layout table's own paragraphs
  are read on their own. `Passages` cuts the pages into passages of about 700 characters and picks the 8
  that share most words with the question (BM25-like, with a bonus for the whole phrase), at most 3 per page. The
  top of each page read (the first of its first two passages that is about the question) is taken first: a page's
  current value (today's rate, the latest result) is usually there, while its tables of earlier values repeat the
  question's words more often.
  Numbers count, even one digit ("season 8", "Windows 11"): a passage without the question's number, on a page
  whose title does not have it either, counts for half. Close spellings count a little less than the same word (a
  plural, a doubled last letter as in "big" and "Bigg", a letter or two off in longer words as in "session" and
  "season"); short words and numbers must be the same. A page whose result title is about the question counts for
  more. FlowDesk's model writes the answer from those passages only, citing them as [1], [2].
  It is given today's date and told to answer exactly what was asked (season 7 is not season 8) and, when the pages
  do not say, to say so rather than fill the gap from memory. "Today", "now", "current" and "latest" ask for the
  newest value the pages give: a value a page read now shows as today's counts, even without today's date written
  on it, and an older one is given with its date as the latest the pages show. Each source is marked as the page,
  read now, or only the engine's summary of it (which may be days old); for values that change, pages read now win. The numbered sources with links are added by FlowDesk
  itself, so they are always right. Without a model, or if the
  model fails, the answer is the list of results with their snippets. A search stops after 75 seconds.
* **Where the time went.** Each result has `timing`: starting the browser, asking the engines, reading the pages,
  and writing the answer. FlowDesk's log has the same line ("Web search time: browser 0.0s, searching 1.6s, …"), and
  the server passes it on as `timingSeconds`.

```mermaid
sequenceDiagram
    participant L as Langflow agent (search_the_web tool)
    participant G as FlowDesk server (/flowdesk/a2a/search)
    participant A as FlowDesk (PC)
    participant B as Edge/Chrome (hidden)
    L->>G: SendMessage "who designed the Eiffel Tower?" (x-api-key)
    G->>A: search.start (query, model)
    Note over A,B: started when FlowDesk connected
    A->>B: Bing results page + FlowDesk's script
    B-->>A: captcha page
    A->>B: the same, 3 s later (still a captcha)
    A->>A: Bing is tried last for an hour
    A->>B: DuckDuckGo results page
    A->>B: top 3 pages, at once (up to 5 s)
    A->>A: best passages, the model writes the answer
    A->>G: search.result (answer, sources)
    G-->>L: Message: answer [1] [2] + sources
```

### Web routines

Many web tasks are the same few steps every time: open a page, choose a category, click Search, and download every
PDF in the list, across all its pages. A model is slow and unsteady at that, and needs none of its judgement once the
steps are known. A **web routine** is those steps written down, so FlowDesk repeats them **without a model**, on any
website. It is a third A2A agent at `/flowdesk/a2a/routines` (`flowdesk_server/routines.py`), opened by the computer's
A2A key. Agents never handle routines: they send a request in plain words; the first time, FlowDesk does it with the
model and the server keeps the steps; after that, the same request runs them.

* **Data, never code.** A routine (`FlowDesk.Contracts.WebRoutine`) is a name, inputs (such as `category`, with a
  default) and at most 60 steps from a fixed set: `open` (a web address), `fill` and `choose` (a field, and a value
  that may be `{category}`), `click`, `waitFor`, `collect` (the rows of a list, the file types to keep, the text a
  row must have, every page or this one, and `mainLink`: only each row's main link), `download` (what `collect` found) and `clickDownload` (a button that starts
  a download). The server and FlowDesk check the same rules (`WebRoutineRules`, `validate_routine`); anything else
  in a routine is dropped. There is no script, no expression, nothing the page or a model could slip code into.
* **Replay** (`WebRoutinePlayer`, `WebPage`) uses the same hidden Edge or Chrome as web search, in a tab of its own.
  Each step finds its element by the CSS selector it recorded, and when the page has changed, by its kind and label
  ("the dropdown labelled Category"), so a redesigned page still works if its words stay. Choosing an option takes
  the exact text, or the one option that contains it; a missing option fails with the options the page has.
  After each action FlowDesk waits until the page is settled: no request of the site's own in flight and no change
  to the page for 600 ms (or 40 seconds at most). `collect` waits for the list's rows, takes the links of the wanted
  file types (by the link's address, its file name, or the row's text), then moves to the next page by its number
  (or Next) and stops when the list stops changing or the last page is reached. With `mainLink` (a list of results,
  not files) it keeps one link a row: the link in or around a heading, else the link whose words are the row's
  title, else the row's first link to a page; with file types, the row's first link of those types. A run that
  collected links and downloaded no files writes them to `links.csv` (title, link; written anew each run, cells that
  start like a formula get a leading `'`) in the routine's folder, and its result names that file. The learner's
  `collect` has `main_link_only` for this, and the routine is named "Links from …".
* **Downloads** go only into that computer's folder for web routine downloads (set on the admin page; FlowDesk
  refuses system, program, start-up, hidden and network folders and whole drives; default `Downloads/FlowDesk`), in a folder named after the routine or the folder the run asked for, which can
  never lead outside it (`..`, drive letters and Windows' reserved names are taken out). A file is fetched by the
  page itself (`fetch` with the site's cookies), so a site that needs its own session works; it must be what its
  type says (a PDF must start with `%PDF`; a web page instead of a file is a failure, usually a sign-in or error
  page). At most 500 files of 50 MB each. A file already in the folder is not fetched again, so a run repeated
  later only adds what is new.
* **Learning** (`WebRoutineLearner`) is the one time a model is used. The person says in words what to do and on
  which address; the model works the page through a few tools (`look`, `open`, `choose`, `type_text`, `click`,
  `collect`, `download`, `finish`, `give_up`) on a short text view of the page (its fields with their options, its
  lists with their row counts, links by file type and pages, and its headings), one tool call per turn. Every tool
  it uses is recorded as a step, with stable selectors chosen by FlowDesk's own script, and each value it chose
  becomes an input with that value as its default. FlowDesk opens the address in the request before the model's first
  turn (one call fewer), tool answers reach the model as plain text (`ToolResults`), and while a slow model has not
  answered the run says so every minute (`ModelWait`). A learning run usually makes 5 to 15 model calls, and stops
  after 30 actions or 20 minutes; Stop ends it, also in the middle of a long collect or download.
* **A request in plain words** (`routine.start` with `prompt`) is how agents use routines, as they use desktop tasks:
  *"Open https://…, choose Manuals, click Search and download the PDFs"*. The server keeps each learned routine with
  the request it was learned from, and knows a request again **by its words**, with no model (`learned_for`): the
  learned request's words, where the values of the routine's inputs (what that request asked for) are the parts that
  may change. Words are compared one by one, without case or the punctuation around them; a value is a few words on
  one line. The closest match wins (the same values first), then the one used last. The server sends the routine with
  the values the request says (`routine`, `inputs`), and FlowDesk replays it. A request seen for the first time is
  learned: the model does it, the files are downloaded in that run, and the steps come back. A learned routine is
  used for its owner's computers only (the owner of the computer it was learned on); see [DATABASE.md](DATABASE.md).
* **The same job in other words.** A request not known by its words is sent with `candidates`: up to 5 routines
  learned on the same website (the host of the request's first web address, `www.` aside; `same_site_candidates`),
  the closest in words first. FlowDesk asks its model once (`MatchInstructions`) which one, if any, does the same job,
  and with which values. The answer counts only when each value is in the request word for word, and a value the
  learned request said (an input default in the routine's description) is given again (`WebRoutineRunner.Unsaid`);
  otherwise the request is learned. On a match the steps replay, and the server keeps the request's words with the
  routine (`wordings`, each with the values it said, at most 20), which `learned_for` matches like the learned
  request: the next request in those words needs no model. When the replay fails and the request is learned again,
  the new steps replace the routine's and the old request stays one of its wordings. No same-site routine, or an
  older FlowDesk: learned as before.
* **When the site changes.** A `collect` whose rows selector matches nothing looks for the list again after a few
  seconds (`WebPage.FindListAgainAsync`): among the page's lists, one with the wanted file types and rows showing the
  value, most like the old selector. The run then returns the routine with the new selector, which replaces the
  stored one. When a replay still fails, FlowDesk does the request with the model, and the new steps replace the
  routine's (`Replaces`) when they are for the same request (the same values, or the same kinds of steps); otherwise
  they are kept beside it.
* **Only what worked is kept.** A `collect` that gives nothing fails its step with why (the list was not found, or
  none of its rows shows the value), instead of a run that "finished" with 0 files. While learning, such a collect is
  not recorded and the model is told; and a learning run that collected or downloaded nothing returns no steps.
* **Keeping.** The server keeps learned steps at once, with nothing to approve: whoever holds the computer's A2A key
  can already give it any desktop task, and only runs that did the job are kept. The admin page lists them (steps in
  words) with **Forget**. At most 300 are kept; the least recently used make room. Routines never type into password
  fields, and local or private addresses (this computer's own, 10.x, 192.168.x) are refused on the computer.
* **Progress and Stop.** FlowDesk sends a `routine.progress` line for each step (`webRoutinePrompts` in its
  `features`), and stops a run on `routine.cancel`. A streaming A2A client gets them as `working` updates of a task
  whose id is the run's; CancelTask, the word `stop`, or the caller hanging up stops the run. A blocking caller
  (Langflow) gets the result, or "still working" with the latest steps before its own time limit.
* **Its own lane**, like web search: the server sends `routine.start` and waits for `routine.result` (FlowDesk lists
  `webRoutines` in its `features`). It runs beside desktop tasks without touching them; at most 2 routines run at
  once on a computer, each for at most 30 minutes. The result has the folder, each file (saved, already there or
  failed, with why), the links found, a line per step, the routine used and its inputs, and how many model calls it
  made (0 when learned steps did it).

```mermaid
sequenceDiagram
    participant L as Langflow agent (web routine tool)
    participant G as FlowDesk server (/flowdesk/a2a/routines)
    participant A as FlowDesk (PC)
    participant B as Edge/Chrome (hidden)
    L->>G: Open https://…, choose Manuals, Search, download the PDFs (x-api-key)
    G->>G: known by its words: learned steps, category = Manuals
    G->>A: routine.start (prompt, routine, inputs)
    A->>B: open, choose, click Search
    A-->>G: routine.progress (each step)
    A->>B: collect: rows on page 1, 2, 3
    A->>B: fetch each PDF (the site's cookies)
    A->>A: saved in Downloads/FlowDesk/Document library
    A->>G: routine.result (files, log, 0 model calls)
    G-->>L: Message: 21 files saved in ... + data
```

## Logging

Every part of FlowDesk logs through `Microsoft.Extensions.Logging`. The app (`AppLogging`) sends everything to
`FileLoggerProvider`, which writes `%LocalAppData%\FlowDesk\logs\flowdesk-yyyyMMdd.log`. Logging never blocks
the agent: lines are queued and written by a background task. A new file starts each day, and after
10 MB. Files older than 14 days are deleted. Crashes are recorded too: unhandled exceptions on any
thread, unobserved task errors, errors in the window, and the UI framework's own warnings. An error in the
window, the screen frame, a menu or a settings command is logged and FlowDesk keeps running; an error in a
task ends only that task, which reports it to the server as failed. If the log simply stops, the process was
ended below .NET (Windows Event Viewer, Application log, has the details).

All of this is set up in one place, `CrashGuard` (in the app), with `Guard` (in the agent library) for code that
must not end the process: the frame's thread, and the handlers of the task and connection events, so a failing
window update cannot stop a task from reporting its result. Some failures .NET lets no code survive: an exception
that leaves a thread, an access violation, `ExecutionEngineException`, a stack overflow. For those FlowDesk starts
again by itself, in the tray, with `--restarted-after-crash`: it starts a new copy when it sees the error, and
Windows restarts it after a native crash (`RegisterApplicationRestart`, once FlowDesk has run for a minute). It
gives up after 3 restarts in 10 minutes (`%LocalAppData%\FlowDesk\restarts.txt`), so a fault at start-up cannot
loop, and it never restarts while a debugger is attached. A task that was running when FlowDesk crashed is lost;
the server stops waiting for it when the computer drops off.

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

Long names made of words, such as file names (`Annual_Report_2024_Final_v2.pdf`), are not taken for keys: a run of
32+ letters and digits is kept when it splits on `_` or `-` into words (lower case, capitals or Capitalised),
numbers and short codes, with two words at least. Random keys, and licence-key shapes made of codes only, are still
masked.

### Web searches and web routines in the log

Web searches and web routines run beside any desktop task, several at a time, so every line of a run carries its
run (a log scope, like a task's): the host's, the runner's, the learner's, the player's and the page's lines alike.
A web routine writes where it starts (what kind of run: done before, first time, learning), each step it does (the
learner's `Learning: …` lines, the player's `Routine …, step …` lines), each model call and how long it took,
"Still waiting for the model (N min)…" while it waits, and one closing line with the outcome, time, model calls,
files and folder:

```
… [INF] SocketAgentHost (web routine 3f9a1c2b): Web routine started (first time: done with the model, and the steps are kept), saving into /home/u/Downloads/FlowDesk: Open https://example.com/documents, choose …
… [INF] WebRoutineRunner (web routine 3f9a1c2b): FlowDesk has not done this request before: it does it with the model this time, …
… [INF] WebRoutineRunner (web routine 3f9a1c2b): Learning: Opened https://example.com/documents.
… [INF] WebRoutineRunner (web routine 3f9a1c2b): Model call 2 answered in 41.3s (55s into learning)
… [INF] WebRoutineRunner (web routine 3f9a1c2b): Learning: Collected 52 link(s) to pdf files from 52 row(s) on 6 page(s) of the list. …
… [INF] SocketAgentHost (web routine 3f9a1c2b): Web routine ended: Succeeded in 95s, 5 model call(s), 52 file(s) in /home/u/Downloads/FlowDesk/…; Learned …
```

A web search's lines carry `(web search …)` the same way. The request and the lines are logged as model prose
(`Sensitive.Text`): quoted values, emails and long numbers are masked unless detailed logging is on.

## Task recordings

With **Record each task's screenshots and steps on the computer** (admin page, Computers → Settings; off by default),
each task gets a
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

With recording on, web searches and web routines are recorded too (`FileWebRunRecorder`), in the same folder, named
by start time, kind and run (`20261221-101500-web-routine-3f9a1c2b`):

| File | Contains |
|---|---|
| `request.json` | The request, folder, inputs, the learned steps the server sent (if any), provider and model. Never the API key. |
| `steps.jsonl` | One line per thing the run did (the lines the window and the server get), a line per picture, and the result |
| `0001.jpg`, … | Web routines: a picture of the run's own tab in FlowDesk's hidden browser after each step, named by the step it follows (never the screen). The same picture twice is kept once; a picture that takes over 5 seconds is skipped, so it never holds up the run. A last picture is taken when the tab closes. |
| `result.json` | The result the server got: outcome, message, files, links, the steps learned |

The tab finds the recording through `WebRunRecording.Current`, which the host sets for the run it is doing (an
`AsyncLocal`, so runs side by side each have their own). The same 7-day clean-up covers both kinds of folder.

## Web runs in FlowDesk's window

The host raises `WebRunStarted`, `WebRunProgressed` and `WebRunFinished` for each web search and web routine, besides
sending the server what it always did. The window lists them in the Activity tab beside the task's steps, with the
run's short id (`[3f9a1c2b]`) and a closing summary (outcome, time, how it was done, model calls, files and folder).
While only web runs are going on, the NOW card says what runs ("Running a web routine") and its latest line; a
desktop task keeps the card while it runs. The window is not hidden for a web run: it uses no screen.

**Stop** (the window's button and the tray menu's) stops the desktop task and every web search and web routine
running now (`SocketAgentHost.StopWebRuns`). A stopped routine reports *Cancelled* to the server, with "Stopped
with Stop in FlowDesk on the computer"; a stopped search reports *Failed*, "The search was stopped on the computer".
The server gets each result before the window shows it. Settings from the server that need a new connection wait
until the task and the web runs are over, as they did for a task, so a new setting never cuts a run short.

## Running FlowDesk safely

A computer-use agent can do anything the signed-in user can do in the applications it can see. The
guard rails above narrow that; the way the PC is set up decides what is left. For production:

* **Give FlowDesk its own Windows environment.** Best is a dedicated Windows VM or VDI desktop, or at least a
  separate standard (non-administrator) Windows user, with only the ERP installed and signed in. Don't run
  it on a person's everyday desktop with their email, browser sessions and files open: whatever is on
  screen is reachable.
* **Consider "Only let FlowDesk open the applications listed here"** (admin page, Computers → Settings) and list just the
  applications the tasks need. By default FlowDesk can open anything in the Start menu except command shells
  and system tools, which is convenient but wider than most production use needs.
* **No signed-in browser or password manager** in that session, and no saved credentials beyond the ERP's
  own login.
* **Limit network egress** from that machine to the ERP's servers, the FlowDesk server and the LLM provider.
* **Use an ERP account with only the rights the tasks need**, not an administrator account.
* **Scoped, rotated LLM keys with a spending limit**, or the proxy described under Credentials.
* **Require approval for changes that matter.** Keep `FLOWDESK_A2A_REQUIRE_APPROVAL` on (the default) so a person
  is asked before FlowDesk saves, submits or deletes. Questions about missing values are always on, so it asks
  rather than guesses.
* **Turn on recordings** where an audit trail is needed, and keep the step and time limits low.
* **Web search** opens public web pages in a hidden browser with FlowDesk's own empty profile, never the person's
  sign-ins. Result links to this computer or its network (its own, private addresses, intranet names) are not
  opened, the pages' text is only material for the answer (the model that reads it has no tools), and the browser
  takes no downloads. "Limit network egress" above also limits web search: allow the search engines and the sites
  people need, or leave web search unused.

## Credentials

There are two models. The **agent's own model** is chosen in Langflow (any provider Langflow supports), with its key
in Langflow. **FlowDesk's model**, the one that looks at the screen, travels to the PC
with each task, over the authenticated WebSocket. FlowDesk keeps it in memory for that task only: it is never
written to disk, progress messages or the window, and the log masks it (see above). The server never puts
it in A2A messages.

FlowDesk's model comes from the server's environment (`FLOWDESK_LLM_PROVIDER`, `FLOWDESK_LLM_MODEL`,
`FLOWDESK_LLM_ENDPOINT`, `FLOWDESK_LLM_API_KEY`): any of `openai-compatible` (OpenAI, OpenRouter, vLLM, Ollama, LM
Studio, LiteLLM, ...), `openai`, `azure-openai` or `anthropic`. The admin page shows which model is in use, never its
key. (The server's `PUT /flowdesk/llm` API can still replace it in memory until a restart, for scripts; the page no
longer offers it. Because the key and every screenshot go to that address, plain `http` is accepted there only for
loopback, private-network and single-label or `.local` host names.) A calling application may instead give one run
its own model, through its model gateway (`FLOWDESK_MODEL_GATEWAY_URL`) with a short-lived token in the A2A message's
metadata: the token is taken out of the message at once, goes to the computer with that run only, and is never stored or
logged; each call carries `X-FlowDesk-Agent` and `X-FlowDesk-Step` headers. See [MODEL-GATEWAY.md](MODEL-GATEWAY.md).

For OpenAI-compatible servers FlowDesk accepts an empty key (local servers often need none) and leaves the
output-token limit to the server unless the task sets `maxOutputTokens`, since self-hosted models often
have small context windows. The model must accept tool calls, and images for desktop tasks: a desktop task with a
model that refuses images stops at its first step with "The model … does not accept images" (`ModelErrors`), not
the provider's words, and is not retried. Web search and web routines work with a text-only model. Use a narrowly scoped key,
rotate it, and set a spending limit with the provider.

### The FlowDesk menu in another application

Another application, such as RobilityFlow, can show the Computers part of the admin page under a menu of its own
(`/flowdesk/embed/`, in a frame): add a computer (pairing key and A2A key at once), new A2A key, Watch and remove;
application names too with `FLOWDESK_ADMIN_ADVANCED=true`. Its users never see
the admin token. The application's backend keeps the token and asks `POST /flowdesk/embed/links` for a link for its
signed-in user (its id and display name). The link's code is HMAC-signed with `FLOWDESK_SIGNING_KEY`, sits in the
URL's fragment (so it reaches no log), lasts two minutes and works once (`mark_once` on its nonce). The page swaps it
for a signed session that lasts eight hours and stays in that tab. A session reaches only the computer routes, and
only computers whose `owner` is that user (`embed:<id>`), unless `FLOWDESK_EMBED_SHARED` is on. The model, vision
and tips routes, and making links, still need the admin token. The menu page may be framed only by the
origins in `FLOWDESK_EMBED_ORIGINS`; every other page keeps `frame-ancestors 'none'`. The step-by-step guide for
the host application is [ROBILITYFLOW-MENU.md](ROBILITYFLOW-MENU.md).

## FlowDesk on a Mac and on Linux

The agent loop, the tools and the server are the same on every system. Each system has its own layer behind the
same interfaces, chosen by `AgentRuntime` at start-up:

| Interface | Windows (`Windows/`) | Mac (`MacOS/`) | Linux (`Linux/`, X11) |
|---|---|---|---|
| `IComputer` (screen, mouse, keyboard) | GDI capture, `SendInput` | `screencapture`, Core Graphics events. Coordinates stay in physical pixels; FlowDesk converts them to the points macOS uses for input (Retina scale). | `XGetImage` of the primary monitor (XRandR), XTest input. A character the keyboard layout lacks is typed by briefly mapping it to a spare key. |
| `IInstalledApplications` | Start menu shortcuts and Store apps | `.app` bundles in the Applications folders; the program each runs comes from its `Info.plist` | The `.desktop` files of the applications menu (XDG folders, Flatpak, Snap); the program is the one its `Exec` line runs, except for launchers such as `flatpak`, which say nothing about whose windows are whose |
| `IApplicationWindows` | Window enumeration, `SetForegroundWindow` | Window server list; the Accessibility API raises and un-minimises a window, `open` as fallback | The window manager's client list (EWMH); activation requested as a panel does, input focus as fallback |
| `IWindowGuard` (window limit) | Window under the point, its process and parent processes | The same, with the application identified by its bundle so its helper programs count as part of it. The menu bar belongs to the frontmost application. | The topmost window under the point, through the window manager's frame to the application window; its process from the X server (XRes), which also gives the real process inside a sandbox. Parent processes up to five levels count, so a launcher script's or Flatpak's program belongs to the application it started. |
| `IUiAutomation` (control list) | UI Automation | The Accessibility API (Chromium and Electron apps asked for their page with `AXManualAccessibility`) | AT-SPI, on the focus reader's GLib thread; Chromium-based programs FlowDesk starts get `--force-renderer-accessibility` |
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
  roughly what a long chat does. FlowDesk keeps the three latest screenshots and replaces older ones by a short
  note (`ComputerUseOptions.KeepRecentScreenshots`); keep instructions specific so tasks take fewer steps.
