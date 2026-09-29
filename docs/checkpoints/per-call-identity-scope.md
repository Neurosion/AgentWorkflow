# Per-call identity via signed token — scope

Not yet filed in the vault (no vault access this session). Paste into
Obsidian as a new work item under AGENTWF-US-001 if it should be
tracked there; James to assign the real ID.

## Problem

Role/actor/workflow are resolved once at process startup
(`SessionBootstrap.Load`, static, pre-DI) from `--role`/`--actor` CLI
args. Forces one process per role — 7-entry `mcp.roles.json` sample,
version-pin duplicated 7x, `AGENT_ROLE`/`AGENT_ACTOR` env-var-before-
launch footgun (hit by ArchitectureDSL). No real security boundary:
agent controls its own process launch, so a fixed-at-start role was
never enforced against the agent itself — only against accidental
misconfiguration.

## Decision

One process, per-call signed token (JWT) carries `{workflowId, role,
actor}`. Verified server-side against a secret the agent doesn't hold
— can't be forged or edited by the calling agent, unlike a self-
reported role. Confirmed buildable on the actual installed MCP SDK
(`ModelContextProtocol` 2.1.0): per-call DI scope is on by default
(`McpServerOptions.ScopeRequests = true`), and a `CallToolFilters`
entry can decode the token once per call and register scoped context
before any tool body runs — same mechanism the SDK already uses for
`ClaimsPrincipal` auto-binding.

No workflow-runtime cache: `WorkflowRuntime` is just
`{Definition, Policy}`, both pure in-memory from one YAML parse — cheap
enough to rebuild per call, no cache class needed now.

## What changes

See `per-call-identity-diagram.html` (same folder) for the flow.

**Removed**
- `SessionOptions` (`Role`, `Actor` CLI-bound properties)
- `SessionBootstrap` (static, pre-DI startup resolution)
- `--role`/`--actor` CLI args on the server and on `hook pre-tool-use`
- `samples/claude-code/mcp.roles.json` + plugin's copy (7-entry
  fixed-role config, and the "swap it in as .mcp.json" skill step)
- `AGENT_ROLE`/`AGENT_ACTOR` env-var-before-launch requirement

**Added**
- `RequestContext` (scoped, per MCP call): decoded token's 3 claims
  (`WorkflowId`, `RoleName`, `ActorId`)
- `ITokenValidator` (Infrastructure): JWT decode/verify (HMAC secret,
  `Microsoft.IdentityModel.JsonWebTokens`), builds `RequestContext`
- `CallToolFilters` entry (Mcp Composition): runs before every tool
  call, invokes `ITokenValidator`, registers `RequestContext` into the
  call's DI scope
- `IActorProvider` (scoped): reads `RequestContext.RoleName` +
  `.ActorId` → calls existing `Session.Start` (unchanged, pure
  function) → `Actor`
- `IWorkflowRuntimeProvider` (scoped): reads `RequestContext.WorkflowId`
  → resolves path via new id→path config mapping → parses YAML →
  `WorkflowRuntime` (unchanged record type)
- Workflow id → file path config mapping (replaces single fixed
  `Workflow__Path`)
- Token secret config (`Session__TokenSecret` or similar — same trust
  tier as today's `Obsidian__ApiKey`)
- Mint-token CLI subcommand (one-time, setup time): `--workflow id
  --role r --actor a` → signed token, written into that persona's own
  config
- Persona-file-read guard: extend the existing claimed-file-scope
  guard so an agent can't read another persona's config/token —
  otherwise the token boundary is void (dev reads architect's file,
  gets its token)

**Unchanged**
- `Session.Start` (pure function, Application layer) — same signature,
  same validation, just called from a scoped provider instead of a
  static bootstrap
- `WorkflowRuntime` record shape
- Every tool's own business logic (`ClaimNext`, `Submit`,
  `GetRoleTools`, etc.) — they gain `RequestContext`/provider params,
  don't change what they compute

## Status

Phases 1–3 shipped (per-call-identity/phase-1-scoped-providers,
commits 953c4ac, d4699ac, 62d22e1). Token carries as a visible
`token` tool-call argument (`_meta` carriage was tried and abandoned:
no real MCP client, including Claude Code's stdio client, can attach
custom `_meta` per call — upstream
modelcontextprotocol/modelcontextprotocol#1284, unresolved).

Phase 4 (persona-file-read guard) declined. Investigated and found
unbuildable as a real security boundary: personas share one Claude
Code session/process context and one OS user, and Claude Code's own
Read-deny/tool-restriction rules are enforced by Claude Code itself,
not the OS — a same-session agent with Bash access can always read
around a Read-deny rule (confirmed: no file-level ACL exists inside
Claude Code). The only boundaries that are actually OS-enforced —
separate OS user per persona, or separate MCP-server subprocess with
isolated `env` per persona — are both incompatible with or a
reversal of the one-process, per-call-token design Phases 1–3 landed.

Accepted risk: the token is HMAC-verified/unforgeable server-side, so
it can't be minted or altered by an agent — but if an agent can read
another persona's token file by whatever means, it can substitute
that token on its own calls and act as that persona. No in-app guard
closes this; it is a deployment-level concern (keep token files
wherever the operator's own file-permission story already protects
secrets), not something AgentWorkflow's own code can enforce.
