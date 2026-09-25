# Local-first agent platforms, HITL surfaces, coding-pipeline dashboards (as of 2026-09-25)

Repo stats below were pulled from the GitHub REST API on 2026-09-25 (`gh api repos/<r>` + `releases/latest`). "Pushed" = last push to any branch. License "NOASSERTION" = GitHub could not match a standard SPDX license (custom or modified license).

## Q1. Full platforms: local-first, license, maturity, MCP/A2A, observability, HITL, extensibility

### Takeaway
No single platform covers the custom stack's full scope (runtime + visual builder + gateway + observability + desktop shell + HITL inbox + work dashboard). Two notable 2026 changes: Flowise reached end of life (archived 2026-08-13), and the official LangGraph Agent Server still needs an Enterprise license key for self-hosted production. The actively maintained, permissively licensed candidates are Langflow (MIT), Microsoft Agent Framework (MIT, 1.0 GA), OpenHands (MIT), Goose (Apache-2.0), Letta (Apache-2.0), and LangGraph OSS (MIT library only).

### Cited Findings

**Repo snapshot (GitHub API, 2026-09-25)**

| Repo | Stars | Last push | Latest release | License (GitHub) |
|---|---|---|---|---|
| [langchain-ai/langgraph](https://github.com/langchain-ai/langgraph) | 42.3k | 2026-09-23 | cli 0.4.32.dev0 (2026-09-23) | MIT |
| [langgenius/dify](https://github.com/langgenius/dify) | 157.2k | 2026-09-25 | 1.17.1 (2026-09-10) | NOASSERTION (modified Apache) |
| [FlowiseAI/Flowise](https://github.com/FlowiseAI/Flowise) | 55.5k | 2026-08-13 | 3.1.4 (2026-07-29) | ARCHIVED |
| [langflow-ai/langflow](https://github.com/langflow-ai/langflow) | 155.2k | 2026-09-25 | v1.12.3 (2026-09-22) | MIT |
| [n8n-io/n8n](https://github.com/n8n-io/n8n) | 205.9k | 2026-09-25 | 2.40.7 (2026-09-25) | NOASSERTION |
| [i-am-bee/agentstack](https://github.com/i-am-bee/agentstack) (IBM Agent Stack, formerly BeeAI Platform) | 1.2k | 2026-09-25 | v0.7.1 (2026-03-30) | Apache-2.0 |
| [letta-ai/letta](https://github.com/letta-ai/letta) | 24.9k | 2026-09-10 | 0.16.8 (2026-05-14) | Apache-2.0 |
| [OpenHands/OpenHands](https://github.com/OpenHands/OpenHands) (moved from All-Hands-AI org) | 89.2k | 2026-09-25 | v1.24.0 (2026-09-25) | MIT |
| [Mintplex-Labs/anything-llm](https://github.com/Mintplex-Labs/anything-llm) | 66.5k | 2026-09-25 | v1.16.2 (2026-09-22) | MIT |
| [open-webui/open-webui](https://github.com/open-webui/open-webui) | 153.2k | 2026-09-25 | v0.11.4 (2026-09-21) | NOASSERTION (custom) |
| [LibreChat-AI/LibreChat](https://github.com/LibreChat-AI/LibreChat) (moved from danny-avila) | 44.9k | 2026-09-25 | no GitHub "latest release" object | MIT |
| [microsoft/agent-framework](https://github.com/microsoft/agent-framework) | 13.8k | 2026-09-25 | dotnet-1.22.0 (2026-09-18) | MIT |
| [crewAIInc/crewAI](https://github.com/crewAIInc/crewAI) | 59.0k | 2026-09-25 | 1.15.22 (2026-09-16) | MIT |
| [aaif-goose/goose](https://github.com/aaif-goose/goose) (redirected from block/goose) | 54.6k | 2026-09-25 | v1.52.0 (2026-09-23) | Apache-2.0 |
| [coleam00/Archon](https://github.com/coleam00/Archon) | 23.6k | 2026-09-25 | v0.11.1 (2026-09-25) | MIT |
| [PrefectHQ/fastmcp](https://github.com/PrefectHQ/fastmcp) (from jlowin/fastmcp) | 27.9k | 2026-09-25 | v4.0.9 (2026-09-24) | Apache-2.0 |

**LangGraph Platform / LangSmith Deployment + Studio**
- Self-hosted LangSmith (observability, eval, and optionally LangSmith Deployment) is "an add-on to the Enterprise plan"; you have to contact sales for a license key. The docs describe no free or lite self-host tier — [LangChain docs: Self-hosted LangSmith](https://docs.langchain.com/langsmith/self-hosted)
- Self-hosted infra needs ClickHouse, PostgreSQL, and Redis — [LangChain docs](https://docs.langchain.com/langsmith/self-hosted)
- `langgraph` framework, `langchain-core`, and integrations are MIT. `langgraph-api` (the Agent Server runtime: HTTP, persistence, task queues, streaming) is Elastic License 2.0, and production use needs a commercial key, typically tied to Enterprise — [rvernica blog, 2026-03](http://rvernica.github.io/2026/03/langchain-license)
- A self-hosted server reads `LANGGRAPH_CLOUD_LICENSE_KEY` and needs egress to beacon.langchain.com for license checks and usage reporting unless it runs air-gapped — [LangChain docs: standalone server](https://docs.langchain.com/langsmith/deploy-standalone-server) (via search snippet; page not fetched)
- Third-party cost estimates: Enterprise license at $500+/month, total small self-host at $950–1,150/month, and a K8s cluster with 16+ vCPU and 64+ GB RAM — [TrueFoundry](https://www.truefoundry.com/blog/langgraph-pricing) / aggregator snippets. **Low confidence**: aggregator figures, not official pricing.
- Community workaround: [langhost/langhost](https://github.com/langhost/langhost) calls itself an "open-source, self-hosted LangGraph Agent Server… Same SDK. Same Studio", running on Postgres + Redis with no license key. Maturity was not verified.

**Dify**
- The "Dify Open Source License" is Apache 2.0 plus extra terms. It forbids running a multi-tenant environment (one tenant = one workspace) without written authorization. Single-tenant internal self-hosting is allowed — [Dify LICENSE](https://github.com/langgenius/dify/blob/main/LICENSE), [DEV Community teardown](https://dev.to/beton/dify-pricing-teardown-2026-42g5)
- Apps can be exposed as a web app, REST API, embeddable widget, or MCP-compatible tool, with execution monitoring — [promptquorum review](https://www.promptquorum.com/power-local-llm/dify-ai-workflow-builder-review) (via search snippet)

**Flowise: end of life**
- Code freeze 2026-07-29. Repo archived and npm/Docker images deprecated 2026-08-13. Core team left Discord/GitHub 2026-08-31. The stated reason is that coding agents made rigid low-code workflows hit "the limit when it comes to complexity". Users are told to fork (Apache 2.0) — [Flowise Discussion #6727](https://github.com/FlowiseAI/Flowise/discussions/6727)

**Langflow**
- MIT, 155k stars, release v1.12.3 on 2026-09-22 (GitHub API). Already part of the custom stack. Search did not verify MCP/HITL feature details this round.

**n8n AI agents**
- Built-in human review per tool on the AI Agent node: Approve/Deny, delivered via Telegram, Slack, Gmail, or Chat — [n8n docs: HITL for AI tool calls](https://docs.n8n.io/advanced-ai/human-in-the-loop-tools/)
- The HITL tool gates arrived in the n8n 2.x line (early to mid 2026). Native MCP support is in Community Edition — [contractortoolstack review](https://contractortoolstack.com/software/n8n/), [triggerworkflow](https://www.triggerworkflow.com/2026/08/n8n-human-in-the-loop-approval-guide.html). **Medium confidence**: secondary sources disagree on which 2.x version shipped it.
- License shows NOASSERTION on GitHub. From training knowledge (not re-verified): this is the "Sustainable Use License" (fair-code, internal use allowed, restrictions on reselling).

**IBM Agent Stack (formerly BeeAI Platform)**
- "Open infrastructure for turning AI agents into running services", run locally or in your own environment, built on A2A, hosted by Linux Foundation — [Agent Stack docs](https://agentstack.beeai.dev/stable/introduction/welcome), [repo](https://github.com/i-am-bee/agentstack)
- Small community (1.2k stars). The last tagged release, v0.7.1, is from 2026-03-30, though pushes continue (GitHub API). **Maturity: early.**

**Microsoft Agent Framework + DevUI**
- 1.0 GA on 2026-04-03 with stable APIs, MCP and A2A, and an LTS commitment. It merges Semantic Kernel and AutoGen — [MS devblog](https://devblogs.microsoft.com/agent-framework/microsoft-agent-framework-version-1-0/), [Visual Studio Magazine](https://visualstudiomagazine.com/articles/2026/04/06/microsoft-ships-production-ready-agent-framework-1-0-for-net-and-python.aspx)
- DevUI is a browser-based local debugger for agent execution, message flows, tool calls, and orchestration. The graph workflow engine has checkpointing and HITL gates — [atlan summary](https://atlan.com/know/ai-agent/microsoft/agent-framework/) (secondary)
- At 1.0, A2A 1.0 support was described as "imminent, not fully shipped" — [byteiota](https://byteiota.com/microsoft-agent-framework-1-0-ships-mcp-a2a-converge/). **Stale risk**: the current release is dotnet-1.22.0, so A2A status has probably changed. Not re-verified.
- .NET-first with Python parity. Relevant to the owner's C# background (inference).

**CrewAI Studio / AMP**
- Enterprise rebranded to AMP in Oct 2025: AMP Cloud (SaaS), AMP Factory (self-hosted, enterprise), and the free OSS framework. The free Basic tier includes Studio but caps at 50 workflow executions/month. Enterprise pricing is custom — [ZenML](https://www.zenml.io/blog/crewai-pricing), [crewai.com/pricing](https://crewai.com/pricing)
- Studio, the visual builder, is effectively a cloud feature. Self-hosting AMP Factory requires an enterprise deal. **Not local-first for the platform layer.**

**Open WebUI**
- License changed in v0.6.6 (2025-04-19) from BSD-3 to the custom "Open WebUI License". It requires visible branding unless the deployment has ≤50 users per rolling 30 days, has written permission, or holds an Enterprise license — [Open WebUI docs: license](https://docs.openwebui.com/license/). Irrelevant to a solo developer except that it is no longer OSI open source.

**Goose**
- The repo now resolves to the `aaif-goose` org: Apache-2.0, 54.6k stars, v1.52.0 on 2026-09-23 (GitHub API). From training knowledge (not re-verified): Block contributed goose to the Linux Foundation's Agentic AI Foundation (AAIF). It is MCP-native.

**Archon**
- Repositioned as "the first open-source harness builder for AI coding". YAML workflows cover plan, implement, validate, review, and PR. It runs in isolated git worktrees, mixes deterministic bash/test nodes with AI nodes, supports loops, and has **human approval gates (interactive nodes)**. It offers a CLI, a web UI dashboard (run management, artifacts), and Telegram/Slack/Discord/GitHub adapters. Stack is TypeScript/Bun with SQLite/Postgres. Claude Code is the primary agent, with Codex/Pi compatible — [Archon README](https://github.com/coleam00/Archon)

**OpenHands, Letta, AnythingLLM, LibreChat**
- All active per GitHub API, with the licenses shown in the table. Letta's last tagged release is 2026-05-14, older than its peers. This round did not verify their MCP/A2A/HITL features from primary sources (see Gaps).

### Inferences
- LangGraph OSS + your own FastAPI/checkpointer is the only license-clean way to run LangGraph locally for free in production-like conditions. Studio's dependence on `langgraph-api` limits the free local visual debugging story to `langgraph dev` (in-memory). Medium confidence: `langgraph dev` terms were not re-verified.
- Flowise's EOL rationale (coding agents outgrowing low-code) is also a warning signal for keeping Langflow in the stack. A visual builder may be the lowest-value, highest-maintenance component for a developer who writes code anyway.
- Microsoft Agent Framework is the strongest "whole framework + dev UI + HITL + MCP/A2A" MIT option and fits a .NET developer. It replaces LangGraph + Studio but not Grafana/Phoenix or the work dashboard.
- None of the platforms provides a "work-item throughput dashboard + decisions queue" tied to an Obsidian vault. That part stays custom whichever runtime is chosen.

### Gaps
- Official current feature matrices (MCP client/server, A2A, OTel export) for Letta, OpenHands, AnythingLLM, LibreChat, Goose, and Langflow 1.12 were not fetched. Treat any such claims as unverified.
- Whether `langgraph dev` / Studio local use is still free of a license key in Sept 2026 was not confirmed from primary docs.
- n8n and Taskmaster license text was not re-fetched. GitHub reports NOASSERTION for both.

## Q2. HITL / agent-inbox prior art: what exists, what is mature

### Takeaway
The durable primitives are mature: LangGraph `interrupt()` + checkpointer, Temporal signals/updates, and MCP elicitation, which Claude Code has supported since v2.1.76 (Mar 2026). The ready-made "inbox" products are mostly dead or pivoted: LangChain Agent Inbox was archived 2026-09-20 and the HumanLayer OSS repo is marked deprecated. The best-productized "agent asks multiple-choice, human picks" surface is Linear's Agent Sessions elicitation, but it is SaaS. For a solo local setup, MCP elicitation plus a small custom queue is the most direct fit.

### Cited Findings
- **LangGraph `interrupt()`**: saves graph state via a checkpointer (in-memory, SQLite, or DB), waits indefinitely, and resumes via `Command(resume=value)` on the same `thread_id`. The node re-runs from its start with the resume value — [LangGraph docs: interrupts](https://docs.langchain.com/oss/python/langgraph/interrupts)
- **LangChain Agent Inbox**: archived (read-only) on 2026-09-20. It had four response types (accept, edit, respond, ignore) with per-interrupt allow flags, and pointed to a hosted version at dev.agentinbox.ai — [langchain-ai/agent-inbox](https://github.com/langchain-ai/agent-inbox). The GitHub API confirms `archived: true`.
- **HumanLayer**: the repo description reads "public issues repo for humanlayer - the code here is pretty much all deprecated", pointing to a rebuild at humanlayer.com. Last push 2026-06-19, last release pro-0.20.0 on 2025-12-23 — [humanlayer/humanlayer](https://github.com/humanlayer/humanlayer), GitHub API
- **Temporal**: HITL through Signals/Updates for input and Queries for state. Workflows can wait hours, days, or indefinitely with no compute, and durable timers survive crashes. There is an official cookbook, and a tutorial on long-running MCP tools with HITL — [Temporal AI cookbook](https://docs.temporal.io/ai-cookbook/human-in-the-loop-python), [Learn Temporal: MCP tools HITL](https://learn.temporal.io/tutorials/ai/building-mcp-tools-with-temporal/adding-hitl-to-mcp-tools/)
- **MCP elicitation in Claude Code**: added in v2.1.76 (2026-03-14). A server sends `elicitation/create` with a JSON schema, and the client renders a form: enum becomes a dropdown/select, boolean a checkbox. URL-mode elicitation (browser flow) was added 2026-07-28 — [claudelab](https://claudelab.net/en/articles/claude-code/mcp-elicitation-support), [Claude Code changelog](https://code.claude.com/docs/en/changelog). UX complaint: enum/multi-select options render collapsed — [claude-code#86469](https://github.com/anthropics/claude-code/issues/86469)
- **Linear Agent Sessions**: an agent emits an `elicitation` AgentActivity. A question with options becomes a select signal and the session moves to `awaitingInput`. First response is due within 10 s, and follow-ups are allowed for up to 30 min before the session goes stale — [Linear developers: agent interaction](https://linear.app/developers/agent-interaction), [paseo PR](https://github.com/getpaseo/hub/pull/119) (via search snippets)
- **n8n**: per-tool Approve/Deny gate delivered to Slack/Telegram/Gmail/Chat — [n8n docs](https://docs.n8n.io/advanced-ai/human-in-the-loop-tools/)
- **Archon**: interactive approval-gate nodes inside YAML coding workflows — [Archon README](https://github.com/coleam00/Archon)
- **Claude Code agent teams**: plan-approval requests from teammates are auto-approved by the lead with no human review. Permission prompts bubble up to the lead session. There is no built-in human decision queue — [Claude Code docs: agent teams](https://code.claude.com/docs/en/agent-teams)

### Inferences
- The owner's "agents post question + options → human ticks checkbox → agent reads back" pattern matches MCP elicitation (synchronous, in-session) or a file/DB-backed queue (asynchronous, cross-session). Linear's 30-min stale window and Claude Code's synchronous dialog both show that async multi-hour decisions need persistence outside the agent session. A vault note with `- [ ]` options that agents poll is a legitimate, low-infra design.
- The Agent Inbox and HumanLayer shutdowns suggest standalone HITL inbox products have struggled. Building a thin queue on your own store carries less vendor risk than adopting one.

### Gaps
- No mature, maintained, self-hostable, framework-agnostic "decisions inbox" product was found. HumanLayer's rebuild (humanlayer.com) terms and features were not verified.
- GitHub-issue-based agent queues (issue forms with checkboxes read back by agents) were not specifically researched. The only related evidence is Copilot sessions visible from issues and projects (Q3).

## Q3. Multi-agent coding pipeline orchestrators/dashboards: which give throughput/work dashboards?

### Takeaway
Most tools are parallel-session launchers or kanban boards, not throughput analytics. None found offers "completed in window / throughput chart / counts by status / review list" over an existing Obsidian work-item store. Backlog.md (markdown tasks, board, web UI, MCP) is the closest in data model. Obsidian Bases/Dataview + Charts can render the dashboard directly from the vault with no new service.

### Cited Findings
- **Vibe Kanban**: Bloop (the company) announced its shutdown on 2026-04-10. The project continues as community OSS (Apache-2.0). Server-based features were turned off after 30 days, local workspaces remain, and a data export was added — [Vibe Kanban blog: Goodbye bloop](https://www.vibekanban.com/blog/shutdown). GitHub API shows last push 2026-09-19 and last release 2026-04-24.
- **Conductor**: macOS-only app for parallel Claude Code/Codex/Cursor agents in isolated workspaces with review/merge. Free locally, Pro $50/mo — [tooldirectory](https://tooldirectory.ai/tools/conductor), [CodePick](https://codepick.dev/en/guides/conductor-build-intro/). **Unusable on the owner's Windows 10 machine.**
- **Claude Squad**: AGPL-3.0, 8.5k stars, v1.0.20 (2026-08-20) — GitHub API ([repo](https://github.com/smtg-ai/claude-squad)). A tmux-based session manager (training knowledge). Tmux means WSL on Windows.
- **Crystal**: last release v0.3.5 on 2026-02-26 with no pushes since. **Likely stalled** — GitHub API ([repo](https://github.com/stravu/crystal))
- **Backlog.md**: MIT, 6.8k stars, v1.53.0 (2026-09-24). Markdown task files in the repo, terminal kanban, local web UI with drag-drop, MCP for Claude Code/Codex/Gemini/Kiro, fuzzy search over tasks/docs/decisions, no server needed — [Backlog.md README](https://github.com/MrLesk/Backlog.md). The README does not advertise throughput or time-window analytics.
- **Taskmaster AI**: 28.1k stars, but last push 2026-04-28 and last release 0.43.1 on 2026-03-31. **Activity slowed** — GitHub API ([repo](https://github.com/eyaltoledano/claude-task-master))
- **Claude Code agent teams**: experimental (`CLAUDE_CODE_EXPERIMENTAL_AGENT_TEAMS=1`). Shared task list (pending/in progress/completed, with deps) under `~/.claude/tasks/{team}`, and JSON mailboxes under `~/.claude/teams/{team}/inboxes/`. The UI is an in-terminal agent panel. Hooks include `TaskCreated`, `TaskCompleted`, `TeammateIdle`. Limits: one team per session, no resume of in-process teammates, split panes unsupported in Windows Terminal — [Claude Code docs: agent teams](https://code.claude.com/docs/en/agent-teams)
- **Community Claude Code dashboards**: [claude-team-dashboard](https://github.com/mukul975/claude-team-dashboard/) (real-time agent team monitoring) and [Claude-Code-Agent-Monitor](https://github.com/hoangsonww/Claude-Code-Agent-Monitor) (SQLite/Node/React, sessions, tool usage, subagents, Kanban status board, Windows/macOS app). Maturity was not assessed.
- **GitHub Copilot coding agent**: Agents tab per repo. Sessions can be viewed and steered from issues and Projects (2026-04-23). `/chronicle` produces session-history insights and standup summaries (2026-06-02) — [GitHub changelog 2026-04-23](https://github.blog/changelog/2026-04-23-view-and-manage-agent-sessions-from-issues-and-projects/), [changelog 2026-06-02](https://github.blog/changelog/2026-06-02-gain-insights-across-your-agent-sessions-with-chronicle/). GitHub Projects has built-in Insights charts (training knowledge, not re-verified). This would require moving work items from Obsidian to GitHub Issues.
- **Linear + agents**: native agent sessions with elicitation (Q2). Linear has cycle/insights analytics (training knowledge, not re-verified). SaaS, not local-first.
- **Obsidian Bases** (core since 2025) gives native filtered/grouped table views. Dataview is better for task aggregation and derived values, and DataviewJS + Obsidian Charts is an established way to plot completions per day/week over 30-day, 6-month, and 3-year ranges — [locul.ai](https://locul.ai/blog/obsidian-bases-plugin), [Obsidian Rocks](https://obsidian.rocks/plotting-task-completions-with-dataviewjs-and-obsidian-charts/)

### Inferences
- Adoptable with low effort for the dashboard: a single Obsidian note with Dataview/Bases queries over work-item frontmatter (`status`, `completed` date) plus a Charts block. This covers counts by status, completed-in-window, throughput, and review list without a new service. Medium confidence: it depends on the frontmatter carrying dates.
- The pipeline tools either are Mac-only (Conductor), need tmux (Claude Squad, agent-teams split panes), look stalled (Crystal, Taskmaster), or have lost their company (Vibe Kanban). A Windows solo developer should avoid taking a dependency on any of them.

### Gaps
- No tool found computes throughput and cycle-time over agent work items stored as markdown. Backlog.md stats/overview capability was not confirmed.
- Maturity and security of the community Claude Code monitor dashboards were not evaluated.

## Q4. Adopt vs build for a solo developer; maintenance burden of 10+ services

### Takeaway
The custom stack is about 10 long-running services: LangGraph runtime, Ollama, FastMCP gateway, Langflow, Phoenix, Grafana, Prometheus, OTel collector, React UI backend, and Tauri. Most of it duplicates what Claude Code + MCP + the vault already provide for the actual pipeline. The evidence favours adopting primitives (MCP elicitation, Obsidian Dataview/Bases, one tracing backend) and building only the thin decisions queue and dashboard. Large platforms each fix one layer but add their own license or ops constraints.

### Cited Findings
- Official LangGraph self-host requires an Enterprise license plus ClickHouse, Postgres, and Redis — [LangChain docs](https://docs.langchain.com/langsmith/self-hosted). Aggregator estimate: 16+ vCPU / 64 GB K8s minimum — [TrueFoundry](https://www.truefoundry.com/blog/langgraph-pricing) (low confidence).
- Vendor/product mortality in 2026: Flowise EOL ([#6727](https://github.com/FlowiseAI/Flowise/discussions/6727)), Bloop/Vibe Kanban company shutdown ([blog](https://www.vibekanban.com/blog/shutdown)), Agent Inbox archived ([repo](https://github.com/langchain-ai/agent-inbox)), HumanLayer OSS deprecated ([repo](https://github.com/humanlayer/humanlayer)).
- Bloop gave its reason as "the vast majority are free users and we couldn't find a business model" — [Vibe Kanban blog](https://www.vibekanban.com/blog/shutdown)
- Claude Code natively supports MCP elicitation forms (enum/boolean) — [Claude Code changelog](https://code.claude.com/docs/en/changelog), and agent-teams hooks (`TaskCompleted` etc.) that can emit events — [agent teams docs](https://code.claude.com/docs/en/agent-teams)

### Inferences (opinion, flagged)
- **Adopt**: Obsidian vault + Dataview/Bases + Charts for the dashboard. MCP elicitation for synchronous questions. One tracing backend: Phoenix alone, or Grafana+Prometheus alone. Running both Phoenix and Grafana/Prometheus/OTel is about 4 services of observability for one user, and the likely first cut. FastMCP (Apache-2.0, very active) as the gateway if one is needed.
- **Build (thin)**: a decisions queue as vault notes (`Decisions/`, frontmatter `status: open|answered`, `- [ ]` options). Agents write the note via the Obsidian MCP and poll or read it back. Optionally, a small MCP tool `ask_human(question, options)` that writes the note and returns immediately (async), or elicits (sync). Estimated effort: tens of lines to low hundreds, versus operating an inbox service.
- **Defer/drop candidates**: Langflow (low marginal value for a code-first developer; the Flowise EOL rationale applies), the Tauri shell (the browser or Obsidian itself is the UI), and the LangGraph runtime, unless there is a concrete local-model agent workload that Claude Code cannot serve. If a runtime is kept, LangGraph OSS + SqliteSaver or Microsoft Agent Framework (MIT, DevUI, HITL, .NET) avoid the ELv2 server.
- **Honest burden estimate** (inference, no source): each compose service adds image updates, breaking config changes, ports, volumes, and health debugging. With 10+ services and upstream release cadences of weekly to daily (e.g. n8n, OpenHands, and Langflow all released within the last 3 days), a solo developer should expect recurring upgrade work that competes with the product work.
- **Agreement-bias check**: these notes lean toward "build less", in line with the owner's stated time limits. Counterpoint: if AgentStack is itself the product and not just tooling for the owner's own pipeline, the custom stack's breadth may be intentional, and the calculation changes.

### Gaps
- No quantitative source found on solo-maintainer ops hours per self-hosted service.
- Whether the owner's Obsidian work items carry the completion timestamps needed for throughput charts was not checked (outside web scope).
