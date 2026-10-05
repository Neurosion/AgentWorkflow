# AgentWorkflow

C# stdio MCP server that enforces a YAML-defined kanban workflow over work items stored as Obsidian notes (Local REST API plugin). One server process per role; agents move work only through its tools.

## Why

- **Rules, not trust** — an agent can't just say it's done. Every move is checked against the rulebook, and a bad move is refused with every reason at once, before anything is written.
- **One shared source of truth** — nothing is remembered in memory between calls; every check re-reads the actual notes, the same notes a human can open and read.
- **Rulebook is a document** — the columns, moves, roles, and requirements all live in one YAML file. Changing the process means editing that file, not the program.

## Features

- **Card types** — stories, tasks, findings, reviews, flags, or any type you define, each with its own columns and its own parent/child rules.
- **Fair claiming** — when an agent asks for work, it gets the right next card (already holds it, assigned to it, next in line, priority, then oldest first) and only if that card is actually ready.
- **Checked completion** — finishing a card means passing a checklist: did it produce what was required, is a human decision needed first, does it create the right follow-on cards, does finishing it also move its parent forward.
- **Whole plans in one go** — a role submits one list of new cards of any allowed type, gives each a local key, and links them by key (`"@key"`, or `{@key}` in text); the server creates and links them all, or refuses with the offending entry named. See [user guide](docs/user-guide.md) (`items`).
- **Questions and flags** — an agent can pause a card and ask a human a question, or raise a concern on a card without stopping anyone else's work.
- **Per-role toolset** — each role only sees the tools its job actually needs; nothing extra is exposed.
- **Guardrail on file edits** — an agent can only edit files inside the card it currently holds; anything else is blocked automatically.
- **Status at a glance** — one command for the whole board, one for a single card's full story, either as text or a diagram.
- **Safe writes** — every change to a card goes through a checked, reversible write path; nothing overwrites a note outright.

## Quick start

```sh
dotnet build && dotnet test
dotnet build src/AgentWorkflow.Mcp -c Release
```

Run the server (Obsidian + Local REST API plugin running):

```sh
export Workflows__default__Path=$PWD/samples/kanban.basic.workflow.yaml
export Obsidian__ApiKey=<plugin key> Obsidian__NotesFolder="Work Items"
export Session__TokenSecret=<shared HMAC secret>
dotnet src/AgentWorkflow.Mcp/bin/Release/net10.0/AgentWorkflow.Mcp.dll
```

Mint a token per persona (one process serves every persona; the token, not launch args, carries role/actor):

```sh
dotnet src/AgentWorkflow.Mcp/bin/Release/net10.0/AgentWorkflow.Mcp.dll mint-token --workflow default --role dev --actor dev-1
```

That's a from-source run for local iteration on this repo. Prefer the packaged tool: `scripts/pack-local.ps1` packs to a local NuGet feed, then `dnx AgentWorkflow.Mcp --prerelease --add-source <feed> --yes`, so builds here never lock a running server; see [user guide](docs/user-guide.md#setup).

Claude Code: copy `samples/claude-code/mcp.json` → `.mcp.json` and `settings.json` → `.claude/settings.json`, fill paths/thumbprint; details in [user guide](docs/user-guide.md#setup).

## Status and limits

- **Test on a throwaway vault first** — run the checks in `samples/claude-code/README.md` against a scratch vault before pointing this at real work.
- **Old notes are read-only** — notes from before this system (no `type` field) can be read but not written until they're migrated.
- **One agent session per role for now** — running several roles as sub-agents inside one session isn't verified safe yet; use a separate session per role.
- **A few human-only moves need a workaround** — a small set of moves that only a human can make (e.g. marking a finding "won't fix") currently need the item claimed first; direct fix planned.

## Docs

- [Quickstart](docs/quickstart.md): zero to running, no jargon, for users and low-effort agents alike.
- [Overview](docs/overview.md): what this is and how it works, no jargon.
- [User guide](docs/user-guide.md): concepts, setup, workflow YAML, operations, troubleshooting.
- [Workflow cookbook](docs/workflow-cookbook.md): one tested sample per feature, plus a guide for AI assistants building workflows.
- [Agent instructions](docs/agent-instructions.md): agent loop, per-tool reference, CLAUDE.md block.
- [Developer guide](docs/dev-guide.md): architecture, flows, extending, testing.
- Spec: `docs/work-items/AGENTWF-US-001.md`. Status: `docs/checkpoints/CHECKPOINT.md`.
