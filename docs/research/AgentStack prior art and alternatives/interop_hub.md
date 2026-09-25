# Interop hub prior art: one local hub making multiple AI agent tools work together (MCP / A2A / ACP), as of 2026-09-25

## Which MCP gateways/aggregators exist and are maintained; features; local vs hosted

### Takeaway
The MCP gateway market is crowded. At least 5 maintained open-source gateways run locally and do aggregation, auth, tool filtering and per-client endpoints: Docker MCP Gateway, IBM ContextForge, MetaMCP, 1MCP, agentgateway. Two of them (ContextForge, agentgateway) also gateway A2A. A single MCP gateway is not novel.

### Cited Findings
- Several 2026 roundups compare 10-13 MCP gateways each. They list TrueFoundry, Composio, IBM ContextForge, Microsoft MCP Gateway, Lasso, Lunar.dev MCPX, MintMCP, UCL, Obot, Workato, Bifrost, Arcade and Amazon Bedrock AgentCore. They rate Docker MCP Gateway the best for local dev. — [Composio](https://composio.dev/content/best-mcp-gateway-for-developers); [Obot](https://obot.ai/blog/the-13-best-mcp-gateways-for-enterprise-teams/); [Maxim](https://www.getmaxim.ai/articles/open-source-mcp-gateways-for-developers-in-2026/) (vendor roundups, each promoting its own product)
- Landscape article dated 2026-03-15 sorts gateways into cloud/K8s (Microsoft, ContextForge, Kong AI Gateway with OAuth 2.1 + MCP Registry), desktop-first (Docker MCP Gateway, MCPProxy with BM25 tool ranking that shows 3-5 tools out of 200+, plus tool-poisoning quarantine) and SaaS (Composio 500+ integrations, MintMCP SOC2/HIPAA, UCL 1,000+ tools). — [dev.to/algis](https://dev.to/algis/the-mcp-gateway-landscape-in-2026-where-mcpproxy-fits-mjk) (written by the MCPProxy author, so biased)
- **Docker MCP Gateway** (`docker mcp` CLI plugin):
  - Latest release v0.44.1, dated "Sept 23". The year was not shown; probably 2026. It is a pre-release that translates pre-2020-12 JSON Schema dialects.
  - v0.43.x hardening: HTTP transports require a Bearer token by default, MCP image signatures are verified, tool-name collisions across servers are rejected, and tool call logs leave out argument values.
  - v0.42.0 moved OAuth and profiles out from behind feature flags.
  - Sources: [GitHub releases](https://github.com/docker/mcp-gateway/releases)
- Docker profiles decide which servers a gateway exposes (`docker mcp gateway run --profile X`). Profiles can be pulled from OCI registries, and individual tools can be disabled. Docker Desktop 4.67.0 (2026-03-30) added MCP profile template cards. — [profiles.md](https://github.com/docker/mcp-gateway/blob/main/docs/profiles.md); [Doolpa](https://doolpa.com/news/docker-desktop-4-67-mcp-profile-templates-march-2026)
- **IBM ContextForge** (`pip install mcp-contextforge-gateway`, Docker/GHCR, Helm):
  - The README says it "federates any MCP server, A2A server, or REST/gRPC API". It also translates gRPC to MCP, wraps non-MCP services as virtual MCP servers, and routes A2A, OpenAI-compatible and Anthropic agents.
  - Admin UI is HTMX + Alpine.js. Tracing goes to OpenTelemetry backends (Phoenix, Jaeger, Zipkin). Auth: Basic, JWT, user-scoped OAuth. Rate limiting.
  - About 4.5k stars and 745 open issues. Apache 2.0.
  - Sources: [GitHub](https://github.com/IBM/mcp-context-forge)
- ContextForge releases:
  - v1.0.8 (2026-08-17): plugin discovery API, MCP Apps bridge.
  - v1.0.9 (2026-08-31): inbound mTLS, Vault token storage, tool preview permissions.
  - v1.0.10 (2026-09-07): OAuth and session-affinity tracing.
  - "v1.0.7-20260921" (2026-09-21): maintenance patch.
  - The version order is odd (a 1.0.7 patch appearing after 1.0.10). It may be a backport branch; not verified. — [releases](https://github.com/IBM/mcp-context-forge/releases)
- **agentgateway** (Rust, Linux Foundation project):
  - Covers three roles in one proxy: LLM gateway, MCP gateway (tool federation) and A2A gateway (agent-to-agent traffic with capability discovery).
  - Security: JWT/OAuth, RBAC via CEL policies, OpenTelemetry, guardrails. Transports: stdio, HTTP, SSE.
  - Runs standalone or on Kubernetes. Includes a browser UI.
  - 5k+ stars, Apache 2.0.
  - Sources: [GitHub](https://github.com/agentgateway/agentgateway)
- **MetaMCP** (metatool-ai):
  - Groups MCP servers into namespaces and exposes each namespace as an endpoint (SSE or Streamable HTTP).
  - Middleware support, API-key and OIDC auth, and per-endpoint and per-user rate limits.
  - Runs via Docker Compose + Postgres. 2.7k stars, MIT.
  - Sources: [GitHub](https://github.com/metatool-ai/metamcp); [docs](https://docs.metamcp.com/en/concepts/namespaces)
- **1MCP** (1mcp-app/agent):
  - One `serve` process runs many MCP servers.
  - Template servers resolve per client or session.
  - Progressive tool discovery via CLI (`instructions` / `inspect` / `run`) and lazy loading.
  - Targets Codex, Claude and Cursor, and is explicitly aimed at "configuration sprawl".
  - 507 stars, Apache 2.0.
  - Sources: [GitHub](https://github.com/1mcp-app/agent)
- **Microsoft MCP Gateway**:
  - .NET 8 reverse proxy on Kubernetes.
  - Session-affinity routing, a tool router at `POST /mcp`, and a control-plane REST API.
  - Auth via Entra ID + RBAC. Local use means Docker Desktop's Kubernetes.
  - 851 stars, MIT.
  - Sources: [GitHub](https://github.com/microsoft/mcp-gateway)
- **LiteLLM Proxy**: an MCP Gateway with one fixed endpoint for all MCP tools. MCP access is controlled per key and per team. — [LiteLLM docs](https://docs.litellm.ai/docs/mcp)

### Inferences
- Per-client profiles, tool filtering, auth and OTel are now standard features: Docker profiles, MetaMCP namespaces, ContextForge virtual servers, LiteLLM keys/teams, 1MCP templates. None of them sets a product apart.
- ContextForge and agentgateway already combine MCP and A2A in one local-runnable gateway. That is the closest prior art to the proposed hub.

### Gaps
- Not fetched this session: Portkey, Kong AI Gateway details beyond the one roundup, Envoy AI Gateway, sparfenyuk/mcp-proxy and TBXark mcp-proxy. Their maintenance status and versions are unverified.
- MetaMCP's latest release date and commit recency were not captured. Maintenance cadence is unverified.
- Docker v0.44.1 release year was not shown on the page.

## State of A2A and ACP in 2026; local platforms with A2A hubs/registries

### Takeaway
IBM's ACP merged into A2A under the Linux Foundation in August 2025. A2A v1.0 shipped in March or April 2026 (sources disagree). IBM's BeeAI Platform, renamed "Agent Stack", is the main self-hostable A2A hub/registry. Langflow now exposes flows as A2A agents. Separately, "ACP" now usually means Zed's Agent Client Protocol (editor to coding agent). That is an acronym collision the project must avoid.

### Cited Findings
- IBM Research launched ACP in March 2025 to power the BeeAI Platform. In August 2025 ACP "joins forces with A2A" under LF AI & Data. ACP development wound down and migration paths to A2A were provided. Kate Blair (IBM) joined the A2A TSC. — [LF AI & Data, 2025-08-29](https://lfaidata.foundation/communityblog/2025/08/29/acp-joins-forces-with-a2a-under-the-linux-foundations-lf-ai-data/); [i-am-bee discussion #5](https://github.com/orgs/i-am-bee/discussions/5)
- A2A timeline: announced 2025-04-09 and donated to the Linux Foundation 2025-06-23.
  - v1.0 date conflict: Google says it shipped in March 2026 as "the first stable, fully production-ready version", while secondary sources say 2026-04-09.
  - v1.0 features: signed Agent Cards, interoperability shown across ADK, LangGraph, AG2 and CrewAI.
  - Related protocols ("A2Family"): AP2, A2UI, UCP.
  - Sources: [Google Open Source Blog, 2026-04](https://opensource.googleblog.com/2026/04/a-year-of-open-collaboration-celebrating-the-anniversary-of-a2a.html); April 9 date from [agenticcommerceprotocol.info](https://agenticcommerceprotocol.info/standards/a2a) (secondary)
- One-year adoption numbers:
  - 150+ organizations, integration in Google, Microsoft and AWS platforms. — [PR Newswire](https://www.prnewswire.com/news-releases/a2a-protocol-surpasses-150-organizations-lands-in-major-cloud-platforms-and-sees-enterprise-production-use-in-first-year-302737641.html)
  - 22k+ GitHub stars and SDKs in Python, JS, Java, Go and .NET. — [cryptothreads](https://cryptothreads.io/insights/a2a-protocol-linux-foundation/) (secondary, low confidence)
- **Agent Stack (formerly BeeAI Platform)**, i-am-bee/agentstack:
  - "Open infrastructure for deploying AI agents as running services", built on A2A, part of LF AI & Data.
  - Features: web UI + `agentstack` CLI, MCP integration, an LLM service with 15+ providers (including Anthropic, OpenAI, watsonx.ai and Ollama), embeddings/vector search, S3 storage, secrets, OAuth, an agent registry, and Helm charts.
  - Install: `curl … agentstack.beeai.dev/install.sh`. Linux and macOS; Windows is experimental.
  - 1.2k stars, Apache 2.0.
  - Sources: [GitHub](https://github.com/i-am-bee/agentstack)
- The rename was "purely a rename": repo URLs, CLI commands and package names changed. — [beeai.dev blog](https://beeai.dev/blog/introducing-agent-stack) (search snippet; the page returned HTTP 502 when fetched, so the date is unverified)
- The BeeAI Framework offers `A2AServer` (expose an agent) and `A2AAgent` (consume external A2A agents). — [BeeAI Framework docs](https://framework.beeai.dev/integrations/a2a)
- **Langflow**:
  - Releases v1.12.0-1.12.3 add A2A capabilities (identity propagation, spans for outbound A2A calls) and MCP call spans.
  - The fetch tool rendered the release dates as "September 2024", which is almost certainly a mis-rendering of 2026. Treat dates as unverified.
  - The earlier feature request was issue #10658. A third-party source says A2A endpoints arrived in the 1.11.x API.
  - Sources: [Langflow releases](https://github.com/langflow-ai/langflow/releases); [issue #10658](https://github.com/langflow-ai/langflow/issues/10658); [nobrainer-tech/langflow-mcp](https://github.com/nobrainer-tech/langflow-mcp) (third party)
- Langflow 1.9 added "MCP support for IDEs and coding agents". Langflow can act as both MCP server and MCP client. — [Langflow 1.9 blog](https://www.langflow.org/blog/langflow-1-9/); [MCP server docs](https://docs.langflow.org/mcp-server); [MCP client docs](https://docs.langflow.org/mcp-client)
- **Agent Client Protocol (Zed)**:
  - JSON-RPC 2.0 protocol between editors and coding agents.
  - Zed's open-source Claude Code adapter (Apache) exists. Goose implements ACP.
  - Zed and JetBrains launched the ACP Agent Registry in January 2026. It lists Claude Code, Gemini CLI, Codex, Copilot, Goose, OpenCode and Cline.
  - Zed 1.0 (2026-04-29) headlined ACP.
  - Sources: [zed.dev/acp](https://zed.dev/acp); [agentclientprotocol.com agents](https://agentclientprotocol.com/get-started/agents); [Zed blog](https://zed.dev/blog/claude-code-via-acp); dates from [danilchenko.dev](https://www.danilchenko.dev/posts/agent-client-protocol/) (secondary)

### Inferences
- "A2A/ACP" in the project brief is outdated wording. IBM ACP is deprecated in favour of A2A. The live "ACP" is Zed's Agent Client Protocol, a different layer (editor to agent, not agent to agent). The design should use A2A for agent-to-agent and treat Agent Client Protocol as an optional way to drive Claude Code or Goose from a hub UI.
- Agent Stack already covers "local A2A hub + registry + Ollama + MCP".

### Gaps
- No primary Linux Foundation press release on A2A v1.0 was fetched. The v1.0 date (March vs 2026-04-09) is unresolved.
- Current Agent Stack release version and date were not captured.
- Whether LangGraph Platform/Server exposes an A2A endpoint natively in 2026 was not verified this session.

## Is "Agent Stack" / "AgentStack" already taken? Collision risk

### Takeaway
The name collides badly. Two live projects already use the same name, the same CLI binary (`agentstack`) and adjacent scope. One of them, IBM/LF Agent Stack, is almost exactly this project's scope: a local A2A agent hub with MCP and Ollama.

### Cited Findings
- **i-am-bee/agentstack** ("Agent Stack", IBM/BeeAI, LF AI & Data):
  - CLI `agentstack`, domain agentstack.beeai.dev.
  - Scope: self-hostable A2A agent infrastructure with a UI, registry, MCP and Ollama. 1.2k stars.
  - Sources: [GitHub](https://github.com/i-am-bee/agentstack)
- **AgentOps-AI/AgentStack** (agentstack.sh):
  - Scaffolding CLI (`agentstack init`, `agentstack generate`) for CrewAI, LangGraph and OpenAI Swarms.
  - PyPI package `agentstack`, CLI `agentstack`. 2.2k stars.
  - Latest release 0.3.7 is shown with the date "2024-07-10". That date is doubtful, possibly 2025. The fetch summary claimed "actively maintained" without evidence, so activity is unverified.
  - Sources: [releases](https://github.com/AgentOps-AI/AgentStack/releases); [docs](https://docs.agentstack.sh/quickstart)
- Databricks has an unrelated but similar name, "agentops-stacks". — [GitHub](https://github.com/databricks-solutions/agentops-stacks)

### Inferences
Concrete risks:
- The PyPI name `agentstack` is taken.
- The binary `agentstack` would clash on PATH with either tool.
- The domains agentstack.sh and agentstack.beeai.dev are taken.
- Searches for "Agent Stack A2A MCP Ollama" will return IBM's project first.
- Possible trademark or confusion issues with an IBM/LF-backed project in the identical category.

Recommendation: rename before any public release (high confidence).

### Gaps
- No trademark registry search was done.
- npm and NuGet `agentstack` package names were not checked.

## Do Claude Code, Continue.dev, Goose, Cursor, VS Code Copilot consume a shared MCP gateway well? Known limits

### Takeaway
All of these clients can point at one HTTP MCP endpoint. The binding limit is the number of tools each client accepts:
- Cursor: hard limit of 40 tools.
- VS Code Copilot: hard limit of 128 tools per request.
- Claude Code: defers tool schemas through tool search.

So a gateway must filter tools per client. Existing gateways already do this.

### Cited Findings
- **VS Code Copilot**: hard limit of 128 tools per request in agent mode. The `github.copilot.chat.virtualTools.threshold` setting caps at 128. There are many open issues about multiple MCP servers breaking agent mode. — [vscode #290356](https://github.com/microsoft/vscode/issues/290356); [vscode #254933](https://github.com/microsoft/vscode/issues/254933); [vscode #294055](https://github.com/microsoft/vscode/issues/294055)
- **Cursor**: hard limit of 40 MCP tools in total. Only the first 40 are sent to the model. — [demiliani.com, 2025-09](https://demiliani.com/2025/09/04/model-context-protocol-and-the-too-many-tools-problem/) (possibly stale: 2025 source, current Cursor limit not verified)
- **Claude Code**: MCP Tool Search defers tool schemas. Only names and server instructions load at start; schemas are fetched on demand, up to 5 per search by default. `defer_loading` can be true, false, or `auto` (the default threshold is 10% of context, configurable as `auto:N`). One reported bug: auto-enable did not trigger at 10% (issue #18298). — [Claude Code docs](https://code.claude.com/docs/en/agent-sdk/tool-search); [issue #18298](https://github.com/anthropics/claude-code/issues/18298); [issue #27208](https://github.com/anthropics/claude-code/issues/27208)
- **Continue.dev**: supports `type: streamable-http` MCP servers in config.yaml. MCP tools work only in agent mode. — [Continue config reference](https://docs.continue.dev/reference); [Continue MCP examples](https://docs.continue.dev/customize/deep-dives/mcp-examples)
- **Docker MCP Gateway**: HTTP/SSE transports now require `Authorization: Bearer <token>`. Clients must be able to send custom headers. — [Docker releases](https://github.com/docker/mcp-gateway/releases)
- **Goose**: implements Agent Client Protocol and is listed in the ACP registry. — [agentclientprotocol.com](https://agentclientprotocol.com/get-started/agents)

### Inferences
- A single shared endpoint that serves the same tool set to every client breaks Cursor (40) and VS Code (128) once around 5+ servers are aggregated. Per-client profiles or namespaces are mandatory. These are already solved by Docker profiles, MetaMCP namespaces, ContextForge virtual servers and 1MCP templates.
- Mixed client support for header auth and transports argues for a stdio shim fallback, which is what 1MCP's "stdio proxy" mode provides.

### Gaps
- Goose MCP transport and tool limits were not verified.
- Cursor's 2026 tool limit and transport support were not verified with a primary source.
- Nobody publishes a matrix of Streamable HTTP vs SSE vs stdio support per client as of 2026-09. Stated as unknown.

## Honest novelty assessment: what remains unserved

### Takeaway
The core idea (local MCP gateway + A2A hub + Ollama/local agents + registry + UI) is not novel. IBM/LF Agent Stack plus ContextForge or agentgateway together cover it, and agentgateway alone covers MCP + A2A in one local binary. The remaining gaps are narrow and about integration, not new infrastructure.

### Cited Findings
- MCP + A2A in one gateway already exists: ContextForge (MCP, A2A, REST, gRPC federation, A2A agent routing) — [GitHub](https://github.com/IBM/mcp-context-forge). agentgateway (MCP + A2A + LLM gateway, standalone) — [GitHub](https://github.com/agentgateway/agentgateway).
- A local A2A hub with registry, UI, Ollama and MCP already exists: Agent Stack — [GitHub](https://github.com/i-am-bee/agentstack).
- Langflow speaks MCP (server and client) and A2A — [releases](https://github.com/langflow-ai/langflow/releases). So it plugs into the existing hubs with no custom adapter.
- Coding agents (Claude Code, Goose, Codex and others) are already brokered to editors through the Agent Client Protocol and its registry — [agentclientprotocol.com](https://agentclientprotocol.com/get-started/agents).

### Inferences
Possibly unserved (medium-low confidence; none confirmed absent by search):
1. **Coding agents as A2A peers.** Claude Code, Continue and Goose are MCP clients and Agent Client Protocol agents, but none was found exposing an A2A Agent Card. A bridge from Agent Client Protocol / Claude Agent SDK to A2A, letting a LangGraph agent delegate to Claude Code as an A2A task, was not found as a product. This is the most plausible gap.
2. **One config source generating every client's MCP config.** One file would produce `.mcp.json`, Continue `config.yaml`, Cursor, VS Code and Goose configs, with per-client tool budgets (40/128/deferred) enforced automatically. 1MCP and Docker's `docker mcp client connect` partly cover this; full cross-client budget enforcement was not found.
3. **Windows-first local operation.** Agent Stack's Windows support is "experimental" and Microsoft's gateway needs Kubernetes, which may matter given this user runs Windows 10.
4. **Unified tracing across MCP calls and A2A tasks for local desktop tools.** ContextForge and agentgateway emit OTel but are server/K8s-oriented, so a single-pane local trace view is plausibly thin.

Recommendation:
- Don't build a gateway or A2A registry.
- Compose agentgateway or ContextForge, and/or Agent Stack.
- Build only the gaps: the coding-agent-to-A2A bridge, config generation with per-client budgets, and Windows packaging.
- Rename the project.

### Gaps
- No search targeted "Claude Code A2A bridge" or "Agent Client Protocol to A2A adapter" specifically. Gap 1 needs a dedicated check before it is relied on.
- Whether Agent Stack can register external A2A agents such as a Langflow flow or a local LangGraph server, and whether it proxies MCP to IDE clients, was not verified.
