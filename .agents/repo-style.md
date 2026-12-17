# Repo rules

This repository only. Not installed into other projects; the shipped guides are `docs/agents/`.

## Style

- Every agent (orchestrator and subagents) runs caveman ultra in chat, reports and notes; spawn prompts say so.
- Caveman ultra: strip articles, filler and conjunctions; fragments; no abbreviations or arrows.
- Code, commits, PRs, docs: normal prose. Security warnings and irreversible-action confirmations: normal.

## Code navigation

- Serena MCP (`.serena/project.yml`, C# language server) runs in subagents only. The main session has none.
- Subagents: Serena symbol tools first (find symbol, symbols overview, referencing symbols, replace symbol body) over whole-file Read/Grep. Read a full file only when most of it matters.
- Main session: Grep, then Read with offset/limit on `.cs`.
- Symbol lookup, references, symbol-level edits: delegate to a subagent.

## Scratch

- A `PreToolUse` hook (`scripts/hooks/Block-TmpWrites.ps1`) refuses writes to system temp; reads stay allowed.
