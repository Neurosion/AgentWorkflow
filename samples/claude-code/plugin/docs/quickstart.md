# Quickstart

Zero to running, no jargon. Read this before anything else.

For "what is this and why" (no setup): [overview](overview.md).
For everything this doc skips: [user guide](user-guide.md).

## What you're setting up

```mermaid
flowchart LR
    A["📓 Obsidian\n(your notes app)"] <--> B["🖥️ AgentWorkflow\nserver"]
    B <--> C["🤖 Claude Code\n(your AI agent)"]
```

Three things, wired together:

| Piece | What it is | You already have it? |
|---|---|---|
| 📓 **Obsidian** | Notes app. Your work items live here as plain notes. | Install it if not: [obsidian.md](https://obsidian.md) |
| 🔌 **Local REST API plugin** | Obsidian plugin. Lets the server read/write your notes. | Community plugin, install from inside Obsidian |
| 🖥️ **AgentWorkflow server** | The rulebook enforcer. Checks every move an agent makes. | This repo |
| 🤖 **Claude Code** | The agent that does the work. | You're using it right now |

## Before you start — 3 things you need

1. **Obsidian is open**, with the **Local REST API** plugin installed and turned on.
   (Obsidian → Settings → Community plugins → search "Local REST API" → install → enable.)
2. **A vault** (a folder of notes) you're OK using for this — start with a
   throwaway one, not your real notes, until you trust this.
3. **This repo** (AgentWorkflow) cloned somewhere on your machine.

That's it. Everything else, the setup below finds or asks for.

## Setup — 2 commands

```mermaid
flowchart TD
    A["1️⃣ Start a Claude Code session\nwith --plugin-dir pointed at this repo"] --> B["2️⃣ Say: set up AgentWorkflow"]
    B --> C["🔍 It looks for your API key\n+ certificate on its own"]
    C --> D{"Found everything?"}
    D -- "no" --> E["🙋 It asks you\n(only for what's missing)"]
    D -- "yes" --> F["📝 Saves your answers\nto a .env file"]
    E --> F
    F --> G["📊 Shows you a diagram\nof the workflow it picked"]
    G --> H["✅ Done — server is ready"]
```

**Command 1** — open a terminal in the project you want AgentWorkflow
running in, then run (swap in the real path to where you cloned this
repo):

```
claude --plugin-dir /path/to/AgentWorkflow/samples/claude-code/plugin
```

**Command 2** — once Claude Code opens, just type:

```
set up AgentWorkflow
```

Answer whatever it asks (vault folder, which workflow file to use).
It handles the rest — finding your API key, the security certificate,
writing config, showing you a picture of the workflow so you can
confirm it's the right one.

⚠️ Run Command 1 every time you start a new session in this project —
it's not a permanent install, nothing gets copied to your machine.

## What "it's working" looks like

Ask Claude Code (in the same session): **"show me the board"**.

You should see a list of cards (work items) and columns (stages), even
if it's empty. If instead you get a connection error, Obsidian or its
plugin probably isn't running — check that first.

## What happens after setup

```mermaid
flowchart LR
    A["📥 New work item"] --> B["🤖 Agent claims it"]
    B --> C["✅ Agent finishes it,\nrules double-check"]
    C --> D["👀 Someone reviews\n(another agent or you)"]
    D -- "good" --> E["🎉 Done"]
    D -- "problem found" --> B
```

The rulebook (a YAML file) decides what's allowed. Agents can't skip
steps, approve their own work, or mark something done without proof.
Full explanation, no setup needed: [overview](overview.md).

## If something goes wrong

| Symptom | Likely cause | Fix |
|---|---|---|
| "store-unavailable" error | Obsidian or the plugin isn't running, or wrong URL/key | Open Obsidian, check the plugin is enabled, re-run setup |
| Setup can't find your API key | Plugin config is in an unusual spot, or vault path is wrong | Open Obsidian → Settings → Local REST API, copy the key, give it to the skill when asked |
| "rejected" error on a move | You (or the agent) tried something the rulebook doesn't allow | Not a bug — check what moves are legal from here: ask "what can I do with this card" |

More detail than you probably need: [user guide → troubleshooting](user-guide.md#troubleshooting).
