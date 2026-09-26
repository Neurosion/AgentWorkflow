# Running against a real vault

Workflow server: reads plus enforced writes (claim, submit, flags, decisions). One server entry per role. Run the F-9 live checks (`samples/claude-code/README.md`) on a scratch vault before pointing it at a real one.

## Settings

Sources, later wins: `appsettings.json` next to the server binary (never the working directory: a planted file there could redirect the store and leak the key), env vars (`__` = `:`), command line.

| Key | Env var | Notes |
|---|---|---|
| `role` | — | `--role <role>`. Must be a role the definition names; not `rollup`. |
| `actor` | — | `--actor <id>`. Lease owner identity; 1–64 of `A-Z a-z 0-9 . _ -`. |
| `Obsidian:BaseAddress` | `Obsidian__BaseAddress` | Local REST API plugin, e.g. `https://127.0.0.1:27124/`. Trailing `/`. https (http only for loopback). |
| `Obsidian:ApiKey` | `Obsidian__ApiKey` | Plugin API key. Keep in env, not in files. |
| `Obsidian:CertificateThumbprint` | `Obsidian__CertificateThumbprint` | SHA-256 hex of the plugin's self-signed cert. Unset = normal chain validation. |
| `Obsidian:NotesFolder` | `Obsidian__NotesFolder` | Vault-relative folder holding item notes; empty = vault root. |
| `Workflow:Path` | `Workflow__Path` | Definition YAML. Relative to the working directory; prefer absolute. |
| `Hierarchy:MaxDepth` | `Hierarchy__MaxDepth` | Ancestor walk limit, default 8, ≥ 1. |
| `LegacyReading:TypeByIdPattern` | `LegacyReading__TypeByIdPattern__0__Pattern`, `…__0__Type` | Legacy notes (no `type`): id regex → type. |

Relation kinds the reader follows come from the definition's stage outputs; no config needed.

Thumbprint:

```sh
openssl s_client -connect 127.0.0.1:27124 </dev/null 2>/dev/null \
  | openssl x509 -noout -fingerprint -sha256 | cut -d= -f2 | tr -d :
```

Startup fails (exit 1, message on stderr, nothing served) on invalid options, an unreadable/invalid definition, or a missing/unknown role or actor.

## `.mcp.json`

Build once (`dotnet build src/AgentWorkflow.Mcp -c Release`), then point each entry at the dll. Shared settings go in `env`; the role and actor go in `args`.

```json
{
  "mcpServers": {
    "workflow-dev": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["/abs/AgentWorkflow/src/AgentWorkflow.Mcp/bin/Release/net10.0/AgentWorkflow.Mcp.dll", "--role", "dev", "--actor", "dev-1"],
      "env": {
        "Obsidian__BaseAddress": "https://127.0.0.1:27124/",
        "Obsidian__ApiKey": "${OBSIDIAN_TOKEN}",
        "Obsidian__CertificateThumbprint": "<sha256-hex>",
        "Obsidian__NotesFolder": "Work Items",
        "Workflow__Path": "/abs/AgentWorkflow/samples/kanban.workflow.yaml"
      }
    },
    "workflow-code-reviewer": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["/abs/…/AgentWorkflow.Mcp.dll", "--role", "code-reviewer", "--actor", "code-reviewer-1"],
      "env": { "…": "same as above" }
    },
    "workflow-human": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["/abs/…/AgentWorkflow.Mcp.dll", "--role", "human", "--actor", "james"],
      "env": { "…": "same as above" }
    }
  }
}
```

Sample roles: `business-analyst`, `architect`, `qa`, `dev`, `code-reviewer`, `security-reviewer`, `human`. Each lists only its permitted tools; tools: read (`get_work_item`, `query_work_items`, `get_context`, `get_derived_state`, `list_permitted_actions`, `workflow_state`, `get_workflow`) for every role; `claim_next`, `raise_flag`, `ask_decision` for agent roles; `answer_decision` for `human`; `submit` for any role with a legal move. `submit` takes an optional `trigger`; without it the server infers the move only when unambiguous, else `ambiguous-transition`.

- `workflow_state(item_id?, from?, to?)`: one item's position, lease, moves (`blockers`: state checks judged without output, incl. reconcile, role, lease, gates, item-only guards; `requires`: schema, `fields-present` fields, `when`, allowed output keys), children, history; or store-wide counts, leases, transitions in range (scan capped by `Reporting:MaxItems`, default 1000; `truncated: true` past it).
- `get_workflow(type?, format?)`: loaded definition as `json` (default) or one Mermaid `stateDiagram-v2` per type.

## Claude Code samples

`samples/claude-code/` has a ready-made `mcp.json` (one entry per role
above), a `settings.json` denying direct vault Write/Edit and obsidian
MCP tools, and a README with the F-9 live checks and the F-10
per-subagent-scoping fallback. See `samples/claude-code/README.md`.
